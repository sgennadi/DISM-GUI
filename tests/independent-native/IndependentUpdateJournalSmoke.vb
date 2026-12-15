Option Strict On
Imports System
Imports System.IO
Imports System.Security
Imports System.Security.AccessControl
Imports System.Security.Principal
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.Json
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentUpdateJournalSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Sub Reject(action As Action, caption As String)
            Dim blocked As Boolean = False
            Try
                action()
            Catch ex As SecurityException
                blocked = True
            End Try
            Require(blocked, caption)
        End Sub

        Private Function SignedVersion(publisher As RSA, version As String) As IndependentUpdateManifest
            Dim bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(New With {.schema = 1, .product = IndependentUpdateManifest.ProductId, .channel = "stable", .architecture = "x64", .version = version, .asset = "DISM-GUI-Independent-" & version & "-win-x64.zip", .bytes = 1, .sha256 = New String("A"c, 64)}))
            Return IndependentUpdateManifest.Verify(bytes, publisher.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), publisher.ExportSubjectPublicKeyInfo(), New Version(1, 0, 0), "x64")
        End Function

        Public Sub Run()
            Dim root = Path.Combine(Path.GetTempPath(), "update-journal-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(root)
            Try
                Dim contested = Path.Combine(root, "contested")
                Dim wins As Integer = 0
                Dim losses As Integer = 0
                Using gate As New System.Threading.ManualResetEventSlim(False)
                    Dim create As Action = Sub()
                                               gate.Wait()
                                               Try
                                                   IndependentUpdateAccess.CreatePrivateRoot(contested)
                                                   System.Threading.Interlocked.Increment(wins)
                                               Catch ex As SecurityException
                                                   System.Threading.Interlocked.Increment(losses)
                                               End Try
                                           End Sub
                    Dim one = System.Threading.Tasks.Task.Run(create)
                    Dim two = System.Threading.Tasks.Task.Run(create)
                    gate.Set()
                    System.Threading.Tasks.Task.WaitAll(one, two)
                End Using
                Require(wins = 1 AndAlso losses = 1, "atomic protected directory creation has exactly one winner")
                IndependentUpdateAccess.RequireDirectory(contested, True)
                Dim outsider As New SecurityIdentifier(WellKnownSidType.WorldSid, Nothing)
                Dim child = Path.Combine(root, "parent-guard")
                IndependentUpdateAccess.CreatePrivateRoot(child)
                Dim childInfo As New DirectoryInfo(child)
                Dim childAcl = FileSystemAclExtensions.GetAccessControl(childInfo)
                Dim unsafeRule As New FileSystemAccessRule(outsider, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow)
                childAcl.AddAccessRule(unsafeRule)
                FileSystemAclExtensions.SetAccessControl(childInfo, childAcl)
                Try
                    Reject(Sub() IndependentUpdateAccess.RequireTrustedAncestors(child), "ancestor replacement grant rejected")
                Finally
                    Dim restored = FileSystemAclExtensions.GetAccessControl(childInfo)
                    restored.RemoveAccessRuleSpecific(unsafeRule)
                    FileSystemAclExtensions.SetAccessControl(childInfo, restored)
                End Try
                IndependentUpdateAccess.RequireDirectory(child, True)
                Dim relaxed = FileSystemAclExtensions.GetAccessControl(New DirectoryInfo(root))
                Dim outsiderRule As New FileSystemAccessRule(outsider, FileSystemRights.ReadAndExecute, AccessControlType.Allow)
                relaxed.AddAccessRule(outsiderRule)
                FileSystemAclExtensions.SetAccessControl(New DirectoryInfo(root), relaxed)
                Try
                    Reject(Sub()
                               Using unsafeJournal = IndependentUpdateJournal.Provision(root, "x64", New Version(1, 0, 0))
                               End Using
                           End Sub, "journal rejects root with outsider access")
                Finally
                    ' SetAccessControl on an unchanged security snapshot is
                    ' a no-op; explicitly remove the injected ACE instead.
                    Dim restored = FileSystemAclExtensions.GetAccessControl(New DirectoryInfo(root))
                    restored.RemoveAccessRuleSpecific(outsiderRule)
                    FileSystemAclExtensions.SetAccessControl(New DirectoryInfo(root), restored)
                End Try
                IndependentUpdateAccess.RequireDirectory(root, True)
                Require(True, "original protected root ACL restored")
                Using publisher = RSA.Create(3072)
                    Dim oldVersion As New Version(1, 0, 0)
                    Dim trial = SignedVersion(publisher, "1.1.0")
                    Dim following = SignedVersion(publisher, "1.2.0")
                    Dim legacyText = String.Join(vbLf, New String() {"DISM-GUI-Independent:1", "x64", "1.0.0", "-", "1.0.0", ""})
                    Dim legacy = IndependentUpdateState.Parse(Encoding.ASCII.GetBytes(legacyText))
                    Require(legacy.Confirmed.Equals(oldVersion) AndAlso legacy.PreviousConfirmed Is Nothing, "legacy activation journal is read without guessing previous version")
                    Dim migrated = legacy.BeginTrial(trial, oldVersion).ConfirmTrial(trial.ReleaseVersion)
                    Dim reread = IndependentUpdateState.Parse(migrated.Serialize())
                    Require(reread.Confirmed.Equals(trial.ReleaseVersion) AndAlso reread.PreviousConfirmed.Equals(oldVersion), "successful legacy migration persists actual previous confirmed version")
                    Dim invalid = String.Join(vbLf, New String() {"DISM-GUI-Independent:2", "x64", "1.0.0", "-", "1.0.0", "1.1.0", ""})
                    Reject(Sub() IndependentUpdateState.Parse(Encoding.ASCII.GetBytes(invalid)), "journal rejects invalid future previous-confirmed identity")
                    Dim failedAfter = reread.BeginTrial(following, trial.ReleaseVersion).RollbackTrial(following.ReleaseVersion)
                    Require(failedAfter.PreviousConfirmed.Equals(oldVersion) AndAlso failedAfter.Confirmed.Equals(trial.ReleaseVersion) AndAlso failedAfter.HighWater.Equals(following.ReleaseVersion), "failed trial preserves previous confirmed version and replay floor")
                    Using journal = IndependentUpdateJournal.Provision(root, "x64", oldVersion)
                        journal.BeginTrial(trial, oldVersion)
                        Require(journal.State.Confirmed.Equals(oldVersion) AndAlso journal.State.Pending.Equals(trial.ReleaseVersion), "trial preserves last known good version")
                        Dim blocked As Boolean = False
                        Try
                            Using second = IndependentUpdateJournal.Open(root)
                            End Using
                        Catch ex As IOException
                            blocked = True
                        End Try
                        Require(blocked, "concurrent journal writer rejected")
                        Reject(Sub() journal.BeginTrial(following, oldVersion), "pending transaction cannot be replaced")
                        Reject(Sub() journal.ConfirmTrial(following.ReleaseVersion), "wrong trial confirmation rejected")
                    End Using
                    ' Simulate a restart with an unfinished activation.
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Pending.Equals(trial.ReleaseVersion), "pending transaction survives reopening")
                        journal.RollbackTrial(trial.ReleaseVersion)
                        Require(journal.State.Pending Is Nothing AndAlso journal.State.Confirmed.Equals(oldVersion) AndAlso journal.State.HighWater.Equals(trial.ReleaseVersion), "rollback preserves last confirmed version and replay floor")
                        Reject(Sub() journal.BeginTrial(trial, oldVersion), "failed release replay rejected after rollback")
                        journal.BeginTrial(following, oldVersion)
                    End Using
                    Using journal = IndependentUpdateJournal.Open(root)
                        journal.ConfirmTrial(following.ReleaseVersion)
                        Require(journal.State.Pending Is Nothing AndAlso journal.State.Confirmed.Equals(following.ReleaseVersion), "successful trial becomes confirmed")
                    End Using
                    Reject(Sub()
                               Using reset = IndependentUpdateJournal.Provision(root, "x64", oldVersion)
                               End Using
                           End Sub, "existing history cannot be reset by provisioning")
                    Using journal = IndependentUpdateJournal.Open(root)
                        Require(journal.State.Confirmed.Equals(following.ReleaseVersion) AndAlso journal.State.PreviousConfirmed.Equals(oldVersion), "confirmed and previous confirmed versions persist after restart")
                    End Using
                    Dim stateFile As New FileInfo(Path.Combine(root, "activation.state"))
                    Dim relaxedFileAcl = FileSystemAclExtensions.GetAccessControl(stateFile)
                    Dim fileRule As New FileSystemAccessRule(outsider, FileSystemRights.WriteData, AccessControlType.Allow)
                    relaxedFileAcl.AddAccessRule(fileRule)
                    FileSystemAclExtensions.SetAccessControl(stateFile, relaxedFileAcl)
                    Try
                        Reject(Sub()
                                   Using unsafeJournal = IndependentUpdateJournal.Open(root)
                                   End Using
                               End Sub, "journal rejects outsider-writable state file")
                    Finally
                        Dim restored = FileSystemAclExtensions.GetAccessControl(stateFile)
                        restored.RemoveAccessRuleSpecific(fileRule)
                        FileSystemAclExtensions.SetAccessControl(stateFile, restored)
                    End Try
                    IndependentUpdateAccess.RequireFile(stateFile.FullName)
                    Require(True, "original journal ACL restored")
                    File.WriteAllText(Path.Combine(root, "activation.state"), "corrupt")
                    Reject(Sub()
                               Using broken = IndependentUpdateJournal.Open(root)
                               End Using
                           End Sub, "corrupt journal fails closed")
                    File.Delete(Path.Combine(root, "activation.state"))
                    Dim missing As Boolean = False
                    Try
                        Using absent = IndependentUpdateJournal.Open(root)
                        End Using
                    Catch ex As FileNotFoundException
                        missing = True
                    End Try
                    Require(missing, "missing journal is not silently reinitialized")
                End Using
            Finally
                Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
