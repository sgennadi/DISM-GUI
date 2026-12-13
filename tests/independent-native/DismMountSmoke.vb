Option Strict On
Imports System
Imports System.IO
Imports System.Linq
Imports System.Security.Cryptography
Imports System.Text
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module DismMountSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Function Digest(path As String) As String
            Using stream = File.OpenRead(path)
                Return Convert.ToHexString(SHA256.HashData(stream))
            End Using
        End Function

        Private Function OwnedMount(image As String, mount As String) As DismMountRecord
            Dim record = DismNativeInventory.GetMountRecords().SingleOrDefault(Function(item) String.Equals(Path.TrimEndingDirectorySeparator(item.MountPath), mount, StringComparison.OrdinalIgnoreCase))
            If record IsNot Nothing AndAlso (Not String.Equals(record.ImagePath, image, StringComparison.OrdinalIgnoreCase) OrElse record.ImageIndex <> 1UI) Then Throw New IOException("Unexpected mount ownership. No automatic cleanup performed.")
            Return record
        End Function

        Private Function FileDigest(image As String) As String
            Dim entry = WimLibBridge.ListDirectory(image, 1, "\").Entries.Single(Function(item) item.Name = "data.txt")
            Return WimFileHash.ComputeAsync(image, 1, entry, CancellationToken.None).GetAwaiter().GetResult()
        End Function

        Public Sub TestRecoveryPolicy()
            Dim image = Path.Combine(Path.GetTempPath(), "cleanup-policy.wim")
            Dim first As New DismMountRecord(Path.Combine(Path.GetTempPath(), "cleanup-a"), image, 1UI, 0, 2)
            Dim second As New DismMountRecord(Path.Combine(Path.GetTempPath(), "cleanup-b"), image, 2UI, 1, 2)
            Dim healthy As New DismMountRecord(first.MountPath, image, 1UI, 0, 0)
            Dim remountable As New DismMountRecord(first.MountPath, image, 1UI, 0, 1)
            Dim unknown As New DismMountRecord(first.MountPath, image, 1UI, 0, 99)
            Dim changed As New DismMountRecord(first.MountPath, image, 2UI, 0, 2)
            Dim candidates = New DismMountRecord() {first, second}
            Require(DismRecoveryPolicy.CanCleanup(candidates), "cleanup policy accepts only invalid mounts")
            Require(Not DismRecoveryPolicy.CanCleanup(Array.Empty(Of DismMountRecord)()), "cleanup policy rejects empty inventory")
            Require(Not DismRecoveryPolicy.CanCleanup(New DismMountRecord() {healthy, second}), "cleanup policy protects healthy mounts")
            Require(Not DismRecoveryPolicy.CanCleanup(New DismMountRecord() {remountable, second}), "cleanup policy protects recoverable mounts")
            Require(Not DismRecoveryPolicy.CanCleanup(New DismMountRecord() {unknown, second}), "cleanup policy rejects unknown mount state")
            DismNativeInventory.ValidateCleanupSnapshot(candidates, New DismMountRecord() {second, first})
            Require(True, "cleanup snapshot accepts unchanged inventory in a different order")
            RequireSnapshotRejected(candidates, New DismMountRecord() {first}, "cleanup rejects changed mount count")
            RequireSnapshotRejected(candidates, New DismMountRecord() {changed, second}, "cleanup rejects replaced index")
            RequireSnapshotRejected(candidates, New DismMountRecord() {first, first}, "cleanup rejects ambiguous registrations")
            RequireSnapshotRejected(candidates, New DismMountRecord() {healthy, second}, "cleanup rejects newly healthy mount")
        End Sub

        Private Sub RequireSnapshotRejected(expected As DismMountRecord(), current As DismMountRecord(), caption As String)
            Dim rejected As Boolean = False
            Try
                DismNativeInventory.ValidateCleanupSnapshot(expected, current)
            Catch ex As IOException
                rejected = True
            End Try
            Require(rejected, caption)
        End Sub

        Public Sub Run(fixture As String)
            Require(DismNativeInventory.IsAdministrator(), "mount test runner has administrator privileges")
            Dim originalHash = Digest(fixture)
            Dim root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture)), "mount-test-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Dim image = Path.Combine(root, "copy.wim")
            Dim mount = Path.Combine(root, "mounted")
            Dim automaticMount As String = Nothing
            File.Copy(fixture, image)
            Directory.CreateDirectory(mount)
            Dim abc = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("abc")))
            Dim changed = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("committed")))
            Try
                Dim marker = Path.Combine(mount, "do-not-delete.txt")
                File.WriteAllText(marker, "guard")
                Dim rejected As Boolean = False
                Try
                    DismNativeInventory.MountWim(image, 1, mount)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected AndAlso File.ReadAllText(marker) = "guard" AndAlso OwnedMount(image, mount) Is Nothing, "nonempty destination rejected without deleting its contents")
                File.Delete(marker)

                Dim beforeReadOnly = Digest(image)
                DismNativeInventory.MountWim(image, 1, mount, True, False, True)
                Dim ro = OwnedMount(image, mount)
                Require(ro IsNot Nothing AndAlso ro.Mode = 1 AndAlso ro.Status = 0, "read-only mount registered")
                Require(File.ReadAllText(Path.Combine(mount, "data.txt")) = "abc", "read-only mount exposes actual file")
                rejected = False
                Try
                    DismNativeInventory.ChangeMount(ro, DismMountAction.SaveAndUnmount)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected AndAlso OwnedMount(image, mount) IsNot Nothing, "read-only commit rejected")
                DismNativeInventory.ChangeMount(ro, DismMountAction.DiscardAndUnmount)
                Require(OwnedMount(image, mount) Is Nothing, "read-only unmount verified")
                Require(Digest(image) = beforeReadOnly, "read-only mount leaves image unchanged")

                Dim automaticRecords = DismNativeInventory.MountWim(image, 1, "", True, False, True)
                Dim automatic = automaticRecords.Single(Function(item) String.Equals(item.ImagePath, image, StringComparison.OrdinalIgnoreCase) AndAlso item.ImageIndex = 1UI)
                automaticMount = Path.TrimEndingDirectorySeparator(automatic.MountPath)
                Require(automaticMount.Length <= 32 AndAlso Path.GetFileName(automaticMount).StartsWith("DGMount-", StringComparison.Ordinal) AndAlso automatic.Mode = 1 AndAlso automatic.Status = 0, "automatic mount chooses a short private local path")
                Require(File.ReadAllText(Path.Combine(automaticMount, "data.txt")) = "abc", "automatic mount exposes actual file")
                DismNativeInventory.ChangeMount(automatic, DismMountAction.DiscardAndUnmount)
                Require(OwnedMount(image, automaticMount) Is Nothing AndAlso Digest(image) = beforeReadOnly, "automatic read-only mount closes without modifying WIM")
                If Directory.Exists(automaticMount) Then Directory.Delete(automaticMount, False)
                automaticMount = Nothing

                DismNativeInventory.MountWim(image, 1, mount, False, False, True)
                Dim rw = OwnedMount(image, mount)
                Require(rw IsNot Nothing AndAlso rw.Mode = 0 AndAlso rw.Status = 0, "read/write mount registered")
                File.WriteAllText(Path.Combine(mount, "data.txt"), "discarded", Encoding.ASCII)
                Dim stale = New DismMountRecord(rw.MountPath, rw.ImagePath, 2UI, rw.Mode, rw.Status)
                rejected = False
                Try
                    DismNativeInventory.ChangeMount(stale, DismMountAction.DiscardAndUnmount)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected AndAlso OwnedMount(image, mount) IsNot Nothing, "stale selection cannot unmount the image")
                DismNativeInventory.ChangeMount(rw, DismMountAction.DiscardAndUnmount)
                Require(OwnedMount(image, mount) Is Nothing AndAlso FileDigest(image) = abc, "discard does not persist modifications")

                DismNativeInventory.MountWim(image, 1, mount, False, False, True)
                rw = OwnedMount(image, mount)
                Require(rw IsNot Nothing AndAlso rw.Mode = 0 AndAlso rw.Status = 0, "second read/write mount registered")
                File.WriteAllText(Path.Combine(mount, "data.txt"), "committed", Encoding.ASCII)
                DismNativeInventory.ChangeMount(rw, DismMountAction.SaveAndUnmount)
                Require(OwnedMount(image, mount) Is Nothing AndAlso FileDigest(image) = changed, "commit and unmount persists actual bytes")
                Require(WimLibBridge.ReadInventory(image).Count = 2, "commit preserves both image indexes")
                Require(Digest(fixture) = originalHash, "original fixture never modified")
            Finally
                ' Only discard this test's exact healthy owned mount.
                ' Never clean all host mounts or delete a registered mount.
                Dim remaining = OwnedMount(image, mount)
                If remaining IsNot Nothing Then
                    If remaining.Status <> 0 Then Throw New IOException("Test mount requires recovery: " & mount)
                    DismNativeInventory.ChangeMount(remaining, DismMountAction.DiscardAndUnmount)
                End If
                If automaticMount IsNot Nothing Then
                    Dim autoRemaining = OwnedMount(image, automaticMount)
                    If autoRemaining IsNot Nothing Then
                        If autoRemaining.Status <> 0 Then Throw New IOException("Automatic test mount requires recovery: " & automaticMount)
                        DismNativeInventory.ChangeMount(autoRemaining, DismMountAction.DiscardAndUnmount)
                    End If
                    If OwnedMount(image, automaticMount) Is Nothing AndAlso Directory.Exists(automaticMount) Then Directory.Delete(automaticMount, False)
                End If
                If OwnedMount(image, mount) Is Nothing Then Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
