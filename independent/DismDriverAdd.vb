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
            Dim items = Recommendations(scan)
            If items.Count > MaxBatch Then Return Array.Empty(Of DismInfCandidate)()
            Return items
        End Function

        ' Resolve duplicates, boot-critical members and overlapping graphs on
        ' the complete scan before allowing a filter to narrow the selection.
        ' Never make an ambiguous family look unique by hiding another row.
        Friend Shared Function NewInView(scan As DismInfScanResult, visible As ISet(Of DismInfCandidate)) As IReadOnlyList(Of DismInfCandidate)
            If visible Is Nothing Then Throw New ArgumentNullException(NameOf(visible))
            Dim matches = Recommendations(scan).Where(Function(item) item.Decision.Status = "New INF family" AndAlso visible.Contains(item)).ToArray()
            If matches.Length > MaxBatch Then Throw New InvalidOperationException("More than " & MaxBatch & " new packages match. Narrow the search before selecting them.")
            If matches.Length > 0 Then ValidateSelection(scan, matches)
            Return Array.AsReadOnly(matches)
        End Function

        Private Shared Function Recommendations(scan As DismInfScanResult) As IReadOnlyList(Of DismInfCandidate)
            Dim result As New List(Of DismInfCandidate)()
            If scan Is Nothing OrElse (scan.Architecture <> 9UI AndAlso scan.Architecture <> 12UI) Then Return result.AsReadOnly()
            ' Ambiguous source families are never selected automatically.
            Dim groups = scan.Candidates.Where(Function(item) item.Details IsNot Nothing AndAlso item.Details.Package IsNot Nothing).GroupBy(Function(item) Path.GetFileName(item.Details.Package.OriginalFile), StringComparer.OrdinalIgnoreCase)
            For Each group In groups
                If group.Count() <> 1 Then Continue For
                Dim item = group.First()
                If item.Decision.Eligible AndAlso HasReviewedPackage(item) AndAlso item.Details.Package.SignatureCode = 2 AndAlso Not item.Details.Package.BootCritical Then result.Add(item)
            Next
            Dim unique As New List(Of DismInfCandidate)()
            Dim used As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each item In result.OrderByDescending(Function(candidate) If(candidate.CopyInfGraph Is Nothing, 1, candidate.CopyInfGraph.Nodes.Count)).ThenBy(Function(candidate) candidate.InfPath, StringComparer.OrdinalIgnoreCase)
                If item.CopyInfGraph IsNot Nothing AndAlso item.CopyInfGraph.Nodes.Any(Function(node) node.Details.Package.BootCritical) Then Continue For
                Dim familyNames = SelectionNames(item)
                If familyNames.Any(Function(name) used.Contains(name)) Then Continue For
                unique.Add(item)
                used.UnionWith(familyNames)
            Next
            Return unique.AsReadOnly()
        End Function

        Private Shared Function SelectionNames(item As DismInfCandidate) As String()
            If item.CopyInfGraph Is Nothing Then Return New String() {Path.GetFileName(item.Details.Package.OriginalFile)}
            Return item.CopyInfGraph.Nodes.Select(Function(node) Path.GetFileName(node.Details.Package.OriginalFile)).ToArray()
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
                If item Is Nothing OrElse Not scan.ContainsCandidate(item) OrElse item.Decision Is Nothing OrElse Not item.Decision.Eligible OrElse item.Details Is Nothing OrElse item.Details.Package Is Nothing Then Throw New InvalidOperationException("Selection contains an unverified candidate. Rescan first.")
                Dim p = item.Details.Package
                If p.InBox OrElse p.SignatureCode <> 2 OrElse Not HasReviewedPackage(item) OrElse String.IsNullOrWhiteSpace(item.Fingerprint) OrElse Not paths.Add(item.InfPath) Then Throw New InvalidOperationException("Untrusted, incomplete package audit, unsigned, duplicate or ambiguous INF selection.")
                For Each name In SelectionNames(item)
                    If Not names.Add(name) Then Throw New InvalidOperationException("Overlapping CopyINF or duplicate package selection. Select the parent package only: " & name)
                Next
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
            item.DependencyAudit.RequireSameTarget(DismInfDependencyAudit.Inspect(source, scan.Architecture, item.PackageAudit, cancellation, targetInfFolder), item.CopyInfGraph IsNot Nothing)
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

        Private Shared Function FindExactCopyNode(session As UInteger, node As DismCopyInfNode, architecture As UInteger, packages As IReadOnlyList(Of DismDriverRecord), targetInfFolder As String) As DismDriverRecord
            Dim matches As New List(Of DismDriverRecord)()
            For Each candidate In packages
                If candidate.InBox OrElse Not DismDriverComparison.SameOriginal(node.Details.Package, candidate) OrElse Not DismDriverComparison.SameText(node.Details.Package.Version, candidate.Version) Then Continue For
                Dim detail = ReadInfDetails(session, candidate.PublishedName)
                If Not DismDriverStagePolicy.SameDetails(node.Details, detail, architecture) Then Continue For
                Dim tag As UInteger
                If String.Equals(HashPublishedInf(targetInfFolder, candidate.PublishedName, tag), node.InfSha256, StringComparison.OrdinalIgnoreCase) Then matches.Add(candidate)
            Next
            If matches.Count > 1 Then Throw New IOException("Ambiguous installed CopyINF package: " & node.RelativeInf)
            Return If(matches.Count = 1, matches(0), Nothing)
        End Function

        Private Shared Sub ValidateCopyGraphInventory(session As UInteger, graph As DismCopyInfGraph, architecture As UInteger, inventory As IReadOnlyList(Of DismDriverRecord), targetInfFolder As String, cancellation As CancellationToken)
            For Each node In graph.Nodes.Skip(1)
                cancellation.ThrowIfCancellationRequested()
                Dim related = inventory.Where(Function(item) DismDriverComparison.SameOriginal(node.Details.Package, item)).Select(Function(item) ReadInfDetails(session, item.PublishedName)).ToArray()
                Dim decision = DismDriverComparison.Evaluate(node.Details, architecture, related)
                If Not decision.Eligible Then
                    If decision.Status <> "Same date/version" OrElse FindExactCopyNode(session, node, architecture, inventory, targetInfFolder) Is Nothing Then Throw New IOException("CopyINF dependency requires review: " & node.RelativeInf & ": " & decision.Reason)
                End If
            Next
        End Sub

        Private Shared Function ReadReviewedCopyGraph(session As UInteger, item As DismInfCandidate, source As String, lease As DismPackageAuditLease, actual As DismInfDetails, architecture As UInteger, targetInfFolder As String, inventory As IReadOnlyList(Of DismDriverRecord), cancellation As CancellationToken) As DismCopyInfGraph
            Dim dependencies = DismInfDependencyAudit.Inspect(source, architecture, lease.Result, cancellation, targetInfFolder)
            item.DependencyAudit.RequireSameTarget(dependencies, True)
            Dim graph = DismCopyInfGraph.Build(source, actual, lease, dependencies, architecture, targetInfFolder, Function(path) ReadInfDetails(session, path), cancellation)
            item.CopyInfGraph.RequireUnchanged(graph, architecture)
            ValidateCopyGraphInventory(session, graph, architecture, inventory, targetInfFolder, cancellation)
            lease.CheckFileSet(cancellation)
            Return graph
        End Function

        Private Shared Function VerifyStagedCopyGraph(session As UInteger, graph As DismCopyInfGraph, architecture As UInteger, before As IReadOnlyList(Of DismDriverRecord), targetInfFolder As String, mount As DismMountRecord, ByRef verifiedFiles As Integer) As String
            Dim previous As New HashSet(Of String)(before.Select(Function(item) item.PublishedName), StringComparer.OrdinalIgnoreCase)
            Dim after = LoadDriverPackages(session)
            Dim afterNames As New HashSet(Of String)(after.Select(Function(item) item.PublishedName), StringComparer.OrdinalIgnoreCase)
            If before.Any(Function(item) Not item.InBox AndAlso Not afterNames.Contains(item.PublishedName)) Then Throw New IOException("An existing third-party package disappeared.")
            Dim confirmed As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim primary As String = ""
            For i As Integer = 0 To graph.Nodes.Count - 1
                Dim node = graph.Nodes(i)
                Dim match = FindExactCopyNode(session, node, architecture, after, targetInfFolder)
                If match Is Nothing OrElse Not confirmed.Add(match.PublishedName) Then Throw New IOException("CopyINF package was not confirmed in mounted inventory: " & node.RelativeInf)
                ' Once DISM has attempted a write, finish verification even
                ' if the user requests cancellation between packages.
                Dim members = VerifyStorePackage(mount, node.Details, node.PackageAudit, node.Dependencies, node.InfSha256, CancellationToken.None)
                verifiedFiles += members.Count
                If i = 0 Then
                    If previous.Contains(match.PublishedName) Then Throw New IOException("Primary CopyINF package was not newly published.")
                    primary = match.PublishedName
                End If
            Next
            If after.Any(Function(item) Not item.InBox AndAlso Not previous.Contains(item.PublishedName) AndAlso Not confirmed.Contains(item.PublishedName)) Then Throw New IOException("DISM added an unexpected package outside the reviewed CopyINF graph.")
            Return primary
        End Function

        Private Shared Function VerifyStagedDriver(session As UInteger, actual As DismInfDetails, architecture As UInteger, before As IReadOnlyList(Of DismDriverRecord), targetInfFolder As String, expectedHash As String) As String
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
                If DismDriverStagePolicy.SameDetails(actual, detail, architecture) Then
                    Dim tag As UInteger
                    If String.Equals(HashPublishedInf(targetInfFolder, item.PublishedName, tag), expectedHash, StringComparison.OrdinalIgnoreCase) Then matching.Add(item.PublishedName)
                End If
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
                                                 Dim actual = ValidateStageCandidate(session, scan, item, source, guard, initial, cancellation, targetInfFolder)
                                                 If item.CopyInfGraph IsNot Nothing Then ReadReviewedCopyGraph(session, item, source, lease, actual, scan.Architecture, targetInfFolder, initial, cancellation)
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
                                                 Dim verifiedFiles As Integer = 0
                                                 Using lease = OpenReviewedPackage(item, source, cancellation), guard As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                                                     Dim actual = ValidateStageCandidate(session, scan, item, source, guard, installed, cancellation, targetInfFolder)
                                                     If item.CopyInfGraph IsNot Nothing Then
                                                         Dim graph = ReadReviewedCopyGraph(session, item, source, lease, actual, scan.Architecture, targetInfFolder, installed, cancellation)
                                                         Dim destination = LocalPath(Path.Combine(Path.GetTempPath(), "DISM-GUI-CopyINF-" & Guid.NewGuid().ToString("N")))
                                                         If Overlaps(destination, scan.Folder) OrElse Overlaps(destination, current.MountPath) OrElse Overlaps(destination, current.ImagePath) Then Throw New IOException("CopyINF isolation overlaps source or image.")
                                                         RejectReparseAncestors(New DirectoryInfo(Path.GetDirectoryName(destination)))
                                                         Using projection = DismCopyInfProjection.Create(source, destination, graph, cancellation)
                                                             Dim copyDetails = ReadInfDetails(session, projection.InfPath)
                                                             Using copyLease = DismDriverPackageAudit.OpenAudit(projection.InfPath, copyDetails.Package.Catalog, cancellation)
                                                                 Dim copyDependencies = DismInfDependencyAudit.Inspect(projection.InfPath, scan.Architecture, copyLease.Result, cancellation, targetInfFolder)
                                                                 Dim copyGraph = DismCopyInfGraph.Build(projection.InfPath, copyDetails, copyLease, copyDependencies, scan.Architecture, targetInfFolder, Function(path) ReadInfDetails(session, path), cancellation)
                                                                 graph.RequireUnchanged(copyGraph, scan.Architecture, True)
                                                                 copyLease.CheckFileSet(cancellation)
                                                                 projection.CheckFileSet(cancellation)
                                                                 lease.CheckFileSet(cancellation)
                                                                 cancellation.ThrowIfCancellationRequested()
                                                                 attempted = True
                                                                 Dim hr = DismAddDriver(session, projection.InfPath, 0)
                                                                 Check(hr, "DismAddDriver (CopyINF)")
                                                                 If hr <> 0 Then Throw New IOException("Unexpected DISM result for CopyINF graph. Inspect the mounted image.")
                                                                 published = VerifyStagedCopyGraph(session, graph, scan.Architecture, installed, targetInfFolder, current, verifiedFiles)
                                                                 MatchMount(LoadMountRecords(), current)
                                                                 lease.CheckFileSet(CancellationToken.None)
                                                                 projection.CheckFileSet(CancellationToken.None)
                                                             End Using
                                                         End Using
                                                     Else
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
                                                         published = VerifyStagedDriver(session, actual, scan.Architecture, installed, targetInfFolder, item.Fingerprint)
                                                         verifiedFiles = VerifyStorePackage(current, actual, item.PackageAudit, item.DependencyAudit, item.Fingerprint, CancellationToken.None).Count
                                                         MatchMount(LoadMountRecords(), current)
                                                         lease.CheckFileSet(CancellationToken.None)
                                                         If isolated IsNot Nothing Then isolated.CheckFileSet(CancellationToken.None)
                                                     End Using
                                                     End If
                                                 End Using
                                                 rows.Add(New DismDriverStageRow(item.InfPath, published, "Staged", If(item.CopyInfGraph Is Nothing, "New package confirmed in mounted inventory. ", "CopyINF graph confirmed: " & item.CopyInfGraph.Nodes.Count & " packages. ") & "DriverStore verified: " & verifiedFiles.ToString(CultureInfo.InvariantCulture) & " INF/CAT/payload files; not committed."))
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
