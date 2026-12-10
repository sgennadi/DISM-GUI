Option Strict On
Imports System
Imports System.IO
Imports System.Linq
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module DismDriverSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Public Sub TestFilters()
            Dim vendor As New DismDriverRecord("oem42.inf", "C:\Windows\System32\DriverStore\FileRepository\vendor.inf", "Vendor", "Net", "1.2.3.4", "2026-01-02", False, True, 2, "vendor.cat")
            Dim inbox As New DismDriverRecord("disk.inf", "disk.inf", "Microsoft", "DiskDrive", "10.0.1.0", "2006-06-21", True, True, 2, "disk.cat")
            Require(vendor.Matches(" OEM42 ", False), "driver filter ignores case and surrounding spaces")
            Require(vendor.Matches("vendor.cat", False) AndAlso vendor.Matches("1.2.3", False), "driver filter matches catalog and version")
            Require(Not vendor.Matches("not-a-match", True), "driver filter rejects unrelated query")
            Require(Not inbox.Matches("", False) AndAlso inbox.Matches("Microsoft", True), "inbox inclusion filter")
        End Sub

        Public Sub TestNativeOnline()
            Require(DismNativeInventory.IsAdministrator(), "driver inventory test has administrator privileges")
            Dim records = DismNativeInventory.ReadOnlineDrivers()
            Require(records.Count > 0, "native DISM returned real host driver packages")
            Require(records.Any(Function(item) item.InBox), "native DISM returned Windows inbox drivers")
            Require(records.All(Function(item) Not String.IsNullOrWhiteSpace(item.PublishedName)), "native driver package names are present")
            For Each item In records
                Dim parsed As System.Version = Nothing
                RequireVersion(item.Version, parsed)
                If item.SignatureCode < 0 OrElse item.SignatureCode > 2 Then Throw New InvalidDataException("Unexpected driver signature enum: " & item.SignatureCode)
            Next
            Require(True, "native driver version and signature fields are valid")
            Dim root = Path.Combine(Path.GetTempPath(), "nonexistent-driver-mount-" & Guid.NewGuid().ToString("N"))
            Dim stale As New DismMountRecord(root, root & ".wim", 1UI, 1, 0)
            Dim rejected As Boolean = False
            Try
                DismNativeInventory.ReadMountedDrivers(stale)
            Catch ex As IOException
                rejected = True
            End Try
            Require(rejected, "offline inventory rejects an unregistered mount; no online fallback")
        End Sub

        Private Sub RequireVersion(value As String, ByRef parsed As System.Version)
            If Not System.Version.TryParse(value, parsed) OrElse parsed.Revision < 0 Then Throw New InvalidDataException("Invalid driver version: " & value)
        End Sub
    End Module
End Namespace
