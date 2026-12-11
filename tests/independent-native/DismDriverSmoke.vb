Option Strict On
Imports System
Imports System.IO
Imports System.Collections.Generic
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

        Private Function Inf(version As String, buildDate As String, Optional arch As UInteger = 9UI, Optional hardwareId As String = "PCI\VEN_1234&DEV_5678", Optional provider As String = "Vendor", Optional signature As Integer = 2) As DismInfDetails
            Dim package As New DismDriverRecord("oem42.inf", "vendor.inf", provider, "Net", version, buildDate, False, False, signature, "vendor.cat")
            Dim hardware As New Dictionary(Of UInteger, IReadOnlyList(Of String)) From {{arch, Array.AsReadOnly(New String() {hardwareId})}}
            Return New DismInfDetails(package, "{4d36e972-e325-11ce-bfc1-08002be10318}", hardware)
        End Function

        Public Sub TestComparison()
            Dim older = Inf("1.9.0.0", "2025-01-01")
            Dim candidate = Inf("1.10.0.0", "2025-02-01")
            Dim empty = Array.Empty(Of DismInfDetails)()
            Dim installed = New DismInfDetails() {older}
            Require(DismDriverComparison.Evaluate(candidate, 9UI, empty).Status = "New INF family", "new INF family detected")
            Require(DismDriverComparison.Evaluate(candidate, 9UI, installed).Status = "Newer candidate", "numeric comparison 1.10 > 1.9")
            Require(Not DismDriverComparison.Evaluate(candidate, 12UI, installed).Eligible, "wrong architecture rejected")
            Require(Not DismDriverComparison.Evaluate(candidate, 9UI, New DismInfDetails() {candidate}).Eligible, "matching version not automatically selected")
            Require(Not DismDriverComparison.Evaluate(older, 9UI, New DismInfDetails() {candidate}).Eligible, "downgrade rejected")
            Require(Not DismDriverComparison.Evaluate(Inf("2.0.0.0", "2024-01-01"), 9UI, installed).Eligible, "mixed date and version rejected")
            Require(Not DismDriverComparison.Evaluate(Inf("2.0.0.0", "2026-01-01", hardwareId:="PCI\VEN_9999&DEV_1234"), 9UI, installed).Eligible, "different hardware IDs require review")
            Require(Not DismDriverComparison.Evaluate(Inf("2.0.0.0", "2026-01-01", provider:="Other vendor"), 9UI, installed).Eligible, "different provider requires review")
            Require(Not DismDriverComparison.Evaluate(Inf("2.0.0.0", "2026-01-01", signature:=1), 9UI, empty).Eligible, "unsigned package not selected")
            Require(Not DismDriverComparison.Evaluate(Inf("invalid", "2026-01-01"), 9UI, empty).Eligible, "invalid version not selected")
            Require(Not DismDriverComparison.Evaluate(candidate, 9UI, Nothing).Eligible, "missing inventory not selected")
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
            Dim sampled = records.First(Function(item) String.Equals(item.PublishedName, "disk.inf", StringComparison.OrdinalIgnoreCase))
            Dim detail = DismNativeInventory.ReadOnlineInfDetails(sampled.PublishedName)
            Require(detail IsNot Nothing AndAlso detail.Package IsNot Nothing, "native DismGetDriverInfo returned package metadata")
            Require(DismDriverComparison.SameOriginal(sampled, detail.Package), "native installed INF identity matches inventory")
            Require(DismDriverComparison.SameText(sampled.Version, detail.Package.Version), "native installed INF version matches inventory")
            Dim classId As Guid
            Require(Guid.TryParse(detail.ClassGuid, classId), "native INF class GUID is valid")
            Require(detail.Hardware.Count > 0, "native INF models contain architecture and hardware IDs")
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
