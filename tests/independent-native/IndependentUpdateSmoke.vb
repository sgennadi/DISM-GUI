Option Strict On
Imports System
Imports System.IO
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentUpdateSmoke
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
            End Try
            Require(rejected, caption)
        End Sub

        Public Sub Run()
            ' Test keys are ephemeral; no test key or production private key
            ' is embedded in the installed application or stored in the repo.
            Using publisher = RSA.Create(3072), attacker = RSA.Create(3072)
                Dim key = publisher.ExportSubjectPublicKeyInfo()
                Dim payload = Encoding.UTF8.GetBytes("independent update test archive")
                Dim json = JsonSerializer.Serialize(New With {.schema = 1, .product = IndependentUpdateManifest.ProductId, .channel = "stable", .architecture = "x64", .version = "1.2.3", .asset = "DISM-GUI-Independent-1.2.3-win-x64.zip", .bytes = payload.Length, .sha256 = Convert.ToHexString(SHA256.HashData(payload))})
                Dim manifest = Encoding.UTF8.GetBytes(json)
                Dim signature = publisher.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)
                Dim current As New Version(1, 2, 2, 0)
                Dim approved = IndependentUpdateManifest.Verify(manifest, signature, key, current, "x64")
                Require(approved.ReleaseVersion = New Version(1, 2, 3) AndAlso approved.ArchiveLength = payload.Length, "independent publisher-signed stable manifest accepted")
                Using archive As New MemoryStream(payload, False)
                    approved.VerifyArchive(archive, CancellationToken.None)
                End Using
                Require(True, "signed update archive SHA-256 verified")
                Reject(Sub() IndependentUpdateManifest.Verify(manifest, signature, attacker.ExportSubjectPublicKeyInfo(), current, "x64"), "untrusted publisher key rejected")
                Reject(Sub() IndependentUpdateManifest.Verify(manifest, attacker.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), key, current, "x64"), "attacker signature rejected")
                Reject(Sub() IndependentUpdateManifest.Verify(manifest, signature, Nothing, current, "x64"), "missing pinned publisher key rejected")
                Dim altered = Encoding.UTF8.GetBytes(json.Replace("1.2.3", "1.2.4", StringComparison.Ordinal))
                Reject(Sub() IndependentUpdateManifest.Verify(altered, signature, key, current, "x64"), "modified signed manifest rejected")
                Reject(Sub() IndependentUpdateManifest.Verify(manifest, signature, key, New Version(1, 2, 3), "x64"), "same-version replay rejected")
                Reject(Sub() IndependentUpdateManifest.Verify(manifest, signature, key, New Version(1, 3, 0), "x64"), "downgrade rejected")
                Dim confirmed = IndependentUpdateManifest.VerifyConfirmed(manifest, signature, key, New Version(1, 2, 3), "x64")
                Require(confirmed.ReleaseVersion.Equals(approved.ReleaseVersion), "exact confirmed release can be independently reauthenticated")
                IndependentUpdateFeedSmoke.Run(manifest, signature, key, payload)
                Reject(Sub() IndependentUpdateManifest.VerifyConfirmed(manifest, signature, key, current, "x64"), "confirmed verification rejects another signed version")
                Reject(Sub() IndependentUpdateManifest.VerifyConfirmed(manifest, signature, key, New Version(1, 2, 3), "arm64"), "confirmed verification rejects wrong architecture")
                Reject(Sub() IndependentUpdateManifest.VerifyConfirmed(manifest, signature, attacker.ExportSubjectPublicKeyInfo(), New Version(1, 2, 3), "x64"), "confirmed verification rejects untrusted publisher")
                Reject(Sub() IndependentUpdateManifest.Verify(manifest, signature, key, current, "arm64"), "wrong architecture rejected")
                For Each invalid In New String() {
                    json.Replace("""stable""", """preview""", StringComparison.Ordinal),
                    json.Replace(IndependentUpdateManifest.ProductId, "DISM-GUI-Legacy", StringComparison.Ordinal),
                    json.Replace("DISM-GUI-Independent-1.2.3-win-x64.zip", "../payload.zip", StringComparison.Ordinal),
                    json.Insert(1, """schema"":1,")
                }
                    Dim bytes = Encoding.UTF8.GetBytes(invalid)
                    Dim signed = publisher.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)
                    Reject(Sub() IndependentUpdateManifest.Verify(bytes, signed, key, current, "x64"), "invalid signed manifest policy rejected")
                Next
                Dim wrongPayload = CType(payload.Clone(), Byte())
                wrongPayload(0) = CByte(wrongPayload(0) Xor 1)
                Using archive As New MemoryStream(wrongPayload, False)
                    Reject(Sub() approved.VerifyArchive(archive, CancellationToken.None), "same-size tampered archive rejected")
                End Using
                Using archive As New MemoryStream(New Byte() {1, 2, 3}, False)
                    Reject(Sub() approved.VerifyArchive(archive, CancellationToken.None), "wrong archive size rejected")
                End Using
            End Using
        End Sub
    End Module
End Namespace
