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

        ' Windows may retain an image mapping or a scanner may briefly open
        ' the just-exited test EXE. Only this destructive fixture operation
        ' retries sharing/lock violations; production verification never does.
        Private Function OpenFixtureForTamper(path As String, timeout As TimeSpan) As FileStream
            Dim clock = System.Diagnostics.Stopwatch.StartNew()
            Do
                Try
                    Return New FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                Catch ex As IOException When ex.HResult = -2147024864 OrElse ex.HResult = -2147024863
                    If clock.Elapsed >= timeout Then Throw
                    Thread.Sleep(50)
                End Try
            Loop
        End Function

        Private Sub VerifyTamperRetry(workspace As String)
            Dim path = IO.Path.Combine(workspace, "sharing-regression.bin")
            File.WriteAllBytes(path, New Byte() {65})
            Using blocker As New FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                Dim timedOut = False
                Try
                    Using unexpected = OpenFixtureForTamper(path, TimeSpan.FromMilliseconds(250))
                    End Using
                Catch ex As IOException When ex.HResult = -2147024864 OrElse ex.HResult = -2147024863
                    timedOut = True
                End Try
                Require(timedOut, "tamper fixture refuses a persistently locked file")
                Dim releaseTask = System.Threading.Tasks.Task.Run(
                    Sub()
                        Thread.Sleep(300)
                        blocker.Dispose()
                    End Sub)
                Try
                    Using writer = OpenFixtureForTamper(path, TimeSpan.FromSeconds(5))
                        Require(writer.ReadByte() = 65, "tamper fixture retries only until exclusive file access becomes available")
                    End Using
                Finally
                    releaseTask.GetAwaiter().GetResult()
                End Try
            End Using
            File.Delete(path)
        End Sub

        Public Sub Run(args As String())
            If args.Length <> 3 Then Throw New ArgumentException("Expected new and previous published GUI fixture directories.")
            Dim gui = Path.GetFullPath(args(1))
            Dim previousGui = Path.GetFullPath(args(2))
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
            Dim workspace = Path.Combine(Path.GetTempPath(), "update-launch-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(workspace)
            Dim root = Path.Combine(workspace, "install")
            Try
                VerifyTamperRetry(workspace)
                Using publisher = RSA.Create(3072), outsider = RSA.Create(3072)
                    Dim pinnedKey = publisher.ExportSubjectPublicKeyInfo()
                    Dim baseline = MakeRelease(workspace, previousGui, architecture, current, New Version(1, 2, 1), publisher)
                    Dim rejected As Boolean = False
                    Try
                        IndependentUpdateBootstrap.ProvisionNew(root, baseline.Manifest, baseline.Archive, current, architecture, outsider.ExportSubjectPublicKeyInfo(), CancellationToken.None)
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected AndAlso Not Directory.Exists(root), "initial installation rejects untrusted signing key before creating state")
                    ' A valid signature is insufficient when initial GUI
                    ' bytes report a different assembly version.
                    Dim invalidInitialFolder = Path.Combine(workspace, "invalid-initial")
                    Directory.CreateDirectory(invalidInitialFolder)
                    Dim invalidInitial = MakeRelease(invalidInitialFolder, gui, architecture, current, New Version(1, 2, 1), publisher)
                    Dim failedInitialRoot = Path.Combine(workspace, "failed-initial")
                    rejected = False
                    Try
                        IndependentUpdateBootstrap.ProvisionNew(failedInitialRoot, invalidInitial.Manifest, invalidInitial.Archive, current, architecture, pinnedKey, CancellationToken.None)
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected AndAlso Not File.Exists(Path.Combine(failedInitialRoot, "activation.state")), "initial GUI startup identity failure never publishes confirmed journal")
                    IndependentUpdateBootstrap.ProvisionNew(root, baseline.Manifest, baseline.Archive, current, architecture, pinnedKey, CancellationToken.None)
                    Dim oldExe As String
                    Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        Require(confirmed.RunStartupHealth(CancellationToken.None) >= 48, "actual initial signed GUI passes startup health")
                        oldExe = Path.Combine(confirmed.ReleaseDirectory, IndependentUpdateArchive.ExecutableName)
                    End Using
                    Dim oldHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe)))
                    rejected = False
                    Try
                        IndependentUpdateBootstrap.ProvisionNew(root, baseline.Manifest, baseline.Archive, current, architecture, pinnedKey, CancellationToken.None)
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected, "initial provisioning refuses to reset an existing installation")
                    Dim first = MakeRelease(workspace, gui, architecture, nextVersion, current, publisher)
                    Dim forgedDir = Path.Combine(workspace, "other-publisher")
                    Directory.CreateDirectory(forgedDir)
                    Dim forged = MakeRelease(forgedDir, gui, architecture, nextVersion, current, outsider)
                    rejected = False
                    Try
                        Using invalidTrial = IndependentUpdateTrial.Prepare(root, forged.Manifest, forged.Archive, current, pinnedKey, CancellationToken.None)
                        End Using
                    Catch ex As SecurityException
                        rejected = True
                    End Try
                    Require(rejected, "manifest authenticated under another publisher cannot enter trial")
                    ' A corrupted previous release must block a new trial,
                    ' before creating the candidate or publishing pending.
                    Dim oldProof = IndependentUpdateProof.ProofDirectory(root, architecture, current)
                    Dim oldSignature = Path.Combine(oldProof, "release.sig")
                    Dim oldSignatureBytes = File.ReadAllBytes(oldSignature)
                    File.Delete(oldSignature)
                    rejected = False
                    Try
                        Using invalidTrial = IndependentUpdateTrial.Prepare(root, first.Manifest, first.Archive, current, pinnedKey, CancellationToken.None)
                        End Using
                    Catch ex As FileNotFoundException
                        rejected = True
                    Finally
                        File.WriteAllBytes(oldSignature, oldSignatureBytes)
                    End Try
                    Require(rejected AndAlso Not Directory.Exists(Path.Combine(root, "versions", architecture, nextVersion.ToString(3))), "missing previous proof blocks trial before staging")
                    Using trial = IndependentUpdateTrial.Prepare(root, first.Manifest, first.Archive, current, pinnedKey, CancellationToken.None)
                        Dim oldLocked As Boolean = False
                        Try
                            Using writer As New FileStream(oldExe, FileMode.Open, FileAccess.Write, FileShare.Read)
                            End Using
                        Catch ex As IOException
                            oldLocked = True
                        End Try
                        Require(oldLocked, "previous release bytes locked throughout trial")
                        Dim dpi = trial.RunStartupHealthAndConfirm(CancellationToken.None)
                        Require(dpi >= 48, "actual signed GUI fixture started from locked trial slot; DPI=" & dpi)
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(nextVersion) AndAlso journal.State.Pending Is Nothing, "real candidate health confirms activation journal")
                    End Using
                    Dim confirmedDirectory As String
                    Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        confirmed.CheckPayload(CancellationToken.None)
                        confirmedDirectory = confirmed.ReleaseDirectory
                        Require(confirmed.ReleaseVersion.Equals(nextVersion) AndAlso confirmed.Architecture = architecture, "confirmed slot reauthenticated from persisted signed proof")
                        Require(confirmed.PreviousConfirmed.Equals(current), "real startup activation records previous confirmed release")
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
                    Dim second = MakeRelease(workspace, gui, architecture, wrongVersion, nextVersion, publisher)
                    rejected = False
                    Using trial = IndependentUpdateTrial.Prepare(root, second.Manifest, second.Archive, nextVersion, pinnedKey, CancellationToken.None)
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
                    Dim third = MakeRelease(workspace, gui, architecture, cancelledVersion, nextVersion, publisher)
                    Using trial = IndependentUpdateTrial.Prepare(root, third.Manifest, third.Archive, nextVersion, pinnedKey, CancellationToken.None)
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
                    ' Exercise a live normal GUI, not the auto-closing
                    ' startup diagnostic. Only the disposable CI-owned
                    ' child may be terminated on an assertion failure.
                    Using confirmed = IndependentConfirmedRelease.Open(root, pinnedKey, CancellationToken.None)
                        Using stopSource As New CancellationTokenSource()
                            Dim observed As Boolean = False
                            Dim exitCode = confirmed.RunGuiSession(stopSource.Token,
                                Sub(child, dpi)
                                    Try
                                        Require(dpi >= 48 AndAlso Not child.HasExited, "confirmed normal GUI is alive after readiness")
                                        Dim blocked As Boolean = False
                                        Try
                                            Using concurrent = IndependentUpdateJournal.Open(root)
                                            End Using
                                        Catch ex As IOException
                                            blocked = True
                                        End Try
                                        Require(blocked, "live GUI retains exclusive activation journal")
                                        blocked = False
                                        Try
                                            Using writer As New FileStream(Path.Combine(confirmedDirectory, IndependentUpdateArchive.ExecutableName), FileMode.Open, FileAccess.Write, FileShare.Read)
                                            End Using
                                        Catch ex As IOException
                                            blocked = True
                                        End Try
                                        Require(blocked, "live GUI retains verified payload locks")
                                        stopSource.Cancel()
                                        Thread.Sleep(250)
                                        Require(Not child.HasExited, "cancelling startup after readiness does not kill normal GUI")
                                        child.Refresh()
                                        Require(child.CloseMainWindow(), "normal GUI receives graceful close request")
                                        Require(child.WaitForExit(15000), "normal GUI exits cleanly after window close")
                                        observed = True
                                    Finally
                                        If Not child.HasExited Then
                                            child.Kill(True)
                                            child.WaitForExit(10000)
                                        End If
                                    End Try
                                End Sub)
                            Require(observed AndAlso exitCode = 0, "confirmed normal GUI completed its full locked session")
                        End Using
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(nextVersion) AndAlso journal.State.Pending Is Nothing AndAlso journal.State.HighWater.Equals(cancelledVersion), "normal GUI exit preserves confirmed version and replay floor")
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
                    Using writer = OpenFixtureForTamper(confirmedExe, TimeSpan.FromSeconds(10))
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
                    Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldExe))) = oldHash, "real trial never overwrites previous executable")
                End Using
            Finally
                Directory.Delete(workspace, True)
            End Try
        End Sub
    End Module
End Namespace
