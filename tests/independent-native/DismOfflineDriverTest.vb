Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Security.AccessControl
Imports System.Security.Cryptography
Imports System.Security.Principal
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    ' Explicitly opt-in destructive servicing test, against a NEW PRIVATE COPY.
    ' No servicing operation is performed on the original WIM or online OS.
    Friend Module DismOfflineDriverTest
        Private Sub Require(ok As Boolean, message As String)
            If Not ok Then Throw New IOException(message)
        End Sub

        Private Sub Log(report As String, message As String)
            Console.WriteLine(message)
            File.AppendAllText(report, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) & " " & message & Environment.NewLine)
        End Sub

        Private Function OwnedMount(image As String, mount As String, index As UInteger) As DismMountRecord
            Dim record = DismNativeInventory.GetMountRecords().SingleOrDefault(Function(item) String.Equals(Path.TrimEndingDirectorySeparator(item.MountPath), mount, StringComparison.OrdinalIgnoreCase))
            If record IsNot Nothing AndAlso (Not String.Equals(record.ImagePath, image, StringComparison.OrdinalIgnoreCase) OrElse record.ImageIndex <> index) Then Throw New IOException("Mount ownership changed; no automatic cleanup.")
            Return record
        End Function

        Private Sub EnsureLocal(pathValue As String)
            Dim drive As New DriveInfo(Path.GetPathRoot(pathValue))
            Require(Not pathValue.StartsWith("\\", StringComparison.Ordinal) AndAlso drive.DriveType = DriveType.Fixed AndAlso String.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase), "Use local NTFS storage for the WIM and test workspace.")
        End Sub

        Private Sub CheckDirectory(folder As String)
            Dim ancestor As New DirectoryInfo(folder)
            While ancestor IsNot Nothing
                Require((ancestor.Attributes And FileAttributes.ReparsePoint) = 0, "Reparse point in test workspace: " & ancestor.FullName)
                ancestor = ancestor.Parent
            End While
        End Sub

        Private Sub CreatePrivateDirectory(folder As String)
            Require(Not Directory.Exists(folder) AndAlso Not File.Exists(folder), "Test directory already exists.")
            Dim security As New DirectorySecurity()
            security.SetAccessRuleProtection(True, False)
            Using identity = WindowsIdentity.GetCurrent()
                For Each sid In New SecurityIdentifier() {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
                    security.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
                Next
            End Using
            FileSystemAclExtensions.CreateDirectory(security, folder)
        End Sub

        Private Function Digest(stream As FileStream) As String
            stream.Position = 0
            Return Convert.ToHexString(SHA256.HashData(stream))
        End Function

        Private Sub ConfirmInstalled(records As IReadOnlyList(Of DismDriverRecord), mounted As DismMountRecord, details As DismInfDetails, expectedHash As String, audit As DismPackageAuditResult, dependencies As DismInfDependencyResult, report As String)
            Dim matches As New List(Of DismDriverRecord)()
            For Each record In records
                If record.InBox OrElse Not DismDriverComparison.SameOriginal(details.Package, record) OrElse Not DismDriverComparison.SameText(details.Package.Version, record.Version) OrElse Not DismDriverComparison.SameText(details.Package.DriverDate, record.DriverDate) OrElse Not DismDriverComparison.SameText(details.Package.Provider, record.Provider) OrElse Not DismDriverComparison.SameText(details.Package.ClassName, record.ClassName) Then Continue For
                Dim fingerprint = DismNativeInventory.FingerprintMountedPublishedInf(mounted, record.PublishedName)
                Log(report, "Persisted INF: " & record.PublishedName & " | tag=0x" & fingerprint.ReparseTag.ToString("X8", CultureInfo.InvariantCulture) & " | SHA256=" & fingerprint.Sha256)
                If String.Equals(fingerprint.Sha256, expectedHash, StringComparison.OrdinalIgnoreCase) Then matches.Add(record)
            Next
            Require(matches.Count = 1, "Committed WIM did not contain one matching INF: " & details.Package.OriginalFile)
            Dim members = DismNativeInventory.FingerprintMountedStorePackage(mounted, details, audit, dependencies, expectedHash, CancellationToken.None)
            For Each pair In members.OrderBy(Function(item) item.Key, StringComparer.OrdinalIgnoreCase)
                Log(report, "Persisted DriverStore: " & matches(0).PublishedName & " | " & pair.Key & " | SHA256=" & pair.Value)
            Next
            Log(report, "PASS: DriverStore INF, CAT and declared payload bytes verified | " & matches(0).PublishedName & " | files=" & members.Count)
        End Sub

        Private Function Scenario(item As DismInfCandidate) As String
            If item.CopyInfGraph IsNot Nothing AndAlso item.CopyInfGraph.Nodes.Count > 1 Then Return "CopyINF"
            If item.DependencyAudit IsNot Nothing AndAlso item.DependencyAudit.TargetFiles.Count > 0 Then Return "IncludeNeeds"
            Return "SinglePackage"
        End Function

        Private Function ChooseCandidates(scan As DismInfScanResult, explicitInf As String, report As String) As IReadOnlyList(Of DismInfCandidate)
            If explicitInf IsNot Nothing Then
                Dim selected = scan.Candidates.SingleOrDefault(Function(item) String.Equals(item.InfPath, explicitInf, StringComparison.OrdinalIgnoreCase))
                Require(selected IsNot Nothing, "Selected INF was not included in driver scan.")
                Log(report, "Scan: " & selected.Decision.Status & " | " & selected.Decision.Reason)
                Return New DismInfCandidate() {selected}
            End If
            Dim chosen As New List(Of DismInfCandidate)()
            Log(report, "Auto scan candidates: " & scan.Candidates.Count)
            For Each item In scan.Candidates
                Log(report, "Candidate: " & Path.GetFileName(item.InfPath) & " | " & item.Decision.Status & " | " & item.Decision.Reason)
            Next
            ' Exercise the same filtered Select new policy as Driver Studio.
            ' The ARM64 deployment pack includes overlapping parent/child
            ' roots. Prefer two independent graphs with the most companions.
            If scan.Architecture = 12UI Then
                Dim visible = New HashSet(Of DismInfCandidate)(scan.Candidates.Where(Function(item) item.Decision.Eligible AndAlso Scenario(item) = "CopyINF"))
                Dim proposedGraphs = DismDriverStagePolicy.NewInView(scan, visible)
                For Each item In proposedGraphs.OrderByDescending(Function(candidate) candidate.CopyInfGraph.Nodes.Count).ThenBy(Function(candidate) candidate.InfPath, StringComparer.OrdinalIgnoreCase).Take(2)
                    Log(report, "Select new: " & Path.GetFileName(item.InfPath) & " | reviewed graph packages=" & item.CopyInfGraph.Nodes.Count)
                    chosen.Add(item)
                Next
            End If
            ' Each real scenario is counted only if a signed, eligible package
            ' actually passes the production staging policy and post-commit checks.
            For Each kind In New String() {"CopyINF", "IncludeNeeds", "SinglePackage"}
                If kind = "CopyINF" AndAlso chosen.Count > 0 Then Continue For
                For Each item In scan.Candidates.Where(Function(candidate) candidate.Decision.Eligible AndAlso Scenario(candidate) = kind).OrderBy(Function(candidate) candidate.Details.Package.BootCritical).ThenBy(Function(candidate) candidate.InfPath, StringComparer.OrdinalIgnoreCase)
                    Dim proposed As New List(Of DismInfCandidate)(chosen) From {item}
                    Try
                        DismDriverStagePolicy.ValidateSelection(scan, proposed)
                    Catch ex As InvalidOperationException
                        Continue For
                    End Try
                    chosen.Add(item)
                    Exit For
                Next
            Next
            Require(chosen.Count > 0, "No real signed OEM package passed the production scan and selection policy.")
            Return chosen.AsReadOnly()
        End Function

        Private Sub ProbeInventory(mount As DismMountRecord, runRoot As String, report As String)
            Dim scratch = Path.Combine(runRoot, "s")
            Directory.CreateDirectory(scratch)
            Log(report, "Mount path length: " & mount.MountPath.Length & " | Windows INF directory: " & Directory.Exists(Path.Combine(mount.MountPath, "Windows", "INF")))
            Dim allOk As Boolean = False
            For Each all In New Boolean() {True, False}
                Dim mode = If(all, "all", "oem")
                Try
                    Dim records = DismNativeInventory.ProbeMountedDriverInventory(mount, all, Path.Combine(runRoot, "api-" & mode & ".log"), scratch)
                    Log(report, "Native inventory " & mode & ": PASS, count=" & records.Count)
                    If all Then allOk = True
                Catch ex As Exception
                    Log(report, "Native inventory " & mode & ": FAIL: " & ex.ToString())
                End Try
            Next
            If allOk Then Return
            ' Independent, VM-only read-only comparison with Microsoft's CLI.
            ' Never use the output to authorize writes or substitute inventory.
            For Each all In New Boolean() {True, False}
                Dim mode = If(all, "all", "oem")
                Try
                    Dim cli = Path.Combine(Environment.SystemDirectory, "dism.exe")
                    Dim info As New ProcessStartInfo(cli) With {.UseShellExecute = False, .CreateNoWindow = True, .RedirectStandardOutput = True, .RedirectStandardError = True, .WorkingDirectory = runRoot}
                    For Each arg In New String() {"/English", "/Image:" & mount.MountPath, "/Get-Drivers", "/Format:Table", "/ScratchDir:" & scratch, "/LogPath:" & Path.Combine(runRoot, "cli-" & mode & ".log"), "/LogLevel:4"}
                        info.ArgumentList.Add(arg)
                    Next
                    If all Then info.ArgumentList.Add("/All")
                    Using proc As New Process() With {.StartInfo = info}
                        If Not proc.Start() Then Throw New IOException("Cannot start system DISM diagnostic.")
                        Dim stdout = proc.StandardOutput.ReadToEndAsync()
                        Dim stderr = proc.StandardError.ReadToEndAsync()
                        If Not proc.WaitForExit(120000) Then
                            proc.Kill(True)
                            proc.WaitForExit()
                            Throw New TimeoutException("DISM inventory diagnostic timed out.")
                        End If
                        If Not Threading.Tasks.Task.WaitAll(New Threading.Tasks.Task() {stdout, stderr}, 10000) Then Throw New TimeoutException("DISM diagnostic stream timeout.")
                        File.WriteAllText(Path.Combine(runRoot, "cli-" & mode & ".txt"), stdout.Result & Environment.NewLine & stderr.Result)
                        Log(report, "System DISM inventory " & mode & ": exit=" & proc.ExitCode)
                    End Using
                Catch ex As Exception
                    Log(report, "System DISM diagnostic " & mode & ": " & ex.Message)
                End Try
            Next
            Throw New IOException("Complete native offline inventory failed. See separate API/CLI diagnostic logs; no staging was attempted.")
        End Sub

        Public Sub Run(args As String())
            If args.Length <> 5 Then Throw New ArgumentException("Usage: --offline-driver-test <source.wim> <index> <driver.inf> <existing-work-root> OR --offline-driver-auto-test <source.wim> <index> <driver-folder> <existing-work-root>")
            Dim automatic = String.Equals(args(0), "--offline-driver-auto-test", StringComparison.Ordinal)
            Require(DismNativeInventory.IsAdministrator(), "Run from an elevated administrator terminal.")
            Dim source = Path.GetFullPath(args(1))
            Dim index As Integer
            If Not Integer.TryParse(args(2), NumberStyles.None, CultureInfo.InvariantCulture, index) OrElse index < 1 Then Throw New ArgumentException("Invalid WIM index.")
            Dim driverInput = Path.GetFullPath(args(3))
            Dim inf As String = If(automatic, Nothing, driverInput)
            Dim workRoot = Path.GetFullPath(args(4))
            Require(File.Exists(source) AndAlso String.Equals(Path.GetExtension(source), ".wim", StringComparison.OrdinalIgnoreCase), "Select a standalone source WIM.")
            If automatic Then
                Require(Directory.Exists(driverInput), "Select a real signed driver folder.")
                CheckDirectory(driverInput)
            Else
                Require(File.Exists(inf) AndAlso String.Equals(Path.GetExtension(inf), ".inf", StringComparison.OrdinalIgnoreCase), "Select a real signed driver INF.")
                DismCatalogTrust.RejectLinks(inf)
            End If
            Require(Directory.Exists(workRoot), "The work root must already exist.")
            EnsureLocal(source)
            EnsureLocal(workRoot)
            DismCatalogTrust.RejectLinks(source)
            CheckDirectory(workRoot)
            Dim driverRoot = Path.TrimEndingDirectorySeparator(If(automatic, driverInput, Path.GetDirectoryName(inf)))
            Dim runRoot = Path.Combine(workRoot, "dg-" & Guid.NewGuid().ToString("N").Substring(0, 12))
            Require(Not runRoot.StartsWith(driverRoot & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Work directory must be outside the driver source tree.")
            Dim copy = Path.Combine(runRoot, "test-copy.wim")
            Dim mount = Path.Combine(runRoot, "m")
            Dim report = Path.Combine(runRoot, "report.txt")
            Using original As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                Dim required = original.Length * 2L + 5368709120L
                Require(New DriveInfo(Path.GetPathRoot(workRoot)).AvailableFreeSpace >= required, "Insufficient test workspace free space: need at least two WIM sizes plus 5 GiB.")
                Dim originalHash = Digest(original)
                CreatePrivateDirectory(runRoot)
                Directory.CreateDirectory(mount)
                Log(report, "Source: " & source & " | index " & index)
                Log(report, "Source SHA-256: " & originalHash)
                Log(report, If(automatic, "Driver folder: ", "Driver INF: ") & driverInput)
                Log(report, "Test copy: " & copy)
                Dim success As Boolean = False
                Try
                    original.Position = 0
                    Using output As New FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        original.CopyTo(output)
                    End Using
                    Using copied = File.OpenRead(copy)
                        Require(Digest(copied) = originalHash, "Initial copy SHA-256 mismatch.")
                    End Using
                    DismNativeInventory.MountWim(copy, index, mount, False, False, True)
                    Dim rw = OwnedMount(copy, mount, CUInt(index))
                    Require(rw IsNot Nothing AndAlso rw.Mode = 0 AndAlso rw.Status = 0, "Healthy test copy mount not verified.")
                    Log(report, "Read/write mount verified.")
                    If automatic Then ProbeInventory(rw, runRoot, report)
                    Dim scan = DismNativeInventory.ScanDriverFolder(rw, driverRoot, CancellationToken.None)
                    Dim selected = ChooseCandidates(scan, inf, report)
                    DismDriverStagePolicy.ValidateSelection(scan, selected)
                    For Each candidate In selected
                        Log(report, "Selected scenario: " & Scenario(candidate) & " | " & Path.GetFileName(candidate.InfPath))
                    Next
                    Dim result = DismNativeInventory.StageSelectedDrivers(rw, scan, selected, CancellationToken.None)
                    For Each row In result.Rows
                        Log(report, row.State & " | " & row.InfPath & " | " & row.PublishedName & " | " & row.Detail)
                    Next
                    Require(result.Rows.Count = selected.Count AndAlso result.Rows.All(Function(row) row.State = "Staged" AndAlso row.Detail.Contains("DriverStore verified:", StringComparison.Ordinal)) AndAlso String.IsNullOrEmpty(result.SessionWarning), "Driver integration and pre-commit payload verification not established. No commit.")
                    Log(report, "PASS: pre-commit DriverStore verification for every selected package and CopyINF graph.")
                    DismNativeInventory.ChangeMount(rw, DismMountAction.SaveAndUnmount)
                    Require(OwnedMount(copy, mount, CUInt(index)) Is Nothing, "Test commit did not unmount.")
                    Log(report, "Only the test copy was committed.")
                    DismNativeInventory.MountWim(copy, index, mount, True, False, True)
                    Dim ro = OwnedMount(copy, mount, CUInt(index))
                    Require(ro IsNot Nothing AndAlso ro.Mode = 1 AndAlso ro.Status = 0, "Read-only verification mount failed.")
                    Dim records = DismNativeInventory.ReadMountedDrivers(ro)
                    For Each candidate In selected
                        If candidate.CopyInfGraph Is Nothing Then
                            ConfirmInstalled(records, ro, candidate.Details, candidate.Fingerprint, candidate.PackageAudit, candidate.DependencyAudit, report)
                        Else
                            For Each node In candidate.CopyInfGraph.Nodes
                                ConfirmInstalled(records, ro, node.Details, node.InfSha256, node.PackageAudit, node.Dependencies, report)
                                Log(report, "Persisted CopyINF: " & node.RelativeInf)
                            Next
                        End If
                    Next
                    DismNativeInventory.ChangeMount(ro, DismMountAction.DiscardAndUnmount)
                    Require(OwnedMount(copy, mount, CUInt(index)) Is Nothing, "Verification mount remains registered.")
                    Require(Digest(original) = originalHash, "Original WIM fingerprint changed.")
                    For Each candidate In selected
                        Log(report, "PASS: real scenario " & Scenario(candidate) & " | " & Path.GetFileName(candidate.InfPath))
                    Next
                    Log(report, "PASS: committed driver verified after remount; original WIM unchanged.")
                    success = True
                Catch ex As Exception
                    Log(report, "FAILED: " & ex.ToString())
                    Throw
                Finally
                    Try
                        Dim remaining = OwnedMount(copy, mount, CUInt(index))
                        If remaining IsNot Nothing Then
                            Require(remaining.Status = 0, "Test mount requires manual recovery: " & mount)
                            DismNativeInventory.ChangeMount(remaining, DismMountAction.DiscardAndUnmount)
                            Require(OwnedMount(copy, mount, CUInt(index)) Is Nothing, "Test mount could not be safely discarded.")
                        End If
                        Require(Digest(original) = originalHash, "Original WIM hash mismatch.")
                        If success Then
                            File.Delete(copy)
                            If Directory.Exists(mount) Then Directory.Delete(mount, False)
                            Log(report, "Test copy removed; report retained.")
                        Else
                            Log(report, "Failed test copy retained for diagnostics: " & copy)
                        End If
                    Catch cleanupError As Exception
                        Log(report, "CLEANUP / RECOVERY REQUIRED: " & cleanupError.Message)
                        Throw
                    End Try
                End Try
            End Using
        End Sub
    End Module
End Namespace
