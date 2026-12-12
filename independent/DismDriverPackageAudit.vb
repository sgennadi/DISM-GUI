Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Security.Cryptography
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
        Public Sub New(rows As IReadOnlyList(Of DismPackageAuditRow), catalogSha256 As String)
            Me.Rows = rows
            Me.CatalogSha256 = catalogSha256
            AllPresentFilesTrusted = rows.Count > 0 AndAlso rows.All(Function(item) item.Trusted)
        End Sub
        Public Function MatchesIdentity(infName As String, infSha256 As String, catSha256 As String) As Boolean
            If Not AllPresentFilesTrusted OrElse Not IsDigest(CatalogSha256) OrElse Not IsDigest(infSha256) OrElse Not IsDigest(catSha256) OrElse Not String.Equals(CatalogSha256, catSha256, StringComparison.OrdinalIgnoreCase) Then Return False
            Dim paths As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim found As Boolean = False
            For Each item In Rows
                If String.IsNullOrWhiteSpace(item.RelativePath) OrElse Not IsDigest(item.Sha256) OrElse Not paths.Add(item.RelativePath) Then Return False
                If String.Equals(item.RelativePath, infName, StringComparison.OrdinalIgnoreCase) Then
                    found = String.Equals(item.Sha256, infSha256, StringComparison.OrdinalIgnoreCase)
                End If
            Next
            Return found
        End Function

        Private Shared Function IsDigest(value As String) As Boolean
            Return value IsNot Nothing AndAlso value.Length = 64 AndAlso value.All(Function(c) Uri.IsHexDigit(c))
        End Function

        Public Sub RequireUnchanged(current As DismPackageAuditResult)
            If Not AllPresentFilesTrusted OrElse current Is Nothing OrElse Not current.AllPresentFilesTrusted Then Throw New IOException("Package audit did not establish trust for every present file.")
            If Not String.Equals(CatalogSha256, current.CatalogSha256, StringComparison.OrdinalIgnoreCase) OrElse Rows.Count <> current.Rows.Count Then Throw New IOException("Audited package changed. Audit it again before staging.")
            Dim expected As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
            For Each item In Rows
                If String.IsNullOrWhiteSpace(item.RelativePath) OrElse String.IsNullOrEmpty(item.Sha256) OrElse Not expected.TryAdd(item.RelativePath, item.Sha256) Then Throw New InvalidDataException("Invalid package audit snapshot.")
            Next
            For Each item In current.Rows
                Dim digest As String = Nothing
                If Not expected.TryGetValue(item.RelativePath, digest) OrElse Not String.Equals(digest, item.Sha256, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Audited package member changed: " & item.RelativePath)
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
        Private closed As Boolean
        Public ReadOnly Property Result As DismPackageAuditResult

        Friend Sub New(root As String, files As String(), guards As List(Of FileStream), result As DismPackageAuditResult)
            Me.root = root
            Me.files = files
            Me.guards = guards
            Me.Result = result
        End Sub

        Public Sub CheckFileSet(cancellation As CancellationToken)
            If closed Then Throw New ObjectDisposedException(NameOf(DismPackageAuditLease))
            If Not DismDriverPackageAudit.CollectFiles(root, cancellation).SequenceEqual(files, StringComparer.OrdinalIgnoreCase) Then Throw New IOException("Package file set changed after audit.")
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            For i As Integer = guards.Count - 1 To 0 Step -1
                guards(i).Dispose()
            Next
            guards.Clear()
        End Sub
    End Class

    ' Audits actual files in an isolated, single-INF source directory.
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
            If files.Where(Function(file) String.Equals(Path.GetExtension(file), ".inf", StringComparison.OrdinalIgnoreCase)).Count() <> 1 Then Throw New IOException("Select a separate package directory containing exactly one INF.")
            If files.Where(Function(file) String.Equals(Path.GetExtension(file), ".cat", StringComparison.OrdinalIgnoreCase)).Count() <> 1 Then Throw New IOException("Select a separate package directory containing exactly one CAT.")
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
                Dim catHash = Convert.ToHexString(SHA256.HashData(guards(catalogIndex)))
                Dim rows As New List(Of DismPackageAuditRow)()
                For i As Integer = 0 To files.Length - 1
                    cancellation.ThrowIfCancellationRequested()
                    If i = catalogIndex Then Continue For
                    Dim relative = Path.GetRelativePath(root, files(i))
                    If progress IsNot Nothing Then progress.Report((i + 1) & "/" & files.Length & "  " & relative)
                    Dim memberResult As DismCatalogResult
                    Try
                        memberResult = DismCatalogTrust.VerifyMember(guards(i), files(i), cat)
                    Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is System.ComponentModel.Win32Exception OrElse TypeOf ex Is ArgumentException OrElse TypeOf ex Is UnauthorizedAccessException
                        memberResult = New DismCatalogResult("Member/CAT unverified", ex.Message, False)
                    End Try
                    guards(i).Position = 0
                    Dim fingerprint = Convert.ToHexString(SHA256.HashData(guards(i)))
                    rows.Add(New DismPackageAuditRow(relative, memberResult.Trusted, memberResult.Detail, fingerprint))
                Next
                cancellation.ThrowIfCancellationRequested()
                If Not CollectFiles(root, cancellation).SequenceEqual(files, StringComparer.OrdinalIgnoreCase) Then Throw New IOException("Package directory changed during audit. Retry after stopping source modifications.")
                guards(catalogIndex).Position = 0
                If Not String.Equals(Convert.ToHexString(SHA256.HashData(guards(catalogIndex))), catHash, StringComparison.Ordinal) Then Throw New IOException("Catalog changed during audit.")
                Dim lease As New DismPackageAuditLease(root, files, guards, New DismPackageAuditResult(rows.AsReadOnly(), catHash))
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
