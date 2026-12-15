Option Strict On
Imports System
Imports System.IO
Imports System.IO.Compression
Imports System.Runtime.InteropServices
Imports System.Security
Imports System.Security.AccessControl
Imports System.Security.Principal
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentUpdateSlotsSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Function MakeRelease(root As String, publisher As RSA, version As String, architecture As String, Optional badExecutable As Boolean = False) As (Archive As String, Manifest As IndependentUpdateManifest)
            Dim name = "DISM-GUI-Independent-" & version & "-win-" & architecture & ".zip"
            Dim archivePath = Path.Combine(root, name)
            Using zip = ZipFile.Open(archivePath, ZipArchiveMode.Create)
                Dim dll = Path.Combine(AppContext.BaseDirectory, "native", architecture, "libwim-15.dll")
                zip.CreateEntryFromFile(If(badExecutable, dll, Environment.ProcessPath), IndependentUpdateArchive.ExecutableName)
                zip.CreateEntryFromFile(dll, "native/" & architecture & "/libwim-15.dll")
            End Using
            Dim bytes = File.ReadAllBytes(archivePath)
            Dim manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(New With {.schema = 1, .product = IndependentUpdateManifest.ProductId, .channel = "stable", .architecture = architecture, .version = version, .asset = name, .bytes = bytes.Length, .sha256 = Convert.ToHexString(SHA256.HashData(bytes))}))
            Return (archivePath, IndependentUpdateManifest.VerifyConfirmed(manifest, publisher.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), publisher.ExportSubjectPublicKeyInfo(), Global.System.Version.Parse(version), architecture))
        End Function

        ' Structural fixture transitions only; normal activation still uses
        ' the separate real GUI startup health tests.
        Private Sub RetentionRegression(workspace As String, architecture As String, publisher As RSA)
            Dim root = Path.Combine(workspace, "retention-install")
            Dim key = publisher.ExportSubjectPublicKeyInfo()
            Dim baseline = MakeRelease(workspace, publisher, "2.0.0", architecture)
            IndependentUpdateBootstrap.ProvisionNew(root, baseline.Manifest, baseline.Archive, baseline.Manifest.ReleaseVersion, architecture, key, CancellationToken.None, structuralFixtureOnly:=True)
            Dim versions = Path.Combine(root, "versions", architecture)
            Dim proofs = Path.Combine(root, "proofs", architecture)
            Dim current = baseline.Manifest.ReleaseVersion
            ' Provision complete signed pairs directly to exercise retention
            ' with multiple journal transitions, not fake application health.
            For Each version In New String() {"2.1.0", "2.2.0", "2.3.0", "2.4.0"}
                Dim release = MakeRelease(workspace, publisher, version, architecture)
                Using journal = IndependentUpdateJournal.Open(root)
                    Using staging = IndependentUpdateArchive.Stage(release.Manifest, release.Archive, versions, CancellationToken.None)
                        Directory.Move(staging.StagingDirectory, Path.Combine(versions, version))
                    End Using
                    IndependentUpdateProof.Save(root, release.Manifest, release.Archive, CancellationToken.None)
                    journal.BeginTrial(release.Manifest, current)
                    If version = "2.4.0" Then
                        journal.RollbackTrial(release.Manifest.ReleaseVersion)
                    Else
                        journal.ConfirmTrial(release.Manifest.ReleaseVersion)
                        current = release.Manifest.ReleaseVersion
                    End If
                End Using
            Next
            Dim old = Path.Combine(versions, "2.0.0")
            Dim bad = Path.Combine(versions, "2.1.0")
            Dim marker = Path.Combine(bad, "unexpected.txt")
            File.WriteAllText(marker, "keep")
            Dim orphan = Path.Combine(versions, "1.9.0")
            IndependentUpdateAccess.CreatePrivateRoot(orphan)
            Dim interrupted = Path.Combine(proofs, "1.8.0")
            IndependentUpdateAccess.CreatePrivateRoot(interrupted)
            Dim nextRelease = MakeRelease(workspace, publisher, "2.5.0", architecture)
            Using trial = IndependentUpdateTrial.Prepare(root, nextRelease.Manifest, nextRelease.Archive, current, key, CancellationToken.None)
                Require(Not Directory.Exists(old) AndAlso Not Directory.Exists(Path.Combine(proofs, "2.0.0")), "authenticated obsolete pair retired before staging")
                Require(File.Exists(marker) AndAlso Directory.Exists(Path.Combine(proofs, "2.1.0")), "damaged old slot and its proof preserved")
                Require(Directory.Exists(orphan) AndAlso Directory.Exists(interrupted), "unknown and interrupted retirement remnants preserved")
                For Each version In New String() {"2.2.0", "2.3.0", "2.4.0"}
                    Require(Directory.Exists(Path.Combine(versions, version)) AndAlso Directory.Exists(Path.Combine(proofs, version)), "retention preserves previous/current/newer failed pair " & version)
                Next
            End Using
            Using journal = IndependentUpdateJournal.Open(root)
                Require(journal.State.Confirmed.Equals(current) AndAlso journal.State.PreviousConfirmed.Equals(New Version(2, 2, 0)) AndAlso journal.State.HighWater.Equals(New Version(2, 5, 0)) AndAlso journal.State.Pending Is Nothing, "retirement and rollback preserve confirmed history and replay floor")
            End Using
            Using confirmed = IndependentConfirmedRelease.Open(root, key, CancellationToken.None)
                confirmed.CheckPayload(CancellationToken.None)
            End Using
            ' A damaged previous proof must prevent pruning even when another
            ' old pair becomes valid again. No automatic reset or repair.
            File.Delete(marker)
            Dim previousSignature = Path.Combine(proofs, "2.2.0", "release.sig")
            Dim originalSignature = File.ReadAllBytes(previousSignature)
            Dim damaged = CType(originalSignature.Clone(), Byte())
            damaged(0) = CByte(damaged(0) Xor 1)
            File.WriteAllBytes(previousSignature, damaged)
            Using journal = IndependentUpdateJournal.Open(root)
                IndependentReleaseStorage.RetireObsolete(root, journal, key, CancellationToken.None)
                Require(Directory.Exists(bad) AndAlso Directory.Exists(Path.Combine(proofs, "2.1.0")), "damaged previous proof disables retirement")
            End Using
            File.WriteAllBytes(previousSignature, originalSignature)
        End Sub

        Public Sub Run()
            Dim workspace = Path.Combine(Path.GetTempPath(), "update-slots-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(workspace)
            Dim root = Path.Combine(workspace, "install")
            Dim architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            Dim executableHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Environment.ProcessPath)))
            Dim original = Path.Combine(root, "versions", architecture, "1.0.0")
            Dim oldExe = Path.Combine(original, IndependentUpdateArchive.ExecutableName)
            Dim current As New Version(1, 0, 0)
            Try
                Using publisher = RSA.Create(3072)
                    RetentionRegression(workspace, architecture, publisher)
                    Dim pinnedKey = publisher.ExportSubjectPublicKeyInfo()
                    Dim baseline = MakeRelease(workspace, publisher, "1.0.0", architecture)
                    IndependentUpdateBootstrap.ProvisionNew(root, baseline.Manifest, baseline.Archive, current, architecture, pinnedKey, CancellationToken.None, structuralFixtureOnly:=True)
                    Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe))) = executableHash, "initial release installed from authenticated archive")
                    Dim first = MakeRelease(workspace, publisher, "1.1.0", architecture)
                    Dim failedSlot As String
                    Using trial = IndependentUpdateTrial.Prepare(root, first.Manifest, first.Archive, current, pinnedKey, CancellationToken.None)
                        failedSlot = trial.CandidateDirectory
                        Require(trial.PreviousDirectory = original AndAlso Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe))) = executableHash, "side-by-side trial preserves original executable")
                        Dim candidateExe = Path.Combine(failedSlot, IndependentUpdateArchive.ExecutableName)
                        Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(candidateExe))) = executableHash, "trial contains exact signed native executable bytes")
                        Dim blocked As Boolean = False
                        Try
                            Using writer As New FileStream(candidateExe, FileMode.Open, FileAccess.Write, FileShare.Read)
                            End Using
                        Catch ex As IOException
                            blocked = True
                        End Try
                        Require(blocked, "trial payload is locked against writes")
                        Dim extra = Path.Combine(failedSlot, "unexpected.dll")
                        File.WriteAllBytes(extra, New Byte() {1})
                        blocked = False
                        Try
                            trial.VerifyPendingPayload(CancellationToken.None)
                        Catch ex As SecurityException
                            blocked = True
                        End Try
                        Require(blocked, "unexpected payload file prevents confirmation")
                        File.Delete(extra)
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Pending Is Nothing AndAlso journal.State.Confirmed.Equals(current) AndAlso journal.State.HighWater.Equals(first.Manifest.ReleaseVersion), "unconfirmed trial rolls back and retains replay floor")
                    End Using
                    Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe))) = executableHash AndAlso Directory.Exists(failedSlot), "rollback preserves original and failed slot for diagnosis")
                    Dim altered = Path.Combine(failedSlot, IndependentUpdateArchive.ExecutableName)
                    Dim alteredInfo As New FileInfo(altered)
                    Dim weakAcl = FileSystemAclExtensions.GetAccessControl(alteredInfo)
                    Dim outsiderRule As New FileSystemAccessRule(New SecurityIdentifier(WellKnownSidType.WorldSid, Nothing), FileSystemRights.WriteData, AccessControlType.Allow)
                    weakAcl.AddAccessRule(outsiderRule)
                    FileSystemAclExtensions.SetAccessControl(alteredInfo, weakAcl)
                    Try
                        Dim rejectedAcl As Boolean = False
                        Try
                            Using lease = IndependentUpdatePayloadLease.Open(first.Manifest, first.Archive, failedSlot, CancellationToken.None)
                            End Using
                        Catch ex As SecurityException
                            rejectedAcl = True
                        End Try
                        Require(rejectedAcl, "signed bytes in outsider-writable release file rejected")
                    Finally
                        Dim restored = FileSystemAclExtensions.GetAccessControl(alteredInfo)
                        restored.RemoveAccessRuleSpecific(outsiderRule)
                        FileSystemAclExtensions.SetAccessControl(alteredInfo, restored)
                    End Try
                    IndependentUpdateAccess.RequireFile(altered)
                    Using clean = IndependentUpdatePayloadLease.Open(first.Manifest, first.Archive, failedSlot, CancellationToken.None)
                        clean.CheckFileSet(CancellationToken.None)
                    End Using
                    Require(True, "restored signed payload accepted before tamper test")
                    Using writer As New FileStream(altered, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                        Dim old = writer.ReadByte()
                        writer.Position = 0
                        writer.WriteByte(CByte(old Xor 1))
                    End Using
                    Dim rejected As Boolean = False
                    Try
                        Using lease = IndependentUpdatePayloadLease.Open(first.Manifest, first.Archive, failedSlot, CancellationToken.None)
                        End Using
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected, "same-length modified release file rejected")
                    Dim second = MakeRelease(workspace, publisher, "1.2.0", architecture)
                    Using trial = IndependentUpdateTrial.Prepare(root, second.Manifest, second.Archive, current, pinnedKey, CancellationToken.None)
                        trial.VerifyPendingPayload(CancellationToken.None)
                        ' Verification alone must not activate the candidate.
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(current) AndAlso journal.State.Pending Is Nothing AndAlso journal.State.HighWater.Equals(second.Manifest.ReleaseVersion), "payload verification alone cannot confirm a trial")
                        Dim third = MakeRelease(workspace, publisher, "1.3.0", architecture)
                        journal.BeginTrial(third.Manifest, current)
                    End Using
                    Dim recovered = IndependentUpdateTrial.RecoverInterrupted(root)
                    Require(recovered.Confirmed.Equals(current) AndAlso recovered.Pending Is Nothing AndAlso recovered.HighWater.Equals(New Version(1, 3, 0)), "interrupted trial recovers last confirmed version")
                    Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe))) = executableHash, "all trial transitions preserve earlier release bytes")
                    Dim wrongRole = MakeRelease(workspace, publisher, "1.4.0", architecture, True)
                    rejected = False
                    Try
                        Using trial = IndependentUpdateTrial.Prepare(root, wrongRole.Manifest, wrongRole.Archive, current, pinnedKey, CancellationToken.None)
                        End Using
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected, "signed DLL substituted for main executable is rejected")
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(current) AndAlso journal.State.Pending Is Nothing AndAlso journal.State.HighWater.Equals(New Version(1, 3, 0)), "invalid PE rejected before pending activation")
                    End Using
                    ' Simulate retained/orphan version directories without
                    ' deleting a failed or currently working signed release.
                    Dim versionTree = Path.GetDirectoryName(original)
                    Dim existing = Directory.GetDirectories(versionTree).Length
                    For i As Integer = existing To IndependentReleaseStorage.MaximumSlotsPerTree - 1
                        IndependentUpdateAccess.CreatePrivateRoot(Path.Combine(versionTree, "retained-" & i.ToString(Globalization.CultureInfo.InvariantCulture)))
                    Next
                    Dim overCapacity = MakeRelease(workspace, publisher, "1.5.0", architecture)
                    Dim capacityRejected As Boolean = False
                    Try
                        Using trial = IndependentUpdateTrial.Prepare(root, overCapacity.Manifest, overCapacity.Archive, current, pinnedKey, CancellationToken.None)
                        End Using
                    Catch ex As IOException When ex.Message.Contains("Release storage limit reached", StringComparison.Ordinal)
                        capacityRejected = True
                    End Try
                    Require(capacityRejected AndAlso Directory.GetDirectories(versionTree).Length = IndependentReleaseStorage.MaximumSlotsPerTree AndAlso Not Directory.Exists(Path.Combine(versionTree, "1.5.0")), "release capacity rejects update before staging and preserves every retained slot")
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(current) AndAlso journal.State.HighWater.Equals(New Version(1, 3, 0)) AndAlso journal.State.Pending Is Nothing, "capacity refusal does not change activation history")
                    End Using
                    Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe))) = executableHash, "capacity refusal preserves working release bytes")
                    Using executable = File.OpenRead(Environment.ProcessPath)
                        IndependentUpdatePe.RequireNative(executable, architecture, False, "real smoke apphost")
                        rejected = False
                        Try
                            IndependentUpdatePe.RequireNative(executable, If(architecture = "arm64", "x64", "arm64"), False, "wrong architecture")
                        Catch ex As SecurityException
                            rejected = True
                        End Try
                        Require(rejected, "wrong PE machine rejected")
                    End Using
                    Using malformed As New MemoryStream(New Byte(127) {}, False)
                        rejected = False
                        Try
                            IndependentUpdatePe.RequireNative(malformed, architecture, False, "invalid PE")
                        Catch ex As SecurityException
                            rejected = True
                        End Try
                        Require(rejected, "malformed PE rejected")
                    End Using
                End Using
            Finally
                Directory.Delete(workspace, True)
            End Try
        End Sub
    End Module
End Namespace
