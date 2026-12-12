Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class DismDriverStageRow
        Public ReadOnly Property InfPath As String
        Public ReadOnly Property PublishedName As String
        Public ReadOnly Property State As String
        Public ReadOnly Property Detail As String

        Public Sub New(path As String, published As String, state As String, detail As String)
            InfPath = path
            PublishedName = published
            Me.State = state
            Me.Detail = detail
        End Sub
    End Class

    Friend NotInheritable Class DismDriverStageResult
        Public ReadOnly Property Rows As IReadOnlyList(Of DismDriverStageRow)
        Public ReadOnly Property Requested As Integer
        Public ReadOnly Property SessionWarning As String

        Public Sub New(rows As IReadOnlyList(Of DismDriverStageRow), requested As Integer, warning As String)
            Me.Rows = rows
            Me.Requested = requested
            SessionWarning = warning
        End Sub
    End Class

    Friend NotInheritable Class DismDriverStagePolicy
        Public Const MaxBatch As Integer = 100

        Public Shared Function DefaultSelection(scan As DismInfScanResult) As IReadOnlyList(Of DismInfCandidate)
            Dim result As New List(Of DismInfCandidate)()
            If scan Is Nothing OrElse (scan.Architecture <> 9UI AndAlso scan.Architecture <> 12UI) Then Return result.AsReadOnly()
            ' Ambiguous source families are never selected automatically.
            Dim groups = scan.Candidates.Where(Function(item) item.Details IsNot Nothing AndAlso item.Details.Package IsNot Nothing).GroupBy(Function(item) Path.GetFileName(item.Details.Package.OriginalFile), StringComparer.OrdinalIgnoreCase)
            For Each group In groups
                If group.Count() <> 1 Then Continue For
                Dim item = group.First()
                If item.Decision.Eligible AndAlso HasReviewedPackage(item) AndAlso item.Details.Package.SignatureCode = 2 AndAlso Not item.Details.Package.BootCritical Then result.Add(item)
            Next
            If result.Count > MaxBatch Then result.Clear()
            Return result.AsReadOnly()
        End Function

        Private Shared Function HasTrustedCatalog(item As DismInfCandidate) As Boolean
            Return item IsNot Nothing AndAlso item.CatalogAudit IsNot Nothing AndAlso item.CatalogAudit.Trusted AndAlso item.CatalogAudit.CatalogSha256 IsNot Nothing AndAlso item.CatalogAudit.CatalogSha256.Length = 64 AndAlso item.CatalogAudit.CatalogSha256.All(Function(c) Uri.IsHexDigit(c))
        End Function

        Private Shared Function HasReviewedPackage(item As DismInfCandidate) As Boolean
            Return HasTrustedCatalog(item) AndAlso item.PackageAudit IsNot Nothing AndAlso item.PackageAudit.MatchesIdentity(Path.GetFileName(item.InfPath), item.Fingerprint, item.CatalogAudit.CatalogSha256)
        End Function

        Public Shared Sub ValidateSelection(scan As DismInfScanResult, selected As IReadOnlyList(Of DismInfCandidate))
            If scan Is Nothing Then Throw New InvalidOperationException("Scan the driver folder first.")
            ' ForceUnsigned=False does not enforce signing on x86 images.
            ' Keep x86 inventory available, but block writes until independent
            ' package signature verification has been implemented.
            If scan.Architecture <> 9UI AndAlso scan.Architecture <> 12UI Then Throw New NotSupportedException("Driver staging currently requires an x64 or ARM64 target image.")
            If selected Is Nothing OrElse selected.Count = 0 OrElse selected.Count > MaxBatch Then Throw New ArgumentException("Select 1 to " & MaxBatch & " eligible driver packages.")
            Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim paths As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each item In selected
                If item Is Nothing OrElse Not scan.Candidates.Contains(item) OrElse item.Decision Is Nothing OrElse Not item.Decision.Eligible OrElse item.Details Is Nothing OrElse item.Details.Package Is Nothing Then Throw New InvalidOperationException("Selection contains an unverified candidate. Rescan first.")
                Dim p = item.Details.Package
                If p.InBox OrElse p.SignatureCode <> 2 OrElse Not HasReviewedPackage(item) OrElse String.IsNullOrWhiteSpace(item.Fingerprint) OrElse Not names.Add(Path.GetFileName(p.OriginalFile)) OrElse Not paths.Add(item.InfPath) Then Throw New InvalidOperationException("Untrusted, incomplete package audit, unsigned, duplicate or ambiguous INF selection. Choose one verified package per original INF name.")
            Next
        End Sub

        Public Shared Function SameDetails(a As DismInfDetails, b As DismInfDetails, architecture As UInteger) As Boolean
            If a Is Nothing OrElse b Is Nothing OrElse a.Package Is Nothing OrElse b.Package Is Nothing Then Return False
            Dim left = a.Package
            Dim right = b.Package
            Return DismDriverComparison.SameOriginal(left, right) AndAlso DismDriverComparison.SameText(left.Provider, right.Provider) AndAlso DismDriverComparison.SameText(left.ClassName, right.ClassName) AndAlso DismDriverComparison.SameText(a.ClassGuid, b.ClassGuid) AndAlso DismDriverComparison.SameText(left.Version, right.Version) AndAlso DismDriverComparison.SameText(left.DriverDate, right.DriverDate) AndAlso Not right.InBox AndAlso right.SignatureCode = 2 AndAlso a.Ids(architecture).Count > 0 AndAlso a.Ids(architecture).SetEquals(b.Ids(architecture))
        End Function
    End Class

    Partial Friend NotInheritable Class DismNativeInventory
        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismAddDriver(session As UInteger, driverPath As String, forceUnsigned As Integer) As Integer
        End Function

        Private Shared Function ResolveStagePath(scan As DismInfScanResult, item As DismInfCandidate, mount As DismMountRecord) As String
            Dim root = Path.GetFullPath(scan.Folder)
            Dim source = Path.GetFullPath(item.InfPath)
            Dim relative = Path.GetRelativePath(root, source)
            If Path.IsPathRooted(relative) OrElse relative = ".." OrElse relative.StartsWith(".." & Path.DirectorySeparatorChar, StringComparison.Ordinal) OrElse relative = "." OrElse Not String.Equals(Path.GetExtension(source), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("The INF is outside the reviewed driver folder.")
            If Overlaps(root, mount.MountPath) OrElse Overlaps(source, mount.MountPath) Then Throw New IOException("Driver source overlaps the mounted image.")
            RejectReparseAncestors(New FileInfo(source).Directory)
            If (File.GetAttributes(source) And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("The INF is a reparse point.")
            Return source
        End Function

        Private Shared Function OpenReviewedPackage(item As DismInfCandidate, source As String, cancellation As CancellationToken) As DismPackageAuditLease
            Dim lease = DismDriverPackageAudit.OpenAudit(source, item.Details.Package.Catalog, cancellation)
            Try
                item.PackageAudit.RequireUnchanged(lease.Result)
                lease.CheckFileSet(cancellation)
                Return lease
            Catch
                lease.Dispose()
                Throw
            End Try
        End Function

        Private Shared Function ValidateStageCandidate(session As UInteger, scan As DismInfScanResult, item As DismInfCandidate, source As String, guard As FileStream, installed As IReadOnlyList(Of DismDriverRecord), cancellation As CancellationToken, targetInfFolder As String) As DismInfDetails
            cancellation.ThrowIfCancellationRequested()
            guard.Position = 0
            If Not String.Equals(Convert.ToHexString(SHA256.HashData(guard)), item.Fingerprint, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("INF changed after scanning. Rescan the source folder.")
            If item.DependencyAudit Is Nothing Then Throw New IOException("Dependency review is missing. Rescan.")
            item.DependencyAudit.RequireSameTarget(DismInfDependencyAudit.Inspect(source, scan.Architecture, item.PackageAudit, cancellation, targetInfFolder))
            Dim actual = ReadInfDetails(session, source)
            If Not DismDriverStagePolicy.SameDetails(item.Details, actual, scan.Architecture) Then Throw New IOException("Driver identity or signature status changed. Rescan the source folder.")
            If actual.Package.BootCritical <> item.Details.Package.BootCritical OrElse Not String.Equals(DismCatalogTrust.ResolveCatalog(source, actual.Package.Catalog), DismCatalogTrust.ResolveCatalog(source, item.Details.Package.Catalog), StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Catalog identity or boot-critical state changed. Rescan.")
            Dim audit = DismCatalogTrust.AuditInf(source, actual.Package.Catalog)
            If Not audit.Trusted OrElse Not String.Equals(audit.CatalogSha256, item.CatalogAudit.CatalogSha256, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("INF/CAT trust or catalog fingerprint changed. Rescan. " & audit.Detail)
            Dim related As New List(Of DismInfDetails)()
            For Each existing In installed
                cancellation.ThrowIfCancellationRequested()
                If String.IsNullOrWhiteSpace(existing.OriginalFile) Then Throw New InvalidDataException("Installed INF identity is incomplete.")
                If DismDriverComparison.SameOriginal(actual.Package, existing) Then
                    Dim detail = ReadInfDetails(session, existing.PublishedName)
                    If Not DismDriverComparison.SameOriginal(existing, detail.Package) OrElse Not DismDriverComparison.SameText(existing.Version, detail.Package.Version) Then Throw New InvalidDataException("Installed driver metadata changed.")
                    related.Add(detail)
                End If
            Next
            Dim decision = DismDriverComparison.Evaluate(actual, scan.Architecture, related.AsReadOnly())
            If Not decision.Eligible OrElse Not String.Equals(decision.Status, item.Decision.Status, StringComparison.Ordinal) Then Throw New IOException("Candidate is no longer eligible: " & decision.Status & ". Rescan first.")
            Return actual
        End Function

        Private Shared Function OpenStageProjection(lease As DismPackageAuditLease, scan As DismInfScanResult, mount As DismMountRecord, cancellation As CancellationToken) As DismPackageProjection
            If Not lease.Result.UsesProjection Then Return Nothing
            Dim destination = LocalPath(Path.Combine(Path.GetTempPath(), "DISM-GUI-Driver-" & Guid.NewGuid().ToString("N")))
            If Overlaps(destination, scan.Folder) OrElse Overlaps(destination, mount.MountPath) OrElse Overlaps(destination, mount.ImagePath) Then Throw New IOException("Isolation directory overlaps source or mounted image.")
            RejectReparseAncestors(New DirectoryInfo(Path.GetDirectoryName(destination)))
            Return lease.CreateProjection(destination, cancellation)
        End Function

        Private Shared Function VerifyStagedDriver(session As UInteger, actual As DismInfDetails, architecture As UInteger, before As IReadOnlyList(Of DismDriverRecord)) As String
            Dim previous As New HashSet(Of String)(before.Select(Function(item) item.PublishedName), StringComparer.OrdinalIgnoreCase)
            Dim after = LoadDriverPackages(session)
            Dim newPackages = after.Where(Function(item) Not item.InBox AndAlso Not previous.Contains(item.PublishedName)).ToArray()
            If newPackages.Length <> 1 Then Throw New IOException("Expected exactly one new third-party package; found " & newPackages.Length & ". Review the mount before committing.")
            Dim afterNames As New HashSet(Of String)(after.Select(Function(item) item.PublishedName), StringComparer.OrdinalIgnoreCase)
            If before.Any(Function(item) Not item.InBox AndAlso Not afterNames.Contains(item.PublishedName)) Then Throw New IOException("A previously installed third-party package disappeared. Review the mount before committing.")
            Dim matching As New List(Of String)()
            For Each item In newPackages
                If Not DismDriverComparison.SameOriginal(item, actual.Package) OrElse Not DismDriverComparison.SameText(item.Version, actual.Package.Version) Then Continue For
                Dim detail = ReadInfDetails(session, item.PublishedName)
                If DismDriverStagePolicy.SameDetails(actual, detail, architecture) Then matching.Add(item.PublishedName)
            Next
            If matching.Count <> 1 Then Throw New IOException("DISM completed but a unique newly published package could not be confirmed. Review mounted driver inventory before committing.")
            Return matching(0)
        End Function

        Public Shared Function StageSelectedDrivers(expected As DismMountRecord, scan As DismInfScanResult, selected As IReadOnlyList(Of DismInfCandidate), cancellation As CancellationToken, Optional progress As IProgress(Of String) = Nothing) As DismDriverStageResult
            RequireAdministrator()
            DismDriverStagePolicy.ValidateSelection(scan, selected)
            cancellation.ThrowIfCancellationRequested()
            Return WithLifecycle(Function()
                                     Dim current = MatchMount(LoadMountRecords(), expected)
                                     If current.Mode <> 0 OrElse current.Status <> 0 Then Throw New IOException("Driver integration requires a healthy read/write mount.")
                                     If ReadTargetArchitecture(current) <> scan.Architecture Then Throw New IOException("Target image architecture changed. Rescan.")
                                     Dim target = LocalPath(current.MountPath)
                                     Dim targetInfFolder = Path.Combine(target, "Windows", "INF")
                                     Dim session As UInteger
                                     Check(DismOpenSession(target, Nothing, Nothing, session), "DismOpenSession (driver staging)")
                                     Dim rows As New List(Of DismDriverStageRow)()
                                     Dim warning As String = ""
                                     Try
                                         ' Validate the entire selection before the first write.
                                         Dim initial = LoadDriverPackages(session)
                                         For Each item In selected
                                             cancellation.ThrowIfCancellationRequested()
                                             Dim source = ResolveStagePath(scan, item, current)
                                             Using lease = OpenReviewedPackage(item, source, cancellation), guard As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                                                 ValidateStageCandidate(session, scan, item, source, guard, initial, cancellation, targetInfFolder)
                                                 lease.CheckFileSet(cancellation)
                                             End Using
                                         Next
                                         For Each item In selected
                                             If cancellation.IsCancellationRequested Then Exit For
                                             If progress IsNot Nothing Then progress.Report((rows.Count + 1).ToString(CultureInfo.InvariantCulture) & "/" & selected.Count & "  " & Path.GetFileName(item.InfPath))
                                             Dim attempted As Boolean = False
                                             Try
                                                 MatchMount(LoadMountRecords(), current)
                                                 Dim source = ResolveStagePath(scan, item, current)
                                                 Dim installed = LoadDriverPackages(session)
                                                 Dim published As String = ""
                                                 Using lease = OpenReviewedPackage(item, source, cancellation), guard As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                                                     Dim actual = ValidateStageCandidate(session, scan, item, source, guard, installed, cancellation, targetInfFolder)
                                                     Using isolated = OpenStageProjection(lease, scan, current, cancellation)
                                                         Dim stageSource = If(isolated Is Nothing, source, isolated.InfPath)
                                                         If isolated IsNot Nothing Then
                                                             item.DependencyAudit.RequireSameTarget(DismInfDependencyAudit.Inspect(stageSource, scan.Architecture, item.PackageAudit, cancellation, targetInfFolder))
                                                             Dim copyDetails = ReadInfDetails(session, stageSource)
                                                             If Not DismDriverStagePolicy.SameDetails(actual, copyDetails, scan.Architecture) OrElse actual.Package.BootCritical <> copyDetails.Package.BootCritical OrElse Not EqualPath(DismCatalogTrust.ResolveCatalog(stageSource, copyDetails.Package.Catalog), isolated.CatalogPath) Then Throw New IOException("Isolated INF metadata or CAT identity changed.")
                                                             isolated.CheckFileSet(cancellation)
                                                         End If
                                                         lease.CheckFileSet(cancellation)
                                                         cancellation.ThrowIfCancellationRequested()
                                                         attempted = True
                                                         Dim hr = DismAddDriver(session, stageSource, 0)
                                                         Check(hr, "DismAddDriver")
                                                         If hr <> 0 Then Throw New IOException("Unexpected DISM result 0x" & hr.ToString("X8", CultureInfo.InvariantCulture) & ". Inspect the mounted image.")
                                                         published = VerifyStagedDriver(session, actual, scan.Architecture, installed)
                                                         MatchMount(LoadMountRecords(), current)
                                                         lease.CheckFileSet(CancellationToken.None)
                                                         If isolated IsNot Nothing Then isolated.CheckFileSet(CancellationToken.None)
                                                     End Using
                                                 End Using
                                                 rows.Add(New DismDriverStageRow(item.InfPath, published, "Staged", "New package confirmed in mounted inventory; not committed."))
                                             Catch ex As OperationCanceledException When Not attempted
                                                 Exit For
                                             Catch ex As Exception
                                                 rows.Add(New DismDriverStageRow(item.InfPath, "", If(attempted, "Not verified", "Blocked"), ex.Message))
                                                 ' Do not continue after an uncertain write or stale selection.
                                                 Exit For
                                             End Try
                                         Next
                                     Finally
                                         Dim hr = DismCloseSession(session)
                                         If hr < 0 Then warning = "DismCloseSession failed: 0x" & hr.ToString("X8", CultureInfo.InvariantCulture) & ". Refresh mount state before continuing."
                                     End Try
                                     For i As Integer = rows.Count To selected.Count - 1
                                         rows.Add(New DismDriverStageRow(selected(i).InfPath, "", "Not attempted", If(cancellation.IsCancellationRequested, "Cancelled between packages.", "Stopped after a blocked or unverified package.")))
                                     Next
                                     Return New DismDriverStageResult(rows.AsReadOnly(), selected.Count, warning)
                                 End Function)
        End Function
    End Class
End Namespace
