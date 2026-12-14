Option Strict On
Imports System
Imports System.IO
Imports System.Linq
Imports System.Net
Imports System.Net.Http
Imports System.Security
Imports System.Threading
Imports System.Threading.Tasks
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentUpdateFeedSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Sub Reject(action As Action, caption As String)
            Dim rejected As Boolean = False
            Try
                action()
            Catch ex As SecurityException
                rejected = True
            Catch ex As IOException
                rejected = True
            End Try
            Require(rejected, caption)
        End Sub

        Private NotInheritable Class FixtureHandler
            Inherits HttpMessageHandler
            Private ReadOnly manifest As Byte()
            Private ReadOnly signature As Byte()
            Private ReadOnly payload As Byte()
            Public Property Redirect As Boolean
            Public Property WrongOrigin As Boolean
            Public Property Encoded As Boolean
            Public ReadOnly Requests As New System.Collections.Generic.List(Of String)()

            Public Sub New(manifest As Byte(), signature As Byte(), payload As Byte())
                Me.manifest = manifest
                Me.signature = signature
                Me.payload = payload
            End Sub

            Protected Overrides Function SendAsync(request As HttpRequestMessage, cancellationToken As CancellationToken) As Task(Of HttpResponseMessage)
                cancellationToken.ThrowIfCancellationRequested()
                Requests.Add(request.RequestUri.AbsoluteUri)
                Dim data As Byte()
                Select Case request.RequestUri.Segments.Last()
                    Case "release.json"
                        data = manifest
                    Case "release.sig"
                        data = signature
                    Case "DISM-GUI-Independent-1.2.3-win-x64.zip"
                        data = payload
                    Case Else
                        Throw New InvalidOperationException("Unexpected fixture URL.")
                End Select
                Dim response As New HttpResponseMessage(If(Redirect, HttpStatusCode.Redirect, HttpStatusCode.OK)) With {
                    .RequestMessage = If(WrongOrigin, New HttpRequestMessage(HttpMethod.Get, "https://other.example.net/file"), request),
                    .Content = New ByteArrayContent(data)
                }
                If Redirect Then response.Headers.Location = New Uri("https://other.example.net/file")
                If Encoded Then response.Content.Headers.ContentEncoding.Add("gzip")
                Return Task.FromResult(response)
            End Function
        End Class

        Public Sub Run(manifest As Byte(), signature As Byte(), key As Byte(), payload As Byte())
            Dim baseUri = IndependentUpdateFeed.ValidateBase("https://updates.example.com/stable/")
            For Each invalid In New String() {"http://updates.example.com/stable/", "https://updates.example.com:444/stable/", "https://user@updates.example.com/stable/", "https://updates.example.com/stable/?x=1", "https://updates.example.com/stable/#x", "https://updates.example.com/a/../stable/", "https://updates.example.com/stable", "https://127.0.0.1/stable/", "https://updates.example.com/%73table/"}
                Reject(Sub() IndependentUpdateFeed.ValidateBase(invalid), "noncanonical or insecure feed base rejected")
            Next
            Dim oldVersion As New Version(1, 2, 2)
            Dim newVersion As New Version(1, 2, 3)
            Dim fixture As New FixtureHandler(manifest, signature, payload)
            Dim root = Path.Combine(Path.GetTempPath(), "update-feed-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(root)
            Try
                Using client As New HttpClient(fixture)
                    Dim approved = IndependentUpdateFeed.Check(client, baseUri, "x64", oldVersion, oldVersion, key, CancellationToken.None)
                    Require(approved IsNot Nothing AndAlso approved.ReleaseVersion.Equals(newVersion), "signed HTTPS feed advertises newer release")
                    Require(fixture.Requests.Count = 2 AndAlso fixture.Requests(0) = "https://updates.example.com/stable/x64/release.json" AndAlso fixture.Requests(1) = "https://updates.example.com/stable/x64/release.sig", "metadata requests pinned to exact architecture paths")
                    Dim cache = Path.Combine(root, "downloads")
                    IndependentUpdateAccess.CreatePrivateRoot(cache)
                    Dim stale = Path.Combine(cache, "lease-" & Guid.NewGuid().ToString("N"))
                    IndependentUpdateAccess.CreatePrivateRoot(stale)
                    File.WriteAllBytes(Path.Combine(stale, approved.AssetName), payload)
                    Dim legacy = Path.Combine(cache, "download-" & Guid.NewGuid().ToString("N"))
                    IndependentUpdateAccess.CreatePrivateRoot(legacy)
                    Dim owned As String = Nothing
                    Using download = IndependentUpdateFeed.Download(client, baseUri, approved, root, CancellationToken.None)
                        Dim archive = download.ArchivePath
                        owned = Path.GetDirectoryName(archive)
                        Require(File.ReadAllBytes(archive).SequenceEqual(payload) AndAlso fixture.Requests.Count = 3 AndAlso fixture.Requests(2) = "https://updates.example.com/stable/x64/" & approved.AssetName, "downloaded exact signed archive from pinned path")
                        Require(Not Directory.Exists(stale) AndAlso Directory.Exists(legacy), "abandoned lease cleaned without deleting legacy directory")
                        Reject(Sub() IndependentUpdateFeed.Download(client, baseUri, approved, root, CancellationToken.None), "competing download blocked by active lease")
                        Require(File.Exists(archive) AndAlso fixture.Requests.Count = 3, "active archive preserved during contention")
                    End Using
                    Require(Not Directory.Exists(owned), "completed lease removed")
                    Require(IndependentUpdateFeed.Check(client, baseUri, "x64", newVersion, newVersion, key, CancellationToken.None) Is Nothing, "current signed feed version is a no-op")
                    Dim requestCount = fixture.Requests.Count
                    Reject(Sub() IndependentUpdateFeed.Check(client, baseUri, "x64", oldVersion, newVersion, key, CancellationToken.None), "failed version replay rejected by feed before download")
                    Require(fixture.Requests.Count = requestCount + 2, "replayed version fetched metadata only")
                    fixture.Redirect = True
                    Reject(Sub() IndependentUpdateFeed.Check(client, baseUri, "x64", oldVersion, oldVersion, key, CancellationToken.None), "redirect response rejected")
                    fixture.Redirect = False
                    fixture.WrongOrigin = True
                    Reject(Sub() IndependentUpdateFeed.Check(client, baseUri, "x64", oldVersion, oldVersion, key, CancellationToken.None), "changed response URI rejected")
                    fixture.WrongOrigin = False
                    fixture.Encoded = True
                    Reject(Sub() IndependentUpdateFeed.Check(client, baseUri, "x64", oldVersion, oldVersion, key, CancellationToken.None), "encoded response rejected")
                    fixture.Encoded = False
                    Dim corrupt = CType(payload.Clone(), Byte())
                    corrupt(0) = CByte(corrupt(0) Xor 1)
                    Using bad As New HttpClient(New FixtureHandler(manifest, signature, corrupt))
                        Reject(Sub() IndependentUpdateFeed.Download(bad, baseUri, approved, root, CancellationToken.None), "same-size corrupted download rejected")
                    End Using
                    Using bad As New HttpClient(New FixtureHandler(manifest, signature, New Byte() {1}))
                        Reject(Sub() IndependentUpdateFeed.Download(bad, baseUri, approved, root, CancellationToken.None), "short download rejected")
                    End Using
                    Require(Not Directory.EnumerateDirectories(cache, "lease-*").Any(), "failed download cache removed")
                    Dim unknown = Path.Combine(cache, "lease-" & Guid.NewGuid().ToString("N"))
                    IndependentUpdateAccess.CreatePrivateRoot(unknown)
                    Dim marker = Path.Combine(unknown, "do-not-delete.txt")
                    File.WriteAllText(marker, "unknown")
                    Reject(Sub() IndependentUpdateFeed.Download(client, baseUri, approved, root, CancellationToken.None), "unknown cache content rejected")
                    Require(File.Exists(marker), "unknown cache content not deleted")
                    File.Delete(marker)
                    Directory.Delete(unknown, False)
                    For i As Integer = 1 To 8
                        IndependentUpdateAccess.CreatePrivateRoot(Path.Combine(cache, "download-" & Guid.NewGuid().ToString("N")))
                    Next
                    Reject(Sub() IndependentUpdateFeed.Download(client, baseUri, approved, root, CancellationToken.None), "legacy cache count capped")
                    Require(Directory.EnumerateDirectories(cache, "download-*").Count() = 9, "legacy cache preserved")
                    Dim invalidSignature = CType(signature.Clone(), Byte())
                    invalidSignature(0) = CByte(invalidSignature(0) Xor 1)
                    Using bad As New HttpClient(New FixtureHandler(manifest, invalidSignature, payload))
                        Reject(Sub() IndependentUpdateFeed.Check(bad, baseUri, "x64", oldVersion, oldVersion, key, CancellationToken.None), "untrusted feed signature rejected")
                    End Using
                    Using bad As New HttpClient(New FixtureHandler(New Byte(IndependentUpdateManifest.MaxManifestBytes) {}, signature, payload))
                        Reject(Sub() IndependentUpdateFeed.Check(bad, baseUri, "x64", oldVersion, oldVersion, key, CancellationToken.None), "oversized feed metadata rejected")
                    End Using
                    Using cancelled As New CancellationTokenSource()
                        cancelled.Cancel()
                        Dim stopped As Boolean = False
                        Try
                            IndependentUpdateFeed.Check(client, baseUri, "x64", oldVersion, oldVersion, key, cancelled.Token)
                        Catch ex As OperationCanceledException
                            stopped = True
                        End Try
                        Require(stopped, "cancelled feed operation does not proceed")
                    End Using
                End Using
            Finally
                Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
