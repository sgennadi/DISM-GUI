Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Security.AccessControl
Imports System.Security.Cryptography
Imports System.Security.Principal
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class DismCopyInfNode
        Public ReadOnly Property RelativeInf As String
        Public ReadOnly Property CatalogName As String
        Public ReadOnly Property InfSha256 As String
        Public ReadOnly Property Details As DismInfDetails
        Public ReadOnly Property PackageAudit As DismPackageAuditResult
        Public ReadOnly Property Dependencies As DismInfDependencyResult
        Public Sub New(relativeInf As String, catalogName As String, infHash As String, details As DismInfDetails, packageAudit As DismPackageAuditResult, dependencies As DismInfDependencyResult)
            Me.RelativeInf = relativeInf
            Me.CatalogName = catalogName
            InfSha256 = infHash
            Me.Details = details
            Me.PackageAudit = packageAudit
            Me.Dependencies = dependencies
        End Sub
    End Class

    Friend NotInheritable Class DismCopyInfGraph
        Public ReadOnly Property Nodes As IReadOnlyList(Of DismCopyInfNode)
        Private Sub New(nodes As IReadOnlyList(Of DismCopyInfNode))
            Me.Nodes = nodes
        End Sub

        ' Relative paths may point only to the same or a descendant directory.
        ' Peer references can legitimately form cycles; each path is visited once.
        Friend Shared Function Walk(rootInf As String, getReferences As Func(Of String, IReadOnlyList(Of String)), cancellation As CancellationToken) As IReadOnlyList(Of String)
            Dim root = Path.GetDirectoryName(Path.GetFullPath(rootInf))
            Dim pending As New Queue(Of String)()
            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim ordered As New List(Of String)()
            pending.Enqueue(Path.GetFullPath(rootInf))
            While pending.Count > 0
                cancellation.ThrowIfCancellationRequested()
                Dim full = pending.Dequeue()
                If Not seen.Add(full) Then Continue While
                If seen.Count > 32 Then Throw New IOException("CopyINF graph exceeds 32 packages.")
                ordered.Add(full)
                For Each reference In getReferences(full)
                    Dim folder = Path.GetDirectoryName(full)
                    Dim child = Path.GetFullPath(Path.Combine(folder, reference))
                    If Path.IsPathRooted(reference) OrElse reference.Contains(":"c) OrElse reference.Split("\"c, "/"c).Any(Function(part) part.Length = 0 OrElse part = "." OrElse part = "..") OrElse Not child.StartsWith(folder & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) OrElse Not child.StartsWith(root & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) OrElse Not String.Equals(Path.GetExtension(child), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("CopyINF path escapes the package: " & reference)
                    If Not seen.Contains(child) Then pending.Enqueue(child)
                    If pending.Count > 4096 Then Throw New IOException("CopyINF graph queue limit exceeded.")
                Next
            End While
            Return ordered.AsReadOnly()
        End Function

        ' The caller holds the root package lease throughout. It locks all
        ' source files in the root subtree, including every linked package.
        Friend Shared Function Build(rootInf As String, rootDetails As DismInfDetails, rootLease As DismPackageAuditLease, rootDependencies As DismInfDependencyResult, architecture As UInteger, targetInfFolder As String, readDetails As Func(Of String, DismInfDetails), cancellation As CancellationToken) As DismCopyInfGraph
            If rootDependencies Is Nothing Then Throw New IOException("Missing root dependency audit.")
            rootDependencies.RequireValid(True)
            If rootLease Is Nothing Then Throw New ArgumentNullException(NameOf(rootLease))
            rootLease.CheckFileSet(cancellation)
            Dim root = Path.GetDirectoryName(Path.GetFullPath(rootInf))
            Dim rootPath = Path.GetFullPath(rootInf)
            Dim nodes As New List(Of DismCopyInfNode)()
            Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Walk(rootPath, Function(full)
                               cancellation.ThrowIfCancellationRequested()
                               DismCatalogTrust.RejectLinks(full)
                               Dim details = If(String.Equals(full, rootPath, StringComparison.OrdinalIgnoreCase), rootDetails, readDetails(full))
                               If details Is Nothing OrElse details.Package Is Nothing OrElse Not String.Equals(Path.GetFileName(details.Package.OriginalFile), Path.GetFileName(full), StringComparison.OrdinalIgnoreCase) OrElse Not names.Add(Path.GetFileName(full)) Then Throw New IOException("Ambiguous CopyINF package identity: " & full)
                               Dim eligibility = DismDriverComparison.Evaluate(details, architecture, Array.Empty(Of DismInfDetails)())
                               If Not eligibility.Eligible Then Throw New IOException("CopyINF package not eligible: " & Path.GetFileName(full) & ": " & eligibility.Reason)
                               Dim catalog = DismCatalogTrust.ResolveCatalog(full, details.Package.Catalog)
                               Dim packageAudit As DismPackageAuditResult
                               Dim dependencies As DismInfDependencyResult
                               If String.Equals(full, rootPath, StringComparison.OrdinalIgnoreCase) Then
                                   packageAudit = rootLease.Result
                                   dependencies = rootDependencies
                               Else
                                   packageAudit = rootLease.AuditDescendant(full, catalog, cancellation)
                                   dependencies = DismInfDependencyAudit.Inspect(full, architecture, packageAudit, cancellation, targetInfFolder)
                               End If
                               Dim infRow = packageAudit.Rows.SingleOrDefault(Function(row) String.Equals(row.RelativePath, Path.GetFileName(full), StringComparison.OrdinalIgnoreCase))
                               If infRow Is Nothing OrElse Not packageAudit.MatchesIdentity(Path.GetFileName(full), infRow.Sha256, packageAudit.CatalogSha256) Then Throw New IOException("CopyINF package is not independently trusted: " & Path.GetFileName(full))
                               dependencies.RequireValid(True)
                               nodes.Add(New DismCopyInfNode(Path.GetRelativePath(root, full), Path.GetFileName(catalog), infRow.Sha256, details, packageAudit, dependencies))
                               Return dependencies.CopyInfReferences
                           End Function, cancellation)
            rootLease.CheckFileSet(cancellation)
            Return New DismCopyInfGraph(nodes.AsReadOnly())
        End Function

        Friend Sub RequireUnchanged(current As DismCopyInfGraph, architecture As UInteger, Optional projected As Boolean = False)
            If current Is Nothing OrElse current.Nodes.Count <> Nodes.Count Then Throw New IOException("CopyINF package graph changed. Rescan.")
            For i As Integer = 0 To Nodes.Count - 1
                Dim prior = Nodes(i)
                Dim actual = current.Nodes(i)
                If Not String.Equals(prior.RelativeInf, actual.RelativeInf, StringComparison.OrdinalIgnoreCase) OrElse Not String.Equals(prior.CatalogName, actual.CatalogName, StringComparison.OrdinalIgnoreCase) OrElse Not String.Equals(prior.InfSha256, actual.InfSha256, StringComparison.OrdinalIgnoreCase) OrElse Not DismDriverStagePolicy.SameDetails(prior.Details, actual.Details, architecture) OrElse prior.Details.Package.BootCritical <> actual.Details.Package.BootCritical Then Throw New IOException("CopyINF package identity changed: " & prior.RelativeInf)
                prior.Dependencies.RequireSameTarget(actual.Dependencies, True)
                If projected Then
                    prior.PackageAudit.RequireTrustedSubset(actual.PackageAudit)
                Else
                    prior.PackageAudit.RequireUnchanged(actual.PackageAudit)
                End If
            Next
        End Sub

        Friend Function FilePlan() As IReadOnlyDictionary(Of String, String)
            Dim result As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
            For Each node In Nodes
                Dim folder = Path.GetDirectoryName(node.RelativeInf)
                AddFile(result, Path.Combine(folder, node.CatalogName), node.PackageAudit.CatalogSha256)
                For Each row In node.PackageAudit.Rows.Where(Function(item) item.Trusted)
                    AddFile(result, Path.Combine(folder, row.RelativePath), row.Sha256)
                Next
            Next
            If result.Count > 2048 Then Throw New IOException("CopyINF projection file limit exceeded.")
            Return New System.Collections.ObjectModel.ReadOnlyDictionary(Of String, String)(result)
        End Function

        Private Shared Sub AddFile(files As Dictionary(Of String, String), relative As String, digest As String)
            Dim previous As String = Nothing
            If files.TryGetValue(relative, previous) Then
                If Not String.Equals(previous, digest, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("CopyINF packages disagree about shared file: " & relative)
            Else
                files.Add(relative, digest)
            End If
        End Sub
    End Class

    Friend NotInheritable Class DismCopyInfProjection
        Implements IDisposable
        Private ReadOnly root As String
        Private ReadOnly guards As New List(Of FileStream)()
        Private ReadOnly expectedFiles As IReadOnlyDictionary(Of String, String)
        Private closed As Boolean
        Public ReadOnly Property InfPath As String

        Private Sub New(root As String, infPath As String, expectedFiles As IReadOnlyDictionary(Of String, String))
            Me.root = root
            Me.InfPath = infPath
            Me.expectedFiles = expectedFiles
        End Sub

        Friend Shared Function Create(sourceInf As String, destination As String, graph As DismCopyInfGraph, cancellation As CancellationToken) As DismCopyInfProjection
            Dim sourceRoot = Path.GetDirectoryName(Path.GetFullPath(sourceInf))
            Dim target = Path.GetFullPath(destination)
            Dim files = graph.FilePlan()
            If Directory.Exists(target) OrElse File.Exists(target) Then Throw New IOException("CopyINF isolation directory already exists.")
            Dim security As New DirectorySecurity()
            security.SetAccessRuleProtection(True, False)
            Using identity = WindowsIdentity.GetCurrent()
                For Each sid In New SecurityIdentifier() {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
                    security.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
                Next
            End Using
            FileSystemAclExtensions.CreateDirectory(security, target)
            Dim projection As New DismCopyInfProjection(target, Path.Combine(target, Path.GetFileName(sourceInf)), files)
            Dim success As Boolean = False
            Try
                For Each pair In files
                    cancellation.ThrowIfCancellationRequested()
                    Dim original = Path.GetFullPath(Path.Combine(sourceRoot, pair.Key))
                    Dim output = Path.GetFullPath(Path.Combine(target, pair.Key))
                    If Not original.StartsWith(sourceRoot & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) OrElse Not output.StartsWith(target & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Invalid CopyINF projection path.")
                    DismCatalogTrust.RejectLinks(original)
                    Directory.CreateDirectory(Path.GetDirectoryName(output))
                    Using input As New FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read), writer As New FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        Dim buffer(1048575) As Byte
                        Do
                            cancellation.ThrowIfCancellationRequested()
                            Dim count = input.Read(buffer, 0, buffer.Length)
                            If count = 0 Then Exit Do
                            writer.Write(buffer, 0, count)
                        Loop
                    End Using
                    Dim guard As New FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read)
                    projection.guards.Add(guard)
                    If Not String.Equals(DismDriverPackageAudit.HashLocked(guard, cancellation), pair.Value, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("CopyINF projection fingerprint mismatch: " & pair.Key)
                Next
                projection.CheckFileSet(cancellation)
                success = True
                Return projection
            Finally
                If Not success Then projection.Dispose()
            End Try
        End Function

        Public Sub CheckFileSet(cancellation As CancellationToken)
            If closed Then Throw New ObjectDisposedException(NameOf(DismCopyInfProjection))
            Dim paths = DismDriverPackageAudit.CollectFiles(root, cancellation).Select(Function(full) Path.GetRelativePath(root, full)).ToArray()
            If paths.Length <> expectedFiles.Count OrElse paths.Any(Function(relative) Not expectedFiles.ContainsKey(relative)) Then Throw New IOException("CopyINF projection file set changed.")
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            For i As Integer = guards.Count - 1 To 0 Step -1
                guards(i).Dispose()
            Next
            guards.Clear()
            DismPackageProjection.RemoveDirectory(root)
        End Sub
    End Class
End Namespace
