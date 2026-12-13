Option Strict On
Imports System
Imports System.IO
Imports System.IO.Compression
Imports System.Runtime.InteropServices
Imports System.Security
Imports System.Security.AccessControl
Imports System.Security.Cryptography
Imports System.Security.Principal
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentUpdateLaunchSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Function MakeRelease(root As String, gui As String, architecture As String, version As Version, current As Version, publisher As RSA) As (Archive As String, Manifest As IndependentUpdateManifest)
            Dim name = IndependentUpdateManifest.ProductId & "-" & version.ToString(3) & "-win-" & architecture & ".zip"
            Dim archivePath = Path.Combine(root, name)
            Using zip = ZipFile.Open(archivePath, ZipArchiveMode.Create)
                zip.CreateEntryFromFile(Path.Combine(gui, IndependentUpdateArchive.ExecutableName), IndependentUpdateArchive.ExecutableName)
                For Each dll In Directory.GetFiles(Path.Combine(gui, "native", architecture), "*.dll", SearchOption.TopDirectoryOnly)
                    zip.CreateEntryFromFile(dll, "native/" & architecture & "/" & Path.GetFileName(dll))
                Next
            End Using
            Dim digest As String
            Using input = File.OpenRead(archivePath)
                digest = Convert.ToHexString(SHA256.HashData(input))
            End Using
            Dim signed = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(New With {.schema = 1, .product = IndependentUpdateManifest.ProductId, .channel = "stable", .architecture = architecture, .version = version.ToString(3), .asset = name, .bytes = New FileInfo(archivePath).Length, .sha256 = digest}))
            Return (archivePath, IndependentUpdateManifest.Verify(signed, publisher.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), publisher.ExportSubjectPublicKeyInfo(), current, architecture))
        End Function

        Private Sub RejectReply(reply As String, challenge As String, architecture As String, version As Version)
            Dim rejected As Boolean
            Try
                IndependentUpdateHealth.ValidateReply(reply, challenge, architecture, version)
            Catch ex As SecurityException
                rejected = True
            End Try
            Require(rejected, "invalid candidate readiness response rejected")
        End Sub

        Public Sub Run(args As String())
            If args.Length <> 2 Then Throw New ArgumentException("Expected published GUI fixture directory.")
            Dim gui = Path.GetFullPath(args(1))
            Dim architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            Dim current As New Version(1, 2, 2)
            Dim nextVersion As New Version(1, 2, 3)
            Dim challenge = New String("A"c, 64)
            Dim valid = "READY|" & challenge & "|" & architecture & "|1.2.3.0|96"
            Require(IndependentUpdateHealth.ValidateReply(valid & vbCrLf, challenge, architecture, nextVersion) = 96, "canonical challenge-bound startup response")
            RejectReply(valid.Replace(challenge, New String("B"c, 64), StringComparison.Ordinal), challenge, architecture, nextVersion)
            RejectReply(valid.Replace("|" & architecture & "|", "|invalid|", StringComparison.Ordinal), challenge, architecture, nextVersion)
            RejectReply(valid.Replace("1.2.3.0", "1.2.4.0", StringComparison.Ordinal), challenge, architecture, nextVersion)
            RejectReply(valid & vbLf & valid, challenge, architecture, nextVersion)
            RejectReply(valid.Replace("|96", "|999", StringComparison.Ordinal), challenge, architecture, nextVersion)
            RejectReply(Nothing, challenge, architecture, nextVersion)
            RejectReply(New String("X"c, 4097), challenge, architecture, nextVersion)
            RejectReply(valid.Replace("1.2.3.0", "1.2.3.1", StringComparison.Ordinal), challenge, architecture, nextVersion)
            Dim root = Path.Combine(Path.GetTempPath(), "update-launch-" & Guid.NewGuid().ToString("N"))
            Dim acl As New DirectorySecurity()
            acl.SetAccessRuleProtection(True, False)
            Using identity = WindowsIdentity.GetCurrent()
                For Each sid In New SecurityIdentifier() {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
                    acl.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
                Next
            End Using
            FileSystemAclExtensions.CreateDirectory(acl, root)
            Try
                Dim previous = Path.Combine(root, "versions", architecture, current.ToString(3))
                Directory.CreateDirectory(previous)
                Dim oldExe = Path.Combine(previous, IndependentUpdateArchive.ExecutableName)
                File.WriteAllBytes(oldExe, New Byte() {7})
                Using journal = IndependentUpdateJournal.Provision(root, architecture, current)
                End Using
                Using publisher = RSA.Create(3072)
                    Dim first = MakeRelease(root, gui, architecture, nextVersion, current, publisher)
                    Using trial = IndependentUpdateTrial.Prepare(root, first.Manifest, first.Archive, current, CancellationToken.None)
                        Dim dpi = trial.RunStartupHealthAndConfirm(CancellationToken.None)
                        Require(dpi >= 48, "actual signed GUI fixture started from locked trial slot; DPI=" & dpi)
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(nextVersion) AndAlso journal.State.Pending Is Nothing, "real candidate health confirms activation journal")
                    End Using
                    Dim pinnedKey = publisher.ExportSubjectPublicKeyInfo()
                    Dim confirmedDirectory As String
                    Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        confirmed.CheckPayload(CancellationToken.None)
                        confirmedDirectory = confirmed.ReleaseDirectory
                        Require(confirmed.ReleaseVersion.Equals(nextVersion) AndAlso confirmed.Architecture = architecture, "confirmed slot reauthenticated from persisted signed proof")
                        Dim blocked As Boolean = False
                        Try
                            Using writer As New FileStream(Path.Combine(confirmedDirectory, IndependentUpdateArchive.ExecutableName), FileMode.Open, FileAccess.Write, FileShare.Read)
                            End Using
                        Catch ex As IOException
                            blocked = True
                        End Try
                        Require(blocked, "confirmed executable locked while launcher lease is held")
                    End Using
                    Dim wrongVersion As New Version(1, 2, 4)
                    Dim second = MakeRelease(root, gui, architecture, wrongVersion, nextVersion, publisher)
                    Dim rejected As Boolean
                    Using trial = IndependentUpdateTrial.Prepare(root, second.Manifest, second.Archive, nextVersion, CancellationToken.None)
                        Try
                            trial.RunStartupHealthAndConfirm(CancellationToken.None)
                        Catch ex As SecurityException
                            rejected = True
                        End Try
                    End Using
                    Require(rejected, "signed candidate with mismatched running assembly version rejected")
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(nextVersion) AndAlso journal.State.Pending Is Nothing AndAlso journal.State.HighWater.Equals(wrongVersion), "failed actual candidate rolled back without replay")
                    End Using
                    Dim cancelledVersion As New Version(1, 2, 5)
                    Dim third = MakeRelease(root, gui, architecture, cancelledVersion, nextVersion, publisher)
                    Using trial = IndependentUpdateTrial.Prepare(root, third.Manifest, third.Archive, nextVersion, CancellationToken.None)
                        Using stopSource As New CancellationTokenSource()
                            stopSource.Cancel()
                            rejected = False
                            Try
                                trial.RunStartupHealthAndConfirm(stopSource.Token)
                            Catch ex As OperationCanceledException
                                rejected = True
                            End Try
                        End Using
                        Require(rejected, "cancelled startup trial rejected before launch")
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(nextVersion) AndAlso journal.State.Pending Is Nothing AndAlso journal.State.HighWater.Equals(cancelledVersion), "cancelled startup trial rolls back and preserves replay floor")
                    End Using
                    Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        Require(confirmed.ReleaseVersion.Equals(nextVersion) AndAlso confirmed.ReleaseDirectory = confirmedDirectory, "rollback opens only authenticated confirmed version, not failed newer slots")
                    End Using
                    Dim proofDirectory = IndependentUpdateProof.ProofDirectory(root, architecture, nextVersion)
                    Dim signaturePath = Path.Combine(proofDirectory, "release.sig")
                    Dim validSignature = File.ReadAllBytes(signaturePath)
                    Dim changedSignature = CType(validSignature.Clone(), Byte())
                    changedSignature(0) = CByte(changedSignature(0) Xor 1)
                    File.WriteAllBytes(signaturePath, changedSignature)
                    Try
                        rejected = False
                        Try
                            Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                            End Using
                        Catch ex As SecurityException
                            rejected = True
                        End Try
                        Require(rejected, "tampered persisted signature blocks confirmed slot")
                    Finally
                        File.WriteAllBytes(signaturePath, validSignature)
                    End Try
                    Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        confirmed.CheckPayload(CancellationToken.None)
                    End Using
                    File.Delete(signaturePath)
                    rejected = False
                    Try
                        Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        End Using
                    Catch ex As FileNotFoundException
                        rejected = True
                    End Try
                    Require(rejected, "missing persisted proof blocks confirmed slot")
                    File.WriteAllBytes(signaturePath, validSignature)
                    Dim confirmedExe = Path.Combine(confirmedDirectory, IndependentUpdateArchive.ExecutableName)
                    Using writer As New FileStream(confirmedExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                        Dim old = writer.ReadByte()
                        writer.Position = 0
                        writer.WriteByte(CByte(old Xor 1))
                    End Using
                    rejected = False
                    Try
                        Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        End Using
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected, "tampered confirmed executable rejected despite valid signed proof")
                    Require(File.ReadAllBytes(oldExe)(0) = 7, "real trial never overwrites previous executable")
                End Using
            Finally
                Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
