Option Strict On
Imports System
Imports System.IO
Imports System.Net
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Security
Imports System.Text.RegularExpressions
Imports System.Threading

Namespace IndependentDismGui
    ' A separate cache lease serializes downloads through trial disposal.
    ' Older launchers never acquire this lock: preserve their download-* folders.
    Friend NotInheritable Class IndependentDownloadLease
        Implements IDisposable

        Private ReadOnly folder As String
        Private ReadOnly guard As FileStream
        Private closed As Boolean
        Public ReadOnly Property ArchivePath As String

        Private Sub New(folder As String, asset As String, guard As FileStream)
            Me.folder = folder
            Me.guard = guard
            ArchivePath = Path.Combine(folder, asset)
        End Sub

        Private Shared Function IsOwnedName(name As String) As Boolean
            Return Regex.IsMatch(name, "\Alease-[0-9a-f]{32}\z", RegexOptions.CultureInvariant)
        End Function

        Private Shared Function ReadArchive(folder As String) As FileInfo
            IndependentUpdateAccess.RequireDirectory(folder, True)
            Dim archive As FileInfo = Nothing
            For Each entry In New DirectoryInfo(folder).EnumerateFileSystemInfos()
                Dim info = TryCast(entry, FileInfo)
                If archive IsNot Nothing OrElse info Is Nothing OrElse Not Regex.IsMatch(info.Name, "\ADISM-GUI-Independent-[0-9]+\.[0-9]+\.[0-9]+-win-(x86|x64|arm64)\.zip\z", RegexOptions.CultureInvariant) Then Throw New SecurityException("Unexpected download cache contents.")
                IndependentUpdateAccess.RequireFile(info.FullName)
                If info.Length > IndependentUpdateManifest.MaxArchiveBytes Then Throw New SecurityException("Oversized retained download.")
                archive = info
            Next
            Return archive
        End Function

        Private Shared Sub RemoveOwned(folder As String, Optional asset As String = Nothing)
            If Not IsOwnedName(Path.GetFileName(folder)) Then Throw New SecurityException("Not an owned download.")
            Dim archive = ReadArchive(folder)
            If archive IsNot Nothing Then
                If asset IsNot Nothing AndAlso Not String.Equals(archive.Name, asset, StringComparison.Ordinal) Then Throw New SecurityException("Download name changed.")
                File.Delete(archive.FullName)
            End If
            Directory.Delete(folder, False)
        End Sub

        Friend Shared Function Acquire(root As String, manifest As IndependentUpdateManifest, cancellation As CancellationToken) As IndependentDownloadLease
            cancellation.ThrowIfCancellationRequested()
            IndependentUpdateAccess.RequireDirectory(root, True)
            Dim parent = Path.Combine(root, "downloads")
            If Not Directory.Exists(parent) Then IndependentUpdateAccess.CreatePrivateRoot(parent)
            IndependentUpdateAccess.RequireDirectory(parent, True)
            Dim lockPath = Path.Combine(parent, "download.lock")
            If File.Exists(lockPath) Then IndependentUpdateAccess.RequireFile(lockPath)
            Dim guard As FileStream = Nothing
            Dim transferred As Boolean = False
            Try
                guard = New FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                If guard.Length <> 0 Then Throw New SecurityException("Unexpected download lock content.")
                Dim retained As New System.Collections.Generic.List(Of String)()
                Dim legacyCount As Integer = 0
                Dim legacyBytes As Long = 0
                Dim seen As Integer = 0
                For Each entry In New DirectoryInfo(parent).EnumerateFileSystemInfos()
                    cancellation.ThrowIfCancellationRequested()
                    seen += 1
                    If seen > 64 Then Throw New SecurityException("Download cache entry limit exceeded.")
                    If entry.Name = "download.lock" AndAlso TypeOf entry Is FileInfo Then Continue For
                    If Not TypeOf entry Is DirectoryInfo Then Throw New SecurityException("Unexpected cache entry.")
                    If IsOwnedName(entry.Name) Then
                        ReadArchive(entry.FullName)
                        retained.Add(entry.FullName)
                    ElseIf Regex.IsMatch(entry.Name, "\Adownload-[0-9a-f]{32}\z", RegexOptions.CultureInvariant) Then
                        Dim archive = ReadArchive(entry.FullName)
                        legacyCount += 1
                        If archive IsNot Nothing Then legacyBytes += archive.Length
                    Else
                        Throw New SecurityException("Unrecognized download directory.")
                    End If
                Next
                If legacyCount > 8 OrElse legacyBytes > 2L * IndependentUpdateManifest.MaxArchiveBytes - manifest.ArchiveLength Then Throw New SecurityException("Legacy download cache limit reached; review with all launchers closed.")
                For Each stale In retained
                    cancellation.ThrowIfCancellationRequested()
                    RemoveOwned(stale)
                Next
                cancellation.ThrowIfCancellationRequested()
                Dim folder = Path.Combine(parent, "lease-" & Guid.NewGuid().ToString("N"))
                IndependentUpdateAccess.CreatePrivateRoot(folder)
                Dim result As New IndependentDownloadLease(folder, manifest.AssetName, guard)
                transferred = True
                Return result
            Finally
                If Not transferred AndAlso guard IsNot Nothing Then guard.Dispose()
            End Try
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            Try
                RemoveOwned(folder, Path.GetFileName(ArchivePath))
            Catch ex As IOException
                System.Diagnostics.Trace.TraceWarning("Download cleanup deferred: " & ex.Message)
            Catch ex As UnauthorizedAccessException
                System.Diagnostics.Trace.TraceWarning("Download cleanup deferred: " & ex.Message)
            Catch ex As SecurityException
                System.Diagnostics.Trace.TraceWarning("Download cleanup blocked: " & ex.Message)
            Finally
                guard.Dispose()
            End Try
        End Sub
    End Class

    ' Transport only. No network-supplied URL, key, redirect, or activation.
    ' The production launcher embeds the base URI at build time. Tests use a
    ' controlled message handler; production always creates its own client.
    Friend NotInheritable Class IndependentUpdateFeed
        Friend Shared Function ValidateBase(value As String) As Uri
            Dim parsed As Uri = Nothing
            If String.IsNullOrWhiteSpace(value) OrElse value.Length > 512 OrElse Not Uri.TryCreate(value, UriKind.Absolute, parsed) OrElse parsed.Scheme <> Uri.UriSchemeHttps OrElse parsed.HostNameType <> UriHostNameType.Dns OrElse Not parsed.IsDefaultPort OrElse parsed.UserInfo.Length <> 0 OrElse parsed.Query.Length <> 0 OrElse parsed.Fragment.Length <> 0 Then Throw New SecurityException("Update feed must be a pinned HTTPS DNS origin with no credentials, query, fragment or nondefault port.")
            If Not Regex.IsMatch(parsed.AbsolutePath, "\A/(?:[A-Za-z0-9_-]+/)+\z", RegexOptions.CultureInvariant) OrElse Not String.Equals(value, parsed.AbsoluteUri, StringComparison.Ordinal) Then Throw New SecurityException("Update feed base must be a canonical directory URL.")
            Return parsed
        End Function

        Friend Shared Function CreateClient() As HttpClient
            Dim handler As New SocketsHttpHandler With {
                .AllowAutoRedirect = False,
                .UseCookies = False,
                .AutomaticDecompression = DecompressionMethods.None,
                .ConnectTimeout = TimeSpan.FromSeconds(10),
                .MaxResponseHeadersLength = 16
            }
            Return New HttpClient(handler, True) With {.Timeout = Timeout.InfiniteTimeSpan}
        End Function

        Private Shared Function AssetUri(baseUri As Uri, architecture As String, name As String) As Uri
            If baseUri Is Nothing Then Throw New ArgumentNullException(NameOf(baseUri))
            ValidateBase(baseUri.AbsoluteUri)
            If architecture <> "x64" AndAlso architecture <> "x86" AndAlso architecture <> "arm64" Then Throw New SecurityException("Invalid feed architecture.")
            If String.IsNullOrEmpty(name) OrElse name.Length > 160 OrElse Not Regex.IsMatch(name, "\A[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+\z", RegexOptions.CultureInvariant) Then Throw New SecurityException("Invalid feed asset name.")
            Return New Uri(baseUri, architecture & "/" & name)
        End Function

        Private Shared Function Request(client As HttpClient, uri As Uri, minimum As Long, maximum As Long, cancellation As CancellationToken) As HttpResponseMessage
            cancellation.ThrowIfCancellationRequested()
            Using requestMessage As New HttpRequestMessage(HttpMethod.Get, uri)
                requestMessage.Headers.CacheControl = New CacheControlHeaderValue With {.NoCache = True, .NoStore = True}
                requestMessage.Headers.AcceptEncoding.ParseAdd("identity")
                Dim response = client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellation).GetAwaiter().GetResult()
                Try
                    If response.StatusCode <> HttpStatusCode.OK Then Throw New IOException("Update feed returned HTTP " & CInt(response.StatusCode) & ".")
                    If response.RequestMessage Is Nothing OrElse response.RequestMessage.RequestUri Is Nothing OrElse Not String.Equals(response.RequestMessage.RequestUri.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal) Then Throw New SecurityException("Unexpected update response origin or path.")
                    If response.Content.Headers.ContentEncoding.Count <> 0 Then Throw New SecurityException("Encoded update response is not accepted.")
                    Dim length = response.Content.Headers.ContentLength
                    If length.HasValue AndAlso (length.Value < minimum OrElse length.Value > maximum) Then Throw New SecurityException("Update response length outside limits.")
                    Return response
                Catch
                    response.Dispose()
                    Throw
                End Try
            End Using
        End Function

        Private Shared Function ReadMetadata(client As HttpClient, uri As Uri, minimum As Integer, maximum As Integer, cancellation As CancellationToken) As Byte()
            Using response = Request(client, uri, minimum, maximum, cancellation),
                  input = response.Content.ReadAsStreamAsync(cancellation).GetAwaiter().GetResult(),
                  output As New MemoryStream()
                Dim buffer(1023) As Byte
                Do
                    cancellation.ThrowIfCancellationRequested()
                    Dim count = input.ReadAsync(buffer.AsMemory(), cancellation).AsTask().GetAwaiter().GetResult()
                    If count = 0 Then Exit Do
                    If count > maximum - output.Length Then Throw New SecurityException("Update metadata exceeds its limit.")
                    output.Write(buffer, 0, count)
                Loop
                If output.Length < minimum OrElse (response.Content.Headers.ContentLength.HasValue AndAlso response.Content.Headers.ContentLength.Value <> output.Length) Then Throw New SecurityException("Incomplete update metadata.")
                Return output.ToArray()
            End Using
        End Function

        ' Nothing means the feed contains the current signed version. A
        ' previously failed version is explicitly rejected before a download.
        Friend Shared Function Check(client As HttpClient, baseUri As Uri, architecture As String, current As Version, highWater As Version, pinnedKey As Byte(), cancellation As CancellationToken) As IndependentUpdateManifest
            If current Is Nothing OrElse highWater Is Nothing OrElse highWater.CompareTo(current) < 0 Then Throw New SecurityException("Invalid update replay floor.")
            Using deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation)
                deadline.CancelAfter(TimeSpan.FromSeconds(20))
                Dim signed = ReadMetadata(client, AssetUri(baseUri, architecture, "release.json"), 1, IndependentUpdateManifest.MaxManifestBytes, deadline.Token)
                Dim signature = ReadMetadata(client, AssetUri(baseUri, architecture, "release.sig"), 384, 1024, deadline.Token)
                Dim manifest = IndependentUpdateManifest.VerifyFeed(signed, signature, pinnedKey, current, architecture)
                deadline.Token.ThrowIfCancellationRequested()
                If manifest.ReleaseVersion.Equals(IndependentUpdateState.Canonical(current)) Then Return Nothing
                If manifest.ReleaseVersion.CompareTo(IndependentUpdateState.Canonical(highWater)) <= 0 Then Throw New SecurityException("Feed release is at or below the recorded replay floor.")
                Return manifest
            End Using
        End Function

        ' Hold a private cache lease until the caller completes the trial.
        Friend Shared Function Download(client As HttpClient, baseUri As Uri, manifest As IndependentUpdateManifest, protectedRoot As String, cancellation As CancellationToken, Optional progress As Action(Of Integer) = Nothing) As IndependentDownloadLease
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            cancellation.ThrowIfCancellationRequested()
            Dim lease = IndependentDownloadLease.Acquire(protectedRoot, manifest, cancellation)
            Dim destination = lease.ArchivePath
            Try
                Using deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation)
                deadline.CancelAfter(TimeSpan.FromMinutes(15))
                Using response = Request(client, AssetUri(baseUri, manifest.Architecture, manifest.AssetName), manifest.ArchiveLength, manifest.ArchiveLength, deadline.Token)
                    Using input = response.Content.ReadAsStreamAsync(deadline.Token).GetAwaiter().GetResult(),
                          output As New FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
                        Dim buffer = System.Buffers.ArrayPool(Of Byte).Shared.Rent(1048576)
                        Try
                            Dim remaining = manifest.ArchiveLength
                            Dim lastPercent As Integer = 0
                            If progress IsNot Nothing Then progress(0)
                            While remaining > 0
                                deadline.Token.ThrowIfCancellationRequested()
                                Dim count = input.ReadAsync(buffer.AsMemory(0, CInt(Math.Min(remaining, 1048576L))), deadline.Token).AsTask().GetAwaiter().GetResult()
                                If count = 0 Then Throw New SecurityException("Downloaded archive is truncated.")
                                output.Write(buffer, 0, count)
                                remaining -= count
                                Dim percent = CInt(((manifest.ArchiveLength - remaining) * 100L) \ manifest.ArchiveLength)
                                If progress IsNot Nothing AndAlso percent <> lastPercent Then progress(percent)
                                lastPercent = percent
                            End While
                            If input.ReadAsync(buffer.AsMemory(0, 1), deadline.Token).AsTask().GetAwaiter().GetResult() <> 0 Then Throw New SecurityException("Downloaded archive exceeds signed length.")
                            output.Flush(True)
                            manifest.VerifyArchive(output, deadline.Token)
                        Finally
                            System.Buffers.ArrayPool(Of Byte).Shared.Return(buffer)
                        End Try
                    End Using
                    IndependentUpdateAccess.RequireFile(destination)
                    deadline.Token.ThrowIfCancellationRequested()
                End Using
                End Using
                Return lease
            Catch
                lease.Dispose()
                Throw
            End Try
        End Function
    End Class
End Namespace
