Option Strict On
Imports System
Imports System.Collections.Generic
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

        Private Sub ConfirmInstalled(records As IReadOnlyList(Of DismDriverRecord), targetInfFolder As String, details As DismInfDetails, expectedHash As String)
            Dim matches As New List(Of DismDriverRecord)()
            For Each record In records
                If record.InBox OrElse Not DismDriverComparison.SameOriginal(details.Package, record) OrElse Not DismDriverComparison.SameText(details.Package.Version, record.Version) OrElse Not DismDriverComparison.SameText(details.Package.DriverDate, record.DriverDate) OrElse Not DismDriverComparison.SameText(details.Package.Provider, record.Provider) OrElse Not DismDriverComparison.SameText(details.Package.ClassName, record.ClassName) Then Continue For
                Require(String.Equals(record.PublishedName, Path.GetFileName(record.PublishedName), StringComparison.OrdinalIgnoreCase), "Invalid published INF path.")
                Dim full = Path.Combine(targetInfFolder, record.PublishedName)
                DismCatalogTrust.RejectLinks(full)
                Using stream = File.OpenRead(full)
                    If String.Equals(Digest(stream), expectedHash, StringComparison.OrdinalIgnoreCase) Then matches.Add(record)
                End Using
            Next
            Require(matches.Count = 1, "Committed WIM did not contain one matching INF: " & details.Package.OriginalFile)
        End Sub

        Public Sub Run(args As String())
            If args.Length <> 5 Then Throw New ArgumentException("Usage: --offline-driver-test <source.wim> <index> <driver.inf> <existing-work-root>")
            Require(DismNativeInventory.IsAdministrator(), "Run from an elevated administrator terminal.")
            Dim source = Path.GetFullPath(args(1))
            Dim index As Integer
            If Not Integer.TryParse(args(2), NumberStyles.None, CultureInfo.InvariantCulture, index) OrElse index < 1 Then Throw New ArgumentException("Invalid WIM index.")
            Dim inf = Path.GetFullPath(args(3))
            Dim workRoot = Path.GetFullPath(args(4))
            Require(File.Exists(source) AndAlso String.Equals(Path.GetExtension(source), ".wim", StringComparison.OrdinalIgnoreCase), "Select a standalone source WIM.")
            Require(File.Exists(inf) AndAlso String.Equals(Path.GetExtension(inf), ".inf", StringComparison.OrdinalIgnoreCase), "Select a real signed driver INF.")
            Require(Directory.Exists(workRoot), "The work root must already exist.")
            EnsureLocal(source)
            EnsureLocal(workRoot)
            DismCatalogTrust.RejectLinks(source)
            DismCatalogTrust.RejectLinks(inf)
            CheckDirectory(workRoot)
            Dim driverRoot = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(inf))
            Dim runRoot = Path.Combine(workRoot, "DismGui-Offline-" & Guid.NewGuid().ToString("N"))
            Require(Not runRoot.StartsWith(driverRoot & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Work directory must be outside the driver source tree.")
            Dim copy = Path.Combine(runRoot, "test-copy.wim")
            Dim mount = Path.Combine(runRoot, "mount")
            Dim report = Path.Combine(runRoot, "report.txt")
            Using original As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                Dim required = original.Length * 2L + 5368709120L
                Require(New DriveInfo(Path.GetPathRoot(workRoot)).AvailableFreeSpace >= required, "Insufficient test workspace free space: need at least two WIM sizes plus 5 GiB.")
                Dim originalHash = Digest(original)
                CreatePrivateDirectory(runRoot)
                Directory.CreateDirectory(mount)
                Log(report, "Source: " & source & " | index " & index)
                Log(report, "Source SHA-256: " & originalHash)
                Log(report, "Driver INF: " & inf)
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
                    Dim scan = DismNativeInventory.ScanDriverFolder(rw, driverRoot, CancellationToken.None)
                    Dim selected = scan.Candidates.SingleOrDefault(Function(item) String.Equals(item.InfPath, inf, StringComparison.OrdinalIgnoreCase))
                    Require(selected IsNot Nothing, "Selected INF was not included in driver scan.")
                    Log(report, "Scan: " & selected.Decision.Status & " | " & selected.Decision.Reason)
                    DismDriverStagePolicy.ValidateSelection(scan, New DismInfCandidate() {selected})
                    Dim result = DismNativeInventory.StageSelectedDrivers(rw, scan, New DismInfCandidate() {selected}, CancellationToken.None)
                    For Each row In result.Rows
                        Log(report, row.State & " | " & row.InfPath & " | " & row.PublishedName & " | " & row.Detail)
                    Next
                    Require(result.Rows.Count = 1 AndAlso result.Rows(0).State = "Staged" AndAlso String.IsNullOrEmpty(result.SessionWarning), "Driver integration not independently verified. No commit.")
                    DismNativeInventory.ChangeMount(rw, DismMountAction.SaveAndUnmount)
                    Require(OwnedMount(copy, mount, CUInt(index)) Is Nothing, "Test commit did not unmount.")
                    Log(report, "Only the test copy was committed.")
                    DismNativeInventory.MountWim(copy, index, mount, True, False, True)
                    Dim ro = OwnedMount(copy, mount, CUInt(index))
                    Require(ro IsNot Nothing AndAlso ro.Mode = 1 AndAlso ro.Status = 0, "Read-only verification mount failed.")
                    Dim records = DismNativeInventory.ReadMountedDrivers(ro)
                    Dim targetFolder = Path.Combine(mount, "Windows", "INF")
                    If selected.CopyInfGraph Is Nothing Then
                        ConfirmInstalled(records, targetFolder, selected.Details, selected.Fingerprint)
                    Else
                        For Each node In selected.CopyInfGraph.Nodes
                            ConfirmInstalled(records, targetFolder, node.Details, node.InfSha256)
                            Log(report, "Persisted CopyINF: " & node.RelativeInf)
                        Next
                    End If
                    DismNativeInventory.ChangeMount(ro, DismMountAction.DiscardAndUnmount)
                    Require(OwnedMount(copy, mount, CUInt(index)) Is Nothing, "Verification mount remains registered.")
                    Require(Digest(original) = originalHash, "Original WIM fingerprint changed.")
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
