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

        Public Sub Run(fixture As String)
            Require(DismNativeInventory.IsAdministrator(), "mount test runner has administrator privileges")
            Dim originalHash = Digest(fixture)
            Dim root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture)), "mount-test-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Dim image = Path.Combine(root, "copy.wim")
            Dim mount = Path.Combine(root, "mounted")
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
                If OwnedMount(image, mount) Is Nothing Then Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
