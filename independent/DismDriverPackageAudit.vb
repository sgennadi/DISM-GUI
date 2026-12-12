Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Security.Cryptography
Imports System.Security.AccessControl
Imports System.Security.Principal
Imports System.Text
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class DismPackageAuditRow
        Public ReadOnly Property RelativePath As String
        Public ReadOnly Property Trusted As Boolean
        Public ReadOnly Property Detail As String
        Public ReadOnly Property Sha256 As String
        Public Sub New(relativePath As String, trusted As Boolean, detail As String, fingerprint As String)
            Me.RelativePath = relativePath
            Me.Trusted = trusted
            Me.Detail = detail
            Sha256 = fingerprint
        End Sub
    End Class

    Friend NotInheritable Class DismPackageAuditResult
        Public ReadOnly Property Rows As IReadOnlyList(Of DismPackageAuditRow)
        Public ReadOnly Property CatalogSha256 As String
        Public ReadOnly Property AllPresentFilesTrusted As Boolean
        Public ReadOnly Property UsesProjection As Boolean
        Public Sub New(rows As IReadOnlyList(Of DismPackageAuditRow), catalogSha256 As String, Optional usesProjection As Boolean = False)
            Me.Rows = rows
            Me.CatalogSha256 = catalogSha256
            Me.UsesProjection = usesProjection
            AllPresentFilesTrusted = rows.Count > 0 AndAlso rows.All(Function(item) item.Trusted)
        End Sub
        Public Function MatchesIdentity(infName As String, infSha256 As String, catSha256 As String) As Boolean
            If Not (AllPresentFilesTrusted OrElse UsesProjection) OrElse Not IsDigest(CatalogSha256) OrElse Not IsDigest(infSha256) OrElse Not IsDigest(catSha256) OrElse Not String.Equals(CatalogSha256, catSha256, StringComparison.OrdinalIgnoreCase) Then Return False
            Dim paths As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim found As Boolean = False
            For Each item In Rows
                If String.IsNullOrWhiteSpace(item.RelativePath) OrElse Not IsDigest(item.Sha256) OrElse Not paths.Add(item.RelativePath) Then Return False
                If String.Equals(item.RelativePath, infName, StringComparison.OrdinalIgnoreCase) Then
                    found = item.Trusted AndAlso String.Equals(item.Sha256, infSha256, StringComparison.OrdinalIgnoreCase)
                End If
            Next
            Return found
        End Function

        Private Shared Function IsDigest(value As String) As Boolean
            Return value IsNot Nothing AndAlso value.Length = 64 AndAlso value.All(Function(c) Uri.IsHexDigit(c))
        End Function

        Public Sub RequireUnchanged(current As DismPackageAuditResult)
            If Not (AllPresentFilesTrusted OrElse UsesProjection) OrElse current Is Nothing OrElse Not (current.AllPresentFilesTrusted OrElse current.UsesProjection) Then Throw New IOException("Package audit did not establish trust.")
            If UsesProjection <> current.UsesProjection Then Throw New IOException("Package layout changed. Rescan.")
            CompareRows(Rows, current)
        End Sub

        Friend Sub RequireProjection(current As DismPackageAuditResult)
            If Not UsesProjection OrElse current Is Nothing OrElse Not current.AllPresentFilesTrusted Then Throw New IOException("Isolated package contains an unverified file.")
            CompareRows(Rows.Where(Function(item) item.Trusted).ToArray(), current)
        End Sub

        Friend Sub RequireTrustedSubset(current As DismPackageAuditResult)
            If current Is Nothing Then Throw New IOException("Missing isolated package audit.")
            Dim trusted = current.Rows.Where(Function(item) item.Trusted).ToArray()
            CompareRows(Rows.Where(Function(item) item.Trusted).ToArray(), New DismPackageAuditResult(trusted, current.CatalogSha256))
        End Sub

        Private Sub CompareRows(expectedRows As IReadOnlyList(Of DismPackageAuditRow), current As DismPackageAuditResult)
            If Not String.Equals(CatalogSha256, current.CatalogSha256, StringComparison.OrdinalIgnoreCase) OrElse expectedRows.Count <> current.Rows.Count Then Throw New IOException("Audited package changed. Audit it again before staging.")
            Dim expected As New Dictionary(Of String, DismPackageAuditRow)(StringComparer.OrdinalIgnoreCase)
            For Each item In expectedRows
                If String.IsNullOrWhiteSpace(item.RelativePath) OrElse Not IsDigest(item.Sha256) OrElse Not expected.TryAdd(item.RelativePath, item) Then Throw New InvalidDataException("Invalid package audit snapshot.")
            Next
            For Each item In current.Rows
                Dim prior As DismPackageAuditRow = Nothing
                If Not expected.TryGetValue(item.RelativePath, prior) OrElse prior.Trusted <> item.Trusted OrElse Not String.Equals(prior.Sha256, item.Sha256, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Audited package member changed: " & item.RelativePath)
                expected.Remove(item.RelativePath)
            Next
            If expected.Count <> 0 Then Throw New IOException("Audited package files are missing.")
        End Sub
    End Class

    ' Retains the audit's file handles until the caller completes its operation.
    ' This prevents ordinary writes or replacements of audited files, but does
    ' not prove completeness of INF dependencies or prevent new file creation.
    Friend NotInheritable Class DismPackageAuditLease
        Implements IDisposable

        Private ReadOnly root As String
        Private ReadOnly files As String()
        Private ReadOnly guards As List(Of FileStream)
        Private ReadOnly infPath As String
        Private ReadOnly catPath As String
        Private ReadOnly fingerprints As Dictionary(Of String, String)
        Private closed As Boolean
        Public ReadOnly Property Result As DismPackageAuditResult

        Friend Sub New(root As String, files As String(), guards As List(Of FileStream), result As DismPackageAuditResult, infPath As String, catPath As String)
            Me.root = root
            Me.files = files
            Me.guards = guards
            Me.Result = result
            Me.infPath = infPath
            Me.catPath = catPath
            fingerprints = New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
            fingerprints.Add(catPath, result.CatalogSha256)
            For Each row In result.Rows
                fingerprints.Add(Path.GetFullPath(Path.Combine(root, row.RelativePath)), row.Sha256)
            Next
            If fingerprints.Count <> files.Length OrElse files.Any(Function(file) Not fingerprints.ContainsKey(file)) Then Throw New InvalidDataException("Package lease snapshot is incomplete.")
        End Sub

        Public Sub CheckFileSet(cancellation As CancellationToken)
            If closed Then Throw New ObjectDisposedException(NameOf(DismPackageAuditLease))
            If Not DismDriverPackageAudit.CollectFiles(root, cancellation).SequenceEqual(files, StringComparer.OrdinalIgnoreCase) Then Throw New IOException("Package file set changed after audit.")
        End Sub

        ' Reuse only raw SHA-256 fingerprints while the original file handles
        ' remain locked. Every child still gets independent CAT verification.
        ' No cross-scan, cross-lease or timestamp-based trust caching.
        Friend Function AuditDescendant(inf As String, catalog As String, cancellation As CancellationToken) As DismPackageAuditResult
            If closed Then Throw New ObjectDisposedException(NameOf(DismPackageAuditLease))
            cancellation.ThrowIfCancellationRequested()
            Dim source = Path.GetFullPath(inf)
            Dim childRoot = Path.GetDirectoryName(source)
            Dim prefix = Path.TrimEndingDirectorySeparator(childRoot) & Path.DirectorySeparatorChar
            Dim rootPrefix = Path.TrimEndingDirectorySeparator(root) & Path.DirectorySeparatorChar
            If Not source.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) OrElse Not fingerprints.ContainsKey(source) OrElse Not String.Equals(Path.GetExtension(source), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Child INF is outside the locked package snapshot.")
            Dim childCat = DismCatalogTrust.ResolveCatalog(source, catalog)
            If Not fingerprints.ContainsKey(childCat) Then Throw New IOException("Child CAT is missing from the locked package snapshot.")
            DismCatalogTrust.RejectLinks(source)
            DismCatalogTrust.RejectLinks(childCat)
            Dim indices = Enumerable.Range(0, files.Length).Where(Function(i) files(i).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray()
            Dim catalogIndex = Array.FindIndex(files, Function(file) String.Equals(file, childCat, StringComparison.OrdinalIgnoreCase))
            If catalogIndex < 0 OrElse Not indices.Contains(catalogIndex) Then Throw New IOException("Child CAT is outside its package directory.")
            Dim mixed = indices.Where(Function(i) String.Equals(Path.GetExtension(files(i)), ".inf", StringComparison.OrdinalIgnoreCase)).Count() > 1 OrElse indices.Where(Function(i) String.Equals(Path.GetExtension(files(i)), ".cat", StringComparison.OrdinalIgnoreCase)).Count() > 1
            Dim expectedCat = fingerprints(childCat)
            If Not String.Equals(DismDriverPackageAudit.HashLocked(guards(catalogIndex), cancellation), expectedCat, StringComparison.Ordinal) Then Throw New IOException("Child CAT fingerprint changed.")
            Dim rows As New List(Of DismPackageAuditRow)()
            For Each i In indices
                cancellation.ThrowIfCancellationRequested()
                If i = catalogIndex Then Continue For
                DismCatalogTrust.RejectLinks(files(i))
                Dim membership = DismDriverPackageAudit.VerifyLockedMember(guards(i), files(i), childCat)
                rows.Add(New DismPackageAuditRow(Path.GetRelativePath(childRoot, files(i)), membership.Trusted, membership.Detail, fingerprints(files(i))))
            Next
            cancellation.ThrowIfCancellationRequested()
            If Not String.Equals(DismDriverPackageAudit.HashLocked(guards(catalogIndex), cancellation), expectedCat, StringComparison.Ordinal) Then Throw New IOException("Child CAT changed during verification.")
            Return New DismPackageAuditResult(rows.AsReadOnly(), expectedCat, mixed)
        End Function

        ' Copy only files authenticated by the selected CAT, never use trust
        ' from a different catalog to authorize payloads for this INF.
        Friend Function CreateProjection(destination As String, cancellation As CancellationToken) As DismPackageProjection
            CheckFileSet(cancellation)
            Dim infRow = Result.Rows.SingleOrDefault(Function(item) String.Equals(item.RelativePath, Path.GetFileName(infPath), StringComparison.OrdinalIgnoreCase))
            If Not Result.UsesProjection OrElse infRow Is Nothing OrElse Not Result.MatchesIdentity(Path.GetFileName(infPath), infRow.Sha256, Result.CatalogSha256) Then Throw New IOException("Selected INF is not trusted by its catalog.")
            Dim target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination))
            Dim parent = New DirectoryInfo(Path.GetDirectoryName(target))
            Dim drive As New DriveInfo(Path.GetPathRoot(target))
            If drive.DriveType <> DriveType.Fixed OrElse target.StartsWith("\\", StringComparison.Ordinal) Then Throw New IOException("Driver isolation requires a local fixed drive.")
            Dim ancestor = parent
            While ancestor IsNot Nothing
                If (ancestor.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Reparse point in isolation path.")
                ancestor = ancestor.Parent
            End While
            If String.Equals(target, root, StringComparison.OrdinalIgnoreCase) OrElse target.StartsWith(Path.TrimEndingDirectorySeparator(root) & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) OrElse root.StartsWith(target & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Isolation directory overlaps source.")
            If Directory.Exists(target) OrElse File.Exists(target) Then Throw New IOException("Isolation directory already exists.")
            Dim security As New DirectorySecurity()
            security.SetAccessRuleProtection(True, False)
            Using identity = WindowsIdentity.GetCurrent()
                For Each sid In New SecurityIdentifier() {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
                    security.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
                Next
            End Using
            FileSystemAclExtensions.CreateDirectory(security, target)
            Dim copyLease As DismPackageAuditLease = Nothing
            Dim transferred As Boolean = False
            Try
                If (File.GetAttributes(target) And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Isolation directory is a reparse point.")
                Dim include As New HashSet(Of String)(Result.Rows.Where(Function(item) item.Trusted).Select(Function(item) item.RelativePath), StringComparer.OrdinalIgnoreCase)
                Dim buffer(1048575) As Byte
                For i As Integer = 0 To files.Length - 1
                    cancellation.ThrowIfCancellationRequested()
                    Dim relative = Path.GetRelativePath(root, files(i))
                    If Not String.Equals(files(i), catPath, StringComparison.OrdinalIgnoreCase) AndAlso Not include.Contains(relative) Then Continue For
                    Dim outputPath = Path.GetFullPath(Path.Combine(target, relative))
                    If Not outputPath.StartsWith(target & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Invalid isolated package path.")
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPath))
                    guards(i).Position = 0
                    Using output As New FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        Do
                            cancellation.ThrowIfCancellationRequested()
                            Dim count = guards(i).Read(buffer, 0, buffer.Length)
                            If count = 0 Then Exit Do
                            output.Write(buffer, 0, count)
                        Loop
                    End Using
                Next
                Dim copiedInf = Path.Combine(target, Path.GetFileName(infPath))
                Dim copiedCat = Path.Combine(target, Path.GetFileName(catPath))
                copyLease = DismDriverPackageAudit.OpenAudit(copiedInf, copiedCat, cancellation)
                Result.RequireProjection(copyLease.Result)
                CheckFileSet(cancellation)
                copyLease.CheckFileSet(cancellation)
                Dim isolated As New DismPackageProjection(target, copiedInf, copiedCat, copyLease)
                transferred = True
                Return isolated
            Finally
                If Not transferred Then
                    If copyLease IsNot Nothing Then copyLease.Dispose()
                    DismPackageProjection.RemoveDirectory(target)
                End If
            End Try
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            For i As Integer = guards.Count - 1 To 0 Step -1
                guards(i).Dispose()
            Next
            guards.Clear()
        End Sub
    End Class

    Friend NotInheritable Class DismPackageProjection
        Implements IDisposable

        Private ReadOnly root As String
        Private ReadOnly lease As DismPackageAuditLease
        Private closed As Boolean
        Public ReadOnly Property InfPath As String
        Public ReadOnly Property CatalogPath As String

        Friend Sub New(root As String, infPath As String, catalogPath As String, lease As DismPackageAuditLease)
            Me.root = root
            Me.InfPath = infPath
            Me.CatalogPath = catalogPath
            Me.lease = lease
        End Sub

        Public Sub CheckFileSet(cancellation As CancellationToken)
            lease.CheckFileSet(cancellation)
        End Sub

        Friend Shared Sub RemoveDirectory(path As String)
            If Not Directory.Exists(path) Then Return
            If (File.GetAttributes(path) And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Refusing to clean a replaced isolation directory: " & path)
            Directory.Delete(path, True)
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            lease.Dispose()
            RemoveDirectory(root)
        End Sub
    End Class

    ' Audits actual files against the selected catalog. For mixed INF/CAT
    ' layouts, only individually authenticated members enter the private copy.
    ' Does not establish completeness of INF dependencies or kernel policy.
    Friend NotInheritable Class DismDriverPackageAudit
        Private Const MaxFiles As Integer = 2048
        Private Const MaxDirectories As Integer = 4096
        Private Const MaxBytes As Long = 2147483648L

        Friend Shared Function CollectFiles(root As String, cancellation As CancellationToken) As String()
            Dim pending As New Stack(Of DirectoryInfo)()
            pending.Push(New DirectoryInfo(root))
            Dim files As New List(Of String)()
            Dim directories As Integer = 0
            Dim total As Long = 0
            While pending.Count > 0
                cancellation.ThrowIfCancellationRequested()
                Dim folder = pending.Pop()
                directories += 1
                If directories > MaxDirectories OrElse (folder.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Directory limit or reparse point in package source.")
                For Each entry In folder.EnumerateFileSystemInfos()
                    cancellation.ThrowIfCancellationRequested()
                    If (entry.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Package contains a reparse point: " & entry.FullName)
                    If (entry.Attributes And FileAttributes.Directory) <> 0 Then
                        pending.Push(New DirectoryInfo(entry.FullName))
                        If pending.Count > MaxDirectories Then Throw New IOException("Package directory limit exceeded.")
                    Else
                        Dim file As New FileInfo(entry.FullName)
                        If file.Length > MaxBytes - total Then Throw New IOException("Package byte limit exceeded.")
                        total += file.Length
                        files.Add(file.FullName)
                        If files.Count > MaxFiles Then Throw New IOException("Package file limit exceeded.")
                    End If
                Next
            End While
            files.Sort(StringComparer.OrdinalIgnoreCase)
            Return files.ToArray()
        End Function

        Friend Shared Function VerifyLockedMember(guard As FileStream, file As String, cat As String) As DismCatalogResult
            Try
                Return DismCatalogTrust.VerifyMember(guard, file, cat)
            Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is System.ComponentModel.Win32Exception OrElse TypeOf ex Is ArgumentException OrElse TypeOf ex Is UnauthorizedAccessException
                Return New DismCatalogResult("Member/CAT unverified", ex.Message, False)
            End Try
        End Function

        ' Hash a locked file in bounded chunks so large payloads are cancellable.
        Friend Shared Function HashLocked(stream As FileStream, cancellation As CancellationToken) As String
            cancellation.ThrowIfCancellationRequested()
            stream.Position = 0
            Dim buffer = System.Buffers.ArrayPool(Of Byte).Shared.Rent(1048576)
            Try
                Using digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    Do
                        cancellation.ThrowIfCancellationRequested()
                        Dim count = stream.Read(buffer, 0, 1048576)
                        If count = 0 Then Exit Do
                        digest.AppendData(buffer, 0, count)
                    Loop
                    cancellation.ThrowIfCancellationRequested()
                    Return Convert.ToHexString(digest.GetHashAndReset())
                End Using
            Finally
                System.Buffers.ArrayPool(Of Byte).Shared.Return(buffer)
            End Try
        End Function

        Public Shared Function Audit(inf As String, catalog As String, cancellation As CancellationToken, Optional progress As IProgress(Of String) = Nothing) As DismPackageAuditResult
            Using lease = OpenAudit(inf, catalog, cancellation, progress)
                Return lease.Result
            End Using
        End Function

        Friend Shared Function OpenAudit(inf As String, catalog As String, cancellation As CancellationToken, Optional progress As IProgress(Of String) = Nothing) As DismPackageAuditLease
            cancellation.ThrowIfCancellationRequested()
            Dim source = Path.GetFullPath(inf)
            If Not String.Equals(Path.GetExtension(source), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("Select an INF file.")
            Dim cat = DismCatalogTrust.ResolveCatalog(source, catalog)
            Dim root = Path.GetDirectoryName(source)
            DismCatalogTrust.RejectLinks(source)
            DismCatalogTrust.RejectLinks(cat)
            Dim files = CollectFiles(root, cancellation)
            Dim mixed = files.Where(Function(entry) String.Equals(Path.GetExtension(entry), ".inf", StringComparison.OrdinalIgnoreCase)).Count() > 1 OrElse files.Where(Function(entry) String.Equals(Path.GetExtension(entry), ".cat", StringComparison.OrdinalIgnoreCase)).Count() > 1
            If Not files.Contains(source, StringComparer.OrdinalIgnoreCase) OrElse Not files.Contains(cat, StringComparer.OrdinalIgnoreCase) Then Throw New IOException("INF or CAT is missing from the package directory.")
            Dim guards As New List(Of FileStream)()
            Dim transferred As Boolean = False
            Try
                Dim lockedBytes As Long = 0
                For Each file In files
                    cancellation.ThrowIfCancellationRequested()
                    DismCatalogTrust.RejectLinks(file)
                    Dim guard As New FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)
                    guards.Add(guard)
                    If guard.Length > MaxBytes - lockedBytes Then Throw New IOException("Package byte limit exceeded.")
                    lockedBytes += guard.Length
                Next
                Dim catalogIndex = Array.FindIndex(files, Function(file) String.Equals(file, cat, StringComparison.OrdinalIgnoreCase))
                Dim catHash = HashLocked(guards(catalogIndex), cancellation)
                Dim rows As New List(Of DismPackageAuditRow)()
                For i As Integer = 0 To files.Length - 1
                    cancellation.ThrowIfCancellationRequested()
                    If i = catalogIndex Then Continue For
                    Dim relative = Path.GetRelativePath(root, files(i))
                    If progress IsNot Nothing Then progress.Report((i + 1) & "/" & files.Length & "  " & relative)
                    Dim memberResult = VerifyLockedMember(guards(i), files(i), cat)
                    Dim fingerprint = HashLocked(guards(i), cancellation)
                    rows.Add(New DismPackageAuditRow(relative, memberResult.Trusted, memberResult.Detail, fingerprint))
                Next
                cancellation.ThrowIfCancellationRequested()
                If Not CollectFiles(root, cancellation).SequenceEqual(files, StringComparer.OrdinalIgnoreCase) Then Throw New IOException("Package directory changed during audit. Retry after stopping source modifications.")
                If Not String.Equals(HashLocked(guards(catalogIndex), cancellation), catHash, StringComparison.Ordinal) Then Throw New IOException("Catalog changed during audit.")
                Dim lease As New DismPackageAuditLease(root, files, guards, New DismPackageAuditResult(rows.AsReadOnly(), catHash, mixed), source, cat)
                transferred = True
                Return lease
            Finally
                If Not transferred Then
                    For i As Integer = guards.Count - 1 To 0 Step -1
                        guards(i).Dispose()
                    Next
                End If
            End Try
        End Function
    End Class
End Namespace
