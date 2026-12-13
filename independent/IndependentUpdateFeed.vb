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

        ' Download only after signed metadata is approved. Preserve a private
        ' incomplete download on failure; it cannot be used by the launcher.
        ' No directory is reused or recursively removed based on a feed name.
        Friend Shared Function Download(client As HttpClient, baseUri As Uri, manifest As IndependentUpdateManifest, protectedRoot As String, cancellation As CancellationToken, Optional progress As Action(Of Integer) = Nothing) As String
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            cancellation.ThrowIfCancellationRequested()
            IndependentUpdateAccess.RequireDirectory(protectedRoot, True)
            Dim parent = Path.Combine(protectedRoot, "downloads")
            If Not Directory.Exists(parent) Then IndependentUpdateAccess.CreatePrivateRoot(parent)
            IndependentUpdateAccess.RequireDirectory(parent, True)
            Dim folder = Path.Combine(parent, "download-" & Guid.NewGuid().ToString("N"))
            Dim destination = Path.Combine(folder, manifest.AssetName)
            Using deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation)
                deadline.CancelAfter(TimeSpan.FromMinutes(15))
                Using response = Request(client, AssetUri(baseUri, manifest.Architecture, manifest.AssetName), manifest.ArchiveLength, manifest.ArchiveLength, deadline.Token)
                    IndependentUpdateAccess.CreatePrivateRoot(folder)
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
            Return destination
        End Function
    End Class
End Namespace
