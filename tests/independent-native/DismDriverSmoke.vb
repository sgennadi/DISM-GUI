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
            Require(DismNativeInventory.IsPublishedOemInfName("oem42.inf") AndAlso DismNativeInventory.IsPublishedOemInfName("OEM0.INF"), "published OEM INF basename accepted")
            For Each invalid In New String() {"pci.inf", "..\oem1.inf", "oem1.inf:stream", "oem1.inf.", "oem1.inf" & vbLf, "C:\oem1.inf"}
                Require(Not DismNativeInventory.IsPublishedOemInfName(invalid), "noncanonical published INF name rejected")
            Next
            Require(DismNativeInventory.SafeStoreRelativePath("sub/payload.sys") = "sub\payload.sys", "DriverStore relative payload path normalized")
            For Each invalid In New String() {"..\payload.sys", "C:\payload.sys", "a:stream", "folder\\x.sys", "file.sys.", "file.sys ", "folder\..\file.sys"}
                Dim rejected As Boolean = False
                Try
                    DismNativeInventory.SafeStoreRelativePath(invalid)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "unsafe DriverStore relative member rejected")
            Next
            Require(DismNativeInventory.IsMountedInfTagAllowed(0UI) AndAlso DismNativeInventory.IsMountedInfTagAllowed(&H80000008UI), "ordinary and WIM Mount leaf tags accepted")
            For Each invalid In New UInteger() {&HA0000003UI, &HA000000CUI, &H80000017UI, &H9000001AUI, &H8000FFFFUI}
                Require(Not DismNativeInventory.IsMountedInfTagAllowed(invalid), "junction, symlink, WOF, cloud and unknown tags rejected")
            Next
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

        Private Function Candidate(root As String, relative As String, detail As DismInfDetails, arch As UInteger) As DismInfCandidate
            Dim package As New DismPackageAuditResult(New DismPackageAuditRow() {New DismPackageAuditRow(Path.GetFileName(relative), True, "Policy test only", New String("A"c, 64))}, New String("B"c, 64))
            Return New DismInfCandidate(Path.Combine(root, relative), detail, New String("A"c, 64), DismDriverComparison.Evaluate(detail, arch, Array.Empty(Of DismInfDetails)()), New DismCatalogResult("Synthetic test trust", "Policy unit test only", True, New String("B"c, 64)), package)
        End Function

        Private Sub ExpectStageRejected(scan As DismInfScanResult, selection As DismInfCandidate(), caption As String)
            Dim rejected As Boolean = False
            Try
                DismDriverStagePolicy.ValidateSelection(scan, selection)
            Catch ex As Exception When TypeOf ex Is InvalidOperationException OrElse TypeOf ex Is ArgumentException OrElse TypeOf ex Is NotSupportedException
                rejected = True
            End Try
            Require(rejected, caption)
        End Sub

        Public Sub TestStagePolicy()
            Dim root = Path.Combine(Path.GetTempPath(), "stage-policy")
            Dim detail = Inf("2.0.0.0", "2026-01-01")
            Dim good = Candidate(root, "a\vendor.inf", detail, 9UI)
            Dim duplicate = Candidate(root, "b\vendor.inf", detail, 9UI)
            Dim unsigned = Candidate(root, "c\vendor.inf", Inf("3.0.0.0", "2026-01-02", signature:=1), 9UI)
            Dim uniqueScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {good}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(uniqueScan).SequenceEqual(New DismInfCandidate() {good}), "unique eligible driver selected automatically")
            Dim mutableCandidates As DismInfCandidate() = {good}
            Dim snapshot As New DismInfScanResult(9UI, root, mutableCandidates, 0)
            mutableCandidates(0) = duplicate
            Require(snapshot.Candidates(0) Is good AndAlso snapshot.ContainsCandidate(good) AndAlso Not snapshot.ContainsCandidate(duplicate), "scan selection index is immutable and uses candidate identity")
            ExpectStageRejected(snapshot, New DismInfCandidate() {duplicate}, "replacement outside immutable scan rejected")
            Dim noAudit As New DismInfCandidate(good.InfPath, good.Details, good.Fingerprint, good.Decision)
            Dim noAuditScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {noAudit}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(noAuditScan).Count = 0, "missing independent catalog audit blocks auto-selection")
            ExpectStageRejected(noAuditScan, New DismInfCandidate() {noAudit}, "missing catalog audit blocks staging")
            Dim badAudit As New DismInfCandidate(good.InfPath, good.Details, good.Fingerprint, good.Decision, New DismCatalogResult("CAT unverified", "test", False))
            Dim badAuditScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {badAudit}, 0)
            ExpectStageRejected(badAuditScan, New DismInfCandidate() {badAudit}, "untrusted CAT blocks staging even when DISM reports signed")
            Dim wrongHash As New DismInfCandidate(good.InfPath, good.Details, good.Fingerprint, good.Decision, New DismCatalogResult("Synthetic test trust", "test", True, New String("Z"c, 64)))
            Dim wrongHashScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {wrongHash}, 0)
            ExpectStageRejected(wrongHashScan, New DismInfCandidate() {wrongHash}, "invalid catalog fingerprint rejected")
            Dim noPackage As New DismInfCandidate(good.InfPath, good.Details, good.Fingerprint, good.Decision, good.CatalogAudit)
            Dim noPackageScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {noPackage}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(noPackageScan).Count = 0, "missing full package audit blocks automatic selection")
            ExpectStageRejected(noPackageScan, New DismInfCandidate() {noPackage}, "trusted INF/CAT alone cannot authorize staging")
            Dim changedPackage As New DismInfCandidate(good.InfPath, good.Details, New String("C"c, 64), good.Decision, good.CatalogAudit, good.PackageAudit)
            Dim changedScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {changedPackage}, 0)
            ExpectStageRejected(changedScan, New DismInfCandidate() {changedPackage}, "package snapshot must match the scanned INF fingerprint")
            DismDriverStagePolicy.ValidateSelection(uniqueScan, New DismInfCandidate() {good})
            Require(True, "unique reviewed selection accepted")
            Dim ambiguous As New DismInfScanResult(9UI, root, New DismInfCandidate() {good, duplicate}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(ambiguous).Count = 0, "duplicate INF family excluded from automatic selection")
            ExpectStageRejected(ambiguous, New DismInfCandidate() {good, duplicate}, "duplicate original INF selection rejected")
            ExpectStageRejected(uniqueScan, New DismInfCandidate() {duplicate}, "unreviewed candidate rejected")
            ExpectStageRejected(uniqueScan, Array.Empty(Of DismInfCandidate)(), "empty staging request rejected")
            Dim unsignedScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {unsigned}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(unsignedScan).Count = 0, "unsigned package excluded from selection")
            ExpectStageRejected(unsignedScan, New DismInfCandidate() {unsigned}, "unsigned staging request rejected")
            Dim x86 = Candidate(root, "x86\vendor.inf", Inf("2.0.0.0", "2026-01-01", arch:=0UI), 0UI)
            Dim x86Scan As New DismInfScanResult(0UI, root, New DismInfCandidate() {x86}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(x86Scan).Count = 0, "x86 staging disabled without independent signature validation")
            ExpectStageRejected(x86Scan, New DismInfCandidate() {x86}, "x86 staging request rejected")
            Dim arm = Candidate(root, "arm64\vendor.inf", Inf("2.0.0.0", "2026-01-01", arch:=12UI), 12UI)
            Dim armScan As New DismInfScanResult(12UI, root, New DismInfCandidate() {arm}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(armScan).Count = 1, "ARM64 eligible package selected")
            Dim criticalPackage As New DismDriverRecord("oem99.inf", "critical.inf", "Vendor", "Net", "2.0.0.0", "2026-01-01", False, True, 2, "critical.cat")
            Dim criticalDetails As New DismInfDetails(criticalPackage, detail.ClassGuid, detail.Hardware)
            Dim critical = Candidate(root, "critical.inf", criticalDetails, 9UI)
            Dim criticalScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {critical}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(criticalScan).Count = 0, "boot critical packages require explicit selection")
            Dim visible As New HashSet(Of DismInfCandidate) From {good}
            Require(DismDriverStagePolicy.NewInView(uniqueScan, visible).Single() Is good, "Select new works without a highlighted row")
            Require(DismDriverStagePolicy.NewInView(ambiguous, visible).Count = 0, "filter cannot hide duplicate INF identity")
            Require(DismDriverStagePolicy.NewInView(uniqueScan, New HashSet(Of DismInfCandidate) From {duplicate}).Count = 0, "hidden and stale candidates excluded")
            Require(DismDriverStagePolicy.NewInView(criticalScan, New HashSet(Of DismInfCandidate) From {critical}).Count = 0, "Select new excludes boot-critical drivers")
            Dim upgrade As New DismInfCandidate(good.InfPath, detail, good.Fingerprint, DismDriverComparison.Evaluate(detail, 9UI, New DismInfDetails() {Inf("1.0.0.0", "2025-01-01")}), good.CatalogAudit, good.PackageAudit)
            Dim upgradeScan As New DismInfScanResult(9UI, root, New DismInfCandidate() {upgrade}, 0)
            Require(DismDriverStagePolicy.DefaultSelection(upgradeScan).Single() Is upgrade AndAlso DismDriverStagePolicy.NewInView(upgradeScan, New HashSet(Of DismInfCandidate) From {upgrade}).Count = 0, "Select new excludes upgrades without changing default recommendations")
            Dim many As New List(Of DismInfCandidate)()
            For i As Integer = 0 To DismDriverStagePolicy.MaxBatch
                Dim name = "item" & i & ".inf"
                Dim record As New DismDriverRecord("", name, "Vendor", "Net", "2.0.0.0", "2026-01-01", False, False, 2, "vendor.cat")
                many.Add(Candidate(root, name, New DismInfDetails(record, detail.ClassGuid, detail.Hardware), 9UI))
            Next
            Dim large As New DismInfScanResult(9UI, root, many.AsReadOnly(), 0)
            Dim tooMany As Boolean = False
            Try
                DismDriverStagePolicy.NewInView(large, New HashSet(Of DismInfCandidate)(many))
            Catch ex As InvalidOperationException
                tooMany = True
            End Try
            Require(tooMany AndAlso DismDriverStagePolicy.DefaultSelection(large).Count = 0, "oversized selection is never silently truncated")
            Require(DismDriverStagePolicy.NewInView(large, New HashSet(Of DismInfCandidate)(many.Take(3))).Count = 3, "filter narrows large scan before selection limit")
            Require(DismDriverStagePolicy.SameDetails(detail, detail, 9UI), "same staged metadata accepted")
            Require(Not DismDriverStagePolicy.SameDetails(detail, Inf("2.1.0.0", "2026-01-01"), 9UI), "changed version rejected during revalidation")
            Require(Not DismDriverStagePolicy.SameDetails(detail, Inf("2.0.0.0", "2026-01-01", signature:=1), 9UI), "changed signature rejected during revalidation")
            Require(Not DismDriverStagePolicy.SameDetails(detail, detail, 12UI), "missing architecture hardware IDs rejected")
        End Sub

        Public Sub TestCatalogFailures()
            Dim root = Path.Combine(Path.GetTempPath(), "catalog-audit-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Try
                Dim infPath = Path.Combine(root, "fixture.inf")
                Dim catPath = Path.Combine(root, "fixture.cat")
                File.WriteAllText(infPath, "[Version]" & Environment.NewLine & "Signature=""$Windows NT$""")
                Dim missing = DismCatalogTrust.AuditInf(infPath, "fixture.cat")
                Require(Not missing.Trusted AndAlso missing.Status = "CAT missing", "missing catalog rejected")
                File.WriteAllBytes(catPath, New Byte() {1, 2, 3, 4, 5})
                Dim malformed = DismCatalogTrust.AuditInf(infPath, catPath)
                Require(Not malformed.Trusted AndAlso malformed.Status = "CAT unverified", "malformed catalog rejected")
                Require(Not DismCatalogTrust.AuditInf(infPath, "..\outside.cat").Trusted, "catalog outside source directory rejected")
                Require(Not DismCatalogTrust.AuditInf(infPath, "").Trusted, "missing explicit catalog name rejected")
                Require(Not DismCatalogTrust.AuditInf(catPath, catPath).Trusted, "non-INF member rejected")
            Finally
                Directory.Delete(root, True)
            End Try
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
