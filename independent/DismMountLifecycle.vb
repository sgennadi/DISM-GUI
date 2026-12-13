Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Runtime.InteropServices
Imports System.Security.Principal
Imports System.Security.AccessControl

Namespace IndependentDismGui
    Friend NotInheritable Class DismMountRecord
        Public ReadOnly Property MountPath As String
        Public ReadOnly Property ImagePath As String
        Public ReadOnly Property ImageIndex As UInteger
        Public ReadOnly Property Mode As Integer
        Public ReadOnly Property Status As Integer

        Public Sub New(mount As String, image As String, index As UInteger, mode As Integer, status As Integer)
            MountPath = mount
            ImagePath = image
            ImageIndex = index
            Me.Mode = mode
            Me.Status = status
        End Sub

        Public ReadOnly Property ModeText As String
            Get
                Select Case Mode
                    Case 0 : Return "Read/write"
                    Case 1 : Return "Read-only"
                    Case Else : Return "Unknown (" & Mode & ")"
                End Select
            End Get
        End Property

        Public ReadOnly Property StatusText As String
            Get
                Select Case Status
                    Case 0 : Return "OK"
                    Case 1 : Return "Needs remount"
                    Case 2 : Return "Invalid"
                    Case Else : Return "Unknown (" & Status & ")"
                End Select
            End Get
        End Property
    End Class

    Friend NotInheritable Class DismRecoveryPolicy
        Public Shared Function CanCleanup(records As IReadOnlyList(Of DismMountRecord)) As Boolean
            ' The Microsoft operation is machine-wide, not scoped to a path.
            ' Intentionally require only known invalid registrations.
            Return records IsNot Nothing AndAlso records.Count > 0 AndAlso records.All(Function(item) item IsNot Nothing AndAlso item.Status = 2 AndAlso (item.Mode = 0 OrElse item.Mode = 1) AndAlso Not String.IsNullOrWhiteSpace(item.MountPath))
        End Function

        Public Shared Function Recommendation(item As DismMountRecord) As String
            Select Case item.Status
                Case 0 : Return "Ready"
                Case 1 : Return "Remount first"
                Case 2 : Return "Review for cleanup"
                Case Else : Return "Unknown - investigate"
            End Select
        End Function
    End Class

    Friend Enum DismMountAction
        SaveChanges
        SaveAndUnmount
        DiscardAndUnmount
        Remount
    End Enum

    Partial Friend NotInheritable Class DismNativeInventory
        Private Shared ReadOnly LifecycleGate As New Object()
        Private Const MountReadOnly As UInteger = 1UI
        Private Const MountOptimize As UInteger = 2UI
        Private Const MountCheckIntegrity As UInteger = 4UI
        Private Const CommitFlag As UInteger = 0UI
        Private Const DiscardFlag As UInteger = 1UI

        <UnmanagedFunctionPointer(CallingConvention.Winapi)>
        Private Delegate Sub DismProgress(current As UInteger, total As UInteger, userData As IntPtr)

        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismMountImage(image As String, mount As String, index As UInteger, imageName As String, identifier As Integer, flags As UInteger, cancelEvent As IntPtr, progress As DismProgress, userData As IntPtr) As Integer
        End Function
        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismUnmountImage(mount As String, flags As UInteger, cancelEvent As IntPtr, progress As DismProgress, userData As IntPtr) As Integer
        End Function
        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismRemountImage(mount As String) As Integer
        End Function
        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismOpenSession(imagePath As String, windowsDirectory As String, systemDrive As String, ByRef session As UInteger) As Integer
        End Function
        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismCloseSession(session As UInteger) As Integer
        End Function
        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismCommitImage(session As UInteger, flags As UInteger, cancelEvent As IntPtr, progress As DismProgress, userData As IntPtr) As Integer
        End Function

        <DllImport("DismApi.dll", EntryPoint:="DismCleanupMountpoints", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function NativeCleanupMountpoints() As Integer
        End Function

        Public Shared Function IsAdministrator() As Boolean
            Using identity = WindowsIdentity.GetCurrent()
                Return New WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            End Using
        End Function

        Private Shared Sub RequireAdministrator()
            If Not IsAdministrator() Then Throw New UnauthorizedAccessException("Run DISM GUI as administrator to manage mounts.")
        End Sub

        Private Shared Function WithLifecycle(Of T)(operation As Func(Of T), Optional diagnosticLog As String = Nothing, Optional diagnosticScratch As String = Nothing) As T
            SyncLock LifecycleGate
                ' Explicit log/scratch paths are used only by the opt-in VM
                ' diagnostic. Ordinary GUI operations retain system defaults.
                If (diagnosticLog Is Nothing) <> (diagnosticScratch Is Nothing) Then Throw New ArgumentException("Provide both diagnostic log and scratch paths.")
                If diagnosticLog IsNot Nothing Then
                    Dim checkedLog = LocalPath(diagnosticLog)
                    Dim checkedScratch = LocalPath(diagnosticScratch)
                    If Not Directory.Exists(checkedScratch) OrElse File.Exists(checkedLog) OrElse Directory.Exists(checkedLog) Then Throw New IOException("Invalid diagnostic workspace.")
                    RejectReparseAncestors(New DirectoryInfo(checkedScratch))
                    RejectReparseAncestors(New DirectoryInfo(Path.GetDirectoryName(checkedLog)))
                End If
                Check(DismInitialize(If(diagnosticLog Is Nothing, 1, 2), diagnosticLog, diagnosticScratch), "DismInitialize", False)
                Dim completed As Boolean = False
                Try
                    Dim result = operation()
                    completed = True
                    Return result
                Finally
                    Dim hr = DismShutdown()
                    If completed Then Check(hr, "DismShutdown; refresh mount state before retrying", False)
                End Try
            End SyncLock
        End Function

        Private Shared Function LoadMountRecords() As IReadOnlyList(Of DismMountRecord)
            Dim data As IntPtr
            Dim count As UInteger
            Try
                Check(DismGetMountedImageInfo(data, count), "DismGetMountedImageInfo")
                ValidateArray(data, count)
                Dim records As New List(Of DismMountRecord)(CInt(count))
                For i As Integer = 0 To CInt(count) - 1
                    Dim item = Marshal.PtrToStructure(Of MountedInfo)(IntPtr.Add(data, i * Marshal.SizeOf(Of MountedInfo)()))
                    records.Add(New DismMountRecord(Value(item.MountPath), Value(item.ImageFilePath), item.ImageIndex, item.MountMode, item.MountStatus))
                Next
                Return records.AsReadOnly()
            Finally
                If data <> IntPtr.Zero Then DismDelete(data)
            End Try
        End Function

        Public Shared Function GetMountRecords() As IReadOnlyList(Of DismMountRecord)
            Return WithLifecycle(Function() LoadMountRecords())
        End Function

        Private Shared Function LocalPath(value As String) As String
            If String.IsNullOrWhiteSpace(value) OrElse Not Path.IsPathFullyQualified(value) OrElse value.StartsWith("\\", StringComparison.Ordinal) Then Throw New ArgumentException("Use an absolute local drive path.")
            Dim full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value))
            If full.Length < 3 OrElse full(1) <> ":"c OrElse full(2) <> "\"c OrElse full.IndexOf(":"c, 2) >= 0 Then Throw New ArgumentException("Invalid local drive path.")
            Dim drive As New DriveInfo(Path.GetPathRoot(full))
            If drive.DriveType <> DriveType.Fixed Then Throw New IOException("Only local fixed drives are supported by Mount Manager.")
            Return full
        End Function

        Private Shared Sub RejectReparseAncestors(directory As DirectoryInfo)
            While directory IsNot Nothing
                If (directory.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("A reparse point is not allowed in the new mount/source path: " & directory.FullName)
                directory = directory.Parent
            End While
        End Sub

        Private Shared Function EqualPath(left As String, right As String) As Boolean
            Return String.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase)
        End Function

        Private Shared Function Overlaps(left As String, right As String) As Boolean
            Dim a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left))
            Dim b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right))
            Return EqualPath(a, b) OrElse a.StartsWith(b & "\", StringComparison.OrdinalIgnoreCase) OrElse b.StartsWith(a & "\", StringComparison.OrdinalIgnoreCase)
        End Function

        Private Shared Function MatchMount(records As IReadOnlyList(Of DismMountRecord), expected As DismMountRecord) As DismMountRecord
            If expected Is Nothing Then Throw New ArgumentNullException(NameOf(expected))
            Dim matches = records.Where(Function(item) EqualPath(item.MountPath, expected.MountPath)).ToArray()
            If matches.Length <> 1 Then Throw New IOException("The selected mount no longer exists or is ambiguous. Refresh the inventory.")
            Dim current = matches(0)
            If Not EqualPath(current.ImagePath, expected.ImagePath) OrElse current.ImageIndex <> expected.ImageIndex OrElse current.Mode <> expected.Mode OrElse current.Status <> expected.Status Then
                Throw New IOException("The selected mount changed. Refresh and select it again.")
            End If
            Return current
        End Function

        Friend Shared Sub ValidateCleanupSnapshot(expected As IReadOnlyList(Of DismMountRecord), current As IReadOnlyList(Of DismMountRecord))
            If Not DismRecoveryPolicy.CanCleanup(expected) OrElse Not DismRecoveryPolicy.CanCleanup(current) Then Throw New IOException("Cleanup requires only known invalid mounts. Close healthy mounts or recover remountable images first.")
            If expected.Count <> current.Count Then Throw New IOException("Mount inventory changed. Refresh and review the cleanup scope again.")
            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each item In expected
                If Not seen.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.MountPath))) Then Throw New IOException("Ambiguous cleanup snapshot.")
                MatchMount(current, item)
            Next
        End Sub

        Public Shared Function CleanupInvalidMounts(expected As IReadOnlyList(Of DismMountRecord)) As IReadOnlyList(Of DismMountRecord)
            RequireAdministrator()
            Return WithLifecycle(Function()
                                     ValidateCleanupSnapshot(expected, LoadMountRecords())
                                     ' Never delete mount directories or registry entries ourselves.
                                     Check(NativeCleanupMountpoints(), "DismCleanupMountpoints")
                                     Dim remaining = LoadMountRecords()
                                     If remaining.Any(Function(item) item.Status = 2) Then Throw New IOException("DISM completed cleanup but invalid mounts remain. Refresh and investigate; do not automatically retry.")
                                     Return remaining
                                 End Function)
        End Function

        Private Shared Function MakeProgress(report As IProgress(Of Integer)) As DismProgress
            Return Sub(current, total, userData)
                       If report Is Nothing OrElse total = 0UI Then Return
                       Try
                           report.Report(CInt(Math.Min(100.0, Math.Floor(CDbl(current) * 100.0 / CDbl(total)))))
                       Catch
                           ' Never propagate a managed callback exception into DISM.
                       End Try
                   End Sub
        End Function

        ' Prefer a short path on the image's local NTFS volume. If it is
        ' not NTFS, use the Windows volume. No fixed path is reused.
        Private Shared Function PlanAutomaticMount(source As String) As String
            Dim roots As New List(Of String) From {Path.GetPathRoot(source), Path.GetPathRoot(Environment.SystemDirectory)}
            For Each root In roots.Distinct(StringComparer.OrdinalIgnoreCase)
                Dim volume As New DriveInfo(root)
                If volume.DriveType <> DriveType.Fixed OrElse Not String.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Continue For
                For attempt As Integer = 1 To 8
                    Dim candidate = Path.Combine(root, "DGMount-" & Guid.NewGuid().ToString("N").Substring(0, 16))
                    If Not Directory.Exists(candidate) AndAlso Not File.Exists(candidate) Then Return LocalPath(candidate)
                Next
            Next
            Throw New IOException("No short local NTFS mount directory can be allocated. Select an empty local NTFS directory.")
        End Function

        Private Shared Sub CreateAutomaticMount(target As String)
            RejectReparseAncestors(New DirectoryInfo(Path.GetDirectoryName(target)))
            If File.Exists(target) OrElse Directory.Exists(target) Then Throw New IOException("Automatic mount directory already exists.")
            Dim security As New DirectorySecurity()
            security.SetAccessRuleProtection(True, False)
            Using identity = WindowsIdentity.GetCurrent()
                For Each sid In New SecurityIdentifier() {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
                    security.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
                Next
            End Using
            FileSystemAclExtensions.CreateDirectory(security, target)
            RejectReparseAncestors(New DirectoryInfo(target))
            If Directory.EnumerateFileSystemEntries(target).Any() Then Throw New IOException("Automatic mount directory is unexpectedly nonempty.")
        End Sub

        Public Shared Function MountWim(image As String, index As Integer, mount As String, Optional isReadOnly As Boolean = True, Optional optimize As Boolean = False, Optional checkIntegrity As Boolean = True, Optional report As IProgress(Of Integer) = Nothing) As IReadOnlyList(Of DismMountRecord)
            RequireAdministrator()
            Return WithLifecycle(Function()
                                     Dim source = LocalPath(image)
                                     If Not String.Equals(Path.GetExtension(source), ".wim", StringComparison.OrdinalIgnoreCase) OrElse Not File.Exists(source) Then Throw New IOException("Select an existing standalone WIM file.")
                                     Dim automatic = String.IsNullOrWhiteSpace(mount)
                                     Dim target = If(automatic, PlanAutomaticMount(source), LocalPath(mount))
                                     If Not automatic AndAlso (Not Directory.Exists(target) OrElse EqualPath(target, Path.GetPathRoot(target))) Then Throw New IOException("Select an existing non-root mount directory or leave the mount field empty for automatic selection.")
                                     If Not String.Equals(New DriveInfo(Path.GetPathRoot(target)).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("The mount directory must be on NTFS.")
                                     RejectReparseAncestors(New DirectoryInfo(If(automatic, Path.GetDirectoryName(target), target)))
                                     RejectReparseAncestors(New FileInfo(source).Directory)
                                     Dim attributes = File.GetAttributes(source)
                                     If (attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("The source WIM cannot be a reparse point.")
                                     If Not isReadOnly AndAlso (attributes And FileAttributes.ReadOnly) <> 0 Then Throw New IOException("The WIM is marked read-only.")
                                     If Not automatic AndAlso Directory.EnumerateFileSystemEntries(target).Any() Then Throw New IOException("The mount directory must be empty.")
                                     If Overlaps(source, target) Then Throw New IOException("The source must not be inside the mount directory.")
                                     For Each existing In LoadMountRecords()
                                         If Overlaps(existing.MountPath, target) OrElse Overlaps(existing.MountPath, source) Then Throw New IOException("The source or destination overlaps an existing DISM mount.")
                                         If EqualPath(existing.ImagePath, source) AndAlso (Not isReadOnly OrElse existing.Mode <> 1) Then Throw New IOException("The source WIM already has a mount with potentially conflicting write access.")
                                     Next
                                     Using archive As New WimReadArchive(source)
                                         If archive.Paths.Count <> 1 OrElse index < 1 OrElse index > archive.ImageCount Then Throw New ArgumentOutOfRangeException(NameOf(index), "Invalid standalone WIM index.")
                                     End Using
                                     ' Create only after all non-mutating checks. Keep the folder
                                     ' on failure/unmount for diagnosis; never delete a mount by name.
                                     If automatic Then CreateAutomaticMount(target)
                                     Dim flags As UInteger = If(isReadOnly, MountReadOnly, 0UI) Or If(optimize, MountOptimize, 0UI) Or If(checkIntegrity, MountCheckIntegrity, 0UI)
                                     Dim callback = MakeProgress(report)
                                     Dim hr = DismMountImage(source, target, CUInt(index), Nothing, 0, flags, IntPtr.Zero, callback, IntPtr.Zero)
                                     GC.KeepAlive(callback)
                                     Try
                                         Check(hr, "DismMountImage")
                                     Catch ex As InvalidOperationException When automatic
                                         Throw New InvalidOperationException(ex.Message & " Automatic mount directory: " & target & ". Refresh mount inventory before retrying.", ex)
                                     End Try
                                     Dim records = LoadMountRecords()
                                     If Not records.Any(Function(item) EqualPath(item.MountPath, target) AndAlso EqualPath(item.ImagePath, source) AndAlso item.ImageIndex = CUInt(index) AndAlso item.Mode = If(isReadOnly, 1, 0) AndAlso item.Status = 0) Then Throw New IOException("Mount returned success, but the expected mount state could not be verified. Refresh the inventory.")
                                     Return records
                                 End Function)
        End Function

        Public Shared Function ChangeMount(expected As DismMountRecord, action As DismMountAction, Optional report As IProgress(Of Integer) = Nothing) As IReadOnlyList(Of DismMountRecord)
            RequireAdministrator()
            Return WithLifecycle(Function()
                                     Dim current = MatchMount(LoadMountRecords(), expected)
                                     Dim target = LocalPath(current.MountPath)
                                     If Not String.Equals(Path.GetExtension(current.ImagePath), ".wim", StringComparison.OrdinalIgnoreCase) Then Throw New NotSupportedException("This Mount Manager currently manages WIM mounts only.")
                                     LocalPath(current.ImagePath)
                                     If current.Mode <> 0 AndAlso current.Mode <> 1 Then Throw New IOException("Unknown mount access mode.")
                                     Dim callback = MakeProgress(report)
                                     Select Case action
                                         Case DismMountAction.Remount
                                             If current.Status <> 1 Then Throw New IOException("Remount is available only for images that need remount.")
                                             Check(DismRemountImage(target), "DismRemountImage")
                                         Case DismMountAction.SaveChanges
                                             If current.Status <> 0 OrElse current.Mode <> 0 Then Throw New IOException("Commit requires a healthy read/write mount.")
                                             Dim session As UInteger
                                             Check(DismOpenSession(target, Nothing, Nothing, session), "DismOpenSession")
                                             Dim saved As Boolean = False
                                             Try
                                                 Check(DismCommitImage(session, CommitFlag, IntPtr.Zero, callback, IntPtr.Zero), "DismCommitImage")
                                                 saved = True
                                             Finally
                                                 Dim closeResult = DismCloseSession(session)
                                                 If saved Then Check(closeResult, "DismCloseSession after commit")
                                             End Try
                                         Case DismMountAction.SaveAndUnmount, DismMountAction.DiscardAndUnmount
                                             If current.Status <> 0 Then Throw New IOException("Only healthy mounts can be unmounted here. Refresh or remount first.")
                                             If action = DismMountAction.SaveAndUnmount AndAlso current.Mode <> 0 Then Throw New IOException("Read-only mounts must be closed without commit.")
                                             Dim flags = If(action = DismMountAction.SaveAndUnmount, CommitFlag, DiscardFlag)
                                             Check(DismUnmountImage(target, flags, IntPtr.Zero, callback, IntPtr.Zero), "DismUnmountImage")
                                         Case Else
                                             Throw New ArgumentOutOfRangeException(NameOf(action))
                                     End Select
                                     GC.KeepAlive(callback)
                                     Dim records = LoadMountRecords()
                                     Dim remaining = records.Where(Function(item) EqualPath(item.MountPath, target)).ToArray()
                                     If action = DismMountAction.SaveAndUnmount OrElse action = DismMountAction.DiscardAndUnmount Then
                                         If remaining.Length <> 0 Then Throw New IOException("Unmount returned success, but the mount is still registered. Refresh before any retry.")
                                     Else
                                         If remaining.Length <> 1 OrElse remaining(0).Status <> 0 OrElse remaining(0).ImageIndex <> current.ImageIndex OrElse remaining(0).Mode <> current.Mode OrElse Not EqualPath(remaining(0).ImagePath, current.ImagePath) Then Throw New IOException("The resulting mount state could not be verified. Refresh before any retry.")
                                     End If
                                     Return records
                                 End Function)
        End Function
    End Class
End Namespace
