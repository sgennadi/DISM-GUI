Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text.Json
Imports System.Threading

Namespace IndependentDismGui
    ' Trust primitive only. This does not download, extract, execute or install
    ' updates. A future caller must supply a separately provisioned publisher
    ' public key embedded in the installed application, NEVER a downloaded key.
    Friend NotInheritable Class IndependentUpdateManifest
        Public Const ProductId As String = "DISM-GUI-Independent"
        Public Const MaxManifestBytes As Integer = 16384
        Public Const MaxArchiveBytes As Long = 1073741824L
        Public ReadOnly Property ReleaseVersion As Version
        Public ReadOnly Property Architecture As String
        Public ReadOnly Property AssetName As String
        Public ReadOnly Property ArchiveLength As Long
        Private ReadOnly archiveDigest As Byte()
        Private ReadOnly signedManifest As Byte()
        Private ReadOnly detachedSignature As Byte()

        Private Sub New(releaseVersion As Version, architecture As String, assetName As String, archiveLength As Long, digest As Byte(), signedBytes As Byte(), signature As Byte())
            Me.ReleaseVersion = releaseVersion
            Me.Architecture = architecture
            Me.AssetName = assetName
            Me.ArchiveLength = archiveLength
            archiveDigest = CType(digest.Clone(), Byte())
            signedManifest = CType(signedBytes.Clone(), Byte())
            detachedSignature = CType(signature.Clone(), Byte())
        End Sub

        Friend Function CopySignedManifest() As Byte()
            Return CType(signedManifest.Clone(), Byte())
        End Function

        Friend Function CopyDetachedSignature() As Byte()
            Return CType(detachedSignature.Clone(), Byte())
        End Function

        Private Shared Function ReadString(fields As Dictionary(Of String, JsonElement), name As String) As String
            Dim element As JsonElement
            If Not fields.TryGetValue(name, element) OrElse element.ValueKind <> JsonValueKind.String Then Throw New SecurityException("Missing or invalid signed field: " & name)
            Return element.GetString()
        End Function

        Private Shared Function ReadLength(fields As Dictionary(Of String, JsonElement), name As String) As Long
            Dim element As JsonElement
            Dim value As Long
            If Not fields.TryGetValue(name, element) OrElse element.ValueKind <> JsonValueKind.Number OrElse Not element.TryGetInt64(value) Then Throw New SecurityException("Invalid signed integer: " & name)
            Return value
        End Function

        Private Shared Function ParseReleaseVersion(value As String) As Version
            If String.IsNullOrEmpty(value) OrElse value.Length > 43 Then Throw New SecurityException("Invalid release version.")
            Dim parts = value.Split("."c)
            If parts.Length <> 3 Then Throw New SecurityException("Only canonical stable major.minor.patch releases are accepted.")
            Dim numbers(2) As Integer
            For i As Integer = 0 To 2
                If Not Integer.TryParse(parts(i), NumberStyles.None, CultureInfo.InvariantCulture, numbers(i)) OrElse numbers(i) < 0 OrElse Not String.Equals(parts(i), numbers(i).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) Then Throw New SecurityException("Invalid release version component.")
            Next
            Return New Version(numbers(0), numbers(1), numbers(2))
        End Function

        Private Shared Function IsArchitecture(value As String) As Boolean
            Return value = "x86" OrElse value = "x64" OrElse value = "arm64"
        End Function

        Friend Shared Function Verify(manifest As Byte(), signature As Byte(), trustedPublisherSpki As Byte(), currentVersion As Version, expectedArchitecture As String) As IndependentUpdateManifest
            Return VerifyCore(manifest, signature, trustedPublisherSpki, currentVersion, expectedArchitecture, False, False)
        End Function

        ' Re-authenticate only the exact already-confirmed release. This does
        ' not authorize installing an old release or reset the replay floor.
        Friend Shared Function VerifyConfirmed(manifest As Byte(), signature As Byte(), trustedPublisherSpki As Byte(), confirmedVersion As Version, expectedArchitecture As String) As IndependentUpdateManifest
            Return VerifyCore(manifest, signature, trustedPublisherSpki, confirmedVersion, expectedArchitecture, True, False)
        End Function

        ' Read a signed feed entry that may refer to the currently installed
        ' version. This does not authorize a same-version installation.
        Friend Shared Function VerifyFeed(manifest As Byte(), signature As Byte(), trustedPublisherSpki As Byte(), currentVersion As Version, expectedArchitecture As String) As IndependentUpdateManifest
            Return VerifyCore(manifest, signature, trustedPublisherSpki, currentVersion, expectedArchitecture, False, True)
        End Function

        Private Shared Function VerifyCore(manifest As Byte(), signature As Byte(), trustedPublisherSpki As Byte(), currentVersion As Version, expectedArchitecture As String, exactVersion As Boolean, allowCurrent As Boolean) As IndependentUpdateManifest
            If manifest Is Nothing OrElse manifest.Length = 0 OrElse manifest.Length > MaxManifestBytes OrElse signature Is Nothing OrElse signature.Length < 384 OrElse signature.Length > 1024 OrElse trustedPublisherSpki Is Nothing OrElse trustedPublisherSpki.Length = 0 OrElse trustedPublisherSpki.Length > 4096 Then Throw New SecurityException("Signed release metadata or trusted publisher key is unavailable.")
            If currentVersion Is Nothing OrElse currentVersion.Build < 0 OrElse Not IsArchitecture(expectedArchitecture) Then Throw New SecurityException("Invalid installed release identity.")
            ' Snapshot mutable caller buffers before signature verification.
            Dim signedBytes = CType(manifest.Clone(), Byte())
            Dim detached = CType(signature.Clone(), Byte())
            Dim keyBytes = CType(trustedPublisherSpki.Clone(), Byte())
            Try
                Using publisher = RSA.Create()
                    Dim consumed As Integer
                    publisher.ImportSubjectPublicKeyInfo(keyBytes, consumed)
                    If consumed <> keyBytes.Length OrElse publisher.KeySize < 3072 OrElse publisher.KeySize > 8192 OrElse detached.Length <> publisher.KeySize \ 8 OrElse Not publisher.VerifyData(signedBytes, detached, HashAlgorithmName.SHA256, RSASignaturePadding.Pss) Then Throw New SecurityException("Publisher signature verification failed.")
                End Using
            Catch ex As CryptographicException
                Throw New SecurityException("Invalid trusted publisher key or signature.", ex)
            End Try

            Try
                Using document = JsonDocument.Parse(signedBytes.AsMemory(), New JsonDocumentOptions With {.MaxDepth = 4, .AllowTrailingCommas = False, .CommentHandling = JsonCommentHandling.Disallow})
                    If document.RootElement.ValueKind <> JsonValueKind.Object Then Throw New SecurityException("Expected a signed release manifest object.")
                    Dim fields As New Dictionary(Of String, JsonElement)(StringComparer.Ordinal)
                    For Each item In document.RootElement.EnumerateObject()
                        If Not fields.TryAdd(item.Name, item.Value) Then Throw New SecurityException("Duplicate signed release field: " & item.Name)
                    Next
                    If fields.Count <> 8 OrElse ReadLength(fields, "schema") <> 1L Then Throw New SecurityException("Unsupported signed release manifest schema.")
                    If ReadString(fields, "product") <> ProductId OrElse ReadString(fields, "channel") <> "stable" Then Throw New SecurityException("Release belongs to another product or channel.")
                    Dim architecture = ReadString(fields, "architecture")
                    If Not String.Equals(architecture, expectedArchitecture, StringComparison.Ordinal) Then Throw New SecurityException("Release architecture mismatch.")
                    Dim version = ParseReleaseVersion(ReadString(fields, "version"))
                    Dim installed = New Version(currentVersion.Major, currentVersion.Minor, currentVersion.Build)
                    If exactVersion Then
                        If Not version.Equals(installed) Then Throw New SecurityException("Signed release does not match the confirmed journal version.")
                    ElseIf version.CompareTo(installed) < 0 OrElse (Not allowCurrent AndAlso version.Equals(installed)) Then
                        Throw New SecurityException("Replay, downgrade or same-version release rejected.")
                    End If
                    Dim asset = ReadString(fields, "asset")
                    Dim expectedAsset = ProductId & "-" & version.ToString(3) & "-win-" & architecture & ".zip"
                    If Not String.Equals(asset, expectedAsset, StringComparison.Ordinal) Then Throw New SecurityException("Release asset name does not match signed identity.")
                    Dim length = ReadLength(fields, "bytes")
                    If length < 1 OrElse length > MaxArchiveBytes Then Throw New SecurityException("Release archive size outside accepted limits.")
                    Dim hex = ReadString(fields, "sha256")
                    If hex Is Nothing OrElse hex.Length <> 64 Then Throw New SecurityException("Invalid release SHA-256.")
                    Dim digest As Byte()
                    Try
                        digest = Convert.FromHexString(hex)
                    Catch ex As FormatException
                        Throw New SecurityException("Invalid release SHA-256.", ex)
                    End Try
                    Return New IndependentUpdateManifest(version, architecture, asset, length, digest, signedBytes, detached)
                End Using
            Catch ex As JsonException
                Throw New SecurityException("Invalid signed release JSON.", ex)
            End Try
        End Function

        ' Caller must retain an exclusive-to-writes archive lease until later
        ' extraction/installation has completed. This routine does not open
        ' paths or authorize execution and cannot secure a mutable file itself.
        Friend Sub VerifyArchive(archive As Stream, cancellation As CancellationToken)
            If archive Is Nothing OrElse Not archive.CanRead OrElse Not archive.CanSeek OrElse archive.Length <> ArchiveLength Then Throw New SecurityException("Update archive size does not match the signed manifest.")
            cancellation.ThrowIfCancellationRequested()
            archive.Position = 0
            Dim buffer = System.Buffers.ArrayPool(Of Byte).Shared.Rent(1048576)
            Try
                Using digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    Dim remaining = ArchiveLength
                    While remaining > 0
                        cancellation.ThrowIfCancellationRequested()
                        Dim count = archive.Read(buffer, 0, CInt(Math.Min(remaining, 1048576L)))
                        If count = 0 Then Throw New SecurityException("Update archive is truncated.")
                        digest.AppendData(buffer, 0, count)
                        remaining -= count
                    End While
                    cancellation.ThrowIfCancellationRequested()
                    If archive.ReadByte() <> -1 OrElse Not CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), archiveDigest) Then Throw New SecurityException("Update archive digest does not match the publisher-signed manifest.")
                End Using
            Finally
                System.Buffers.ArrayPool(Of Byte).Shared.Return(buffer)
            End Try
        End Sub
    End Class
End Namespace
