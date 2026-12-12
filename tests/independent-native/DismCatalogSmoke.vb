Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Security.Cryptography
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module DismCatalogSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Function Digest(path As String) As String
            Using stream = File.OpenRead(path)
                Return Convert.ToHexString(SHA256.HashData(stream))
            End Using
        End Function

        Public Sub TestPackageFailures()
            Dim root = Path.Combine(Path.GetTempPath(), "package-audit-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Try
                Dim inf = Path.Combine(root, "fixture.inf")
                Dim cat = Path.Combine(root, "fixture.cat")
                Dim payload = Path.Combine(root, "fixture.sys")
                File.WriteAllText(inf, "[Version]" & Environment.NewLine & "Signature=""$Windows NT$""")
                File.WriteAllBytes(cat, New Byte() {1, 2, 3, 4, 5})
                File.WriteAllBytes(payload, New Byte() {9, 8, 7, 6})
                Dim result = DismDriverPackageAudit.Audit(inf, cat, CancellationToken.None)
                Require(Not result.AllPresentFilesTrusted AndAlso result.Rows.Count = 2, "malformed catalog cannot establish package trust")
                Require(result.Rows.All(Function(item) Not item.Trusted), "malformed catalog does not trust INF or SYS")
                Require(result.CatalogSha256 = Digest(cat), "CAT fingerprint describes actual bytes")
                Require(result.Rows.Single(Function(item) item.RelativePath = "fixture.sys").Sha256 = Digest(payload), "SYS fingerprint describes actual bytes")
                Using lease = DismDriverPackageAudit.OpenAudit(inf, cat, CancellationToken.None)
                    Dim locked As Boolean = False
                    Try
                        Using writer As New FileStream(payload, FileMode.Append, FileAccess.Write, FileShare.Read)
                            writer.WriteByte(1)
                        End Using
                    Catch ex As IOException
                        locked = True
                    End Try
                    Require(locked, "audit lease prevents payload writes")
                    Dim added = Path.Combine(root, "added.bin")
                    File.WriteAllBytes(added, New Byte() {1})
                    Dim changed As Boolean = False
                    Try
                        lease.CheckFileSet(CancellationToken.None)
                    Catch ex As IOException
                        changed = True
                    End Try
                    Require(changed, "audit lease detects newly added package file")
                    File.Delete(added)
                End Using
                Using writer As New FileStream(payload, FileMode.Append, FileAccess.Write, FileShare.Read)
                    writer.WriteByte(1)
                End Using
                Require(True, "disposing audit lease releases payload handles")
                Dim childRoot = Path.Combine(root, "child")
                Directory.CreateDirectory(childRoot)
                Dim childInf = Path.Combine(childRoot, "child.inf")
                Dim childCat = Path.Combine(childRoot, "child.cat")
                File.Copy(inf, childInf)
                File.Copy(cat, childCat)
                File.Copy(payload, Path.Combine(childRoot, "child.sys"))
                Using rootLease = DismDriverPackageAudit.OpenAudit(inf, cat, CancellationToken.None)
                    Dim reused = rootLease.AuditDescendant(childInf, childCat, CancellationToken.None)
                    Dim independent = DismDriverPackageAudit.Audit(childInf, childCat, CancellationToken.None)
                    Require(reused.CatalogSha256 = independent.CatalogSha256 AndAlso reused.Rows.Count = independent.Rows.Count AndAlso reused.Rows.Zip(independent.Rows, Function(left, right) left.RelativePath = right.RelativePath AndAlso left.Sha256 = right.Sha256 AndAlso left.Trusted = right.Trusted).All(Function(equal) equal), "locked descendant audit matches independent CAT and hash results")
                    Require(Not reused.AllPresentFilesTrusted, "shared digest snapshot does not transfer CAT trust")
                    Dim locked As Boolean = False
                    Try
                        Using writer As New FileStream(childInf, FileMode.Append, FileAccess.Write, FileShare.Read)
                            writer.WriteByte(1)
                        End Using
                    Catch ex As IOException
                        locked = True
                    End Try
                    Require(locked, "root lease retains child locks")
                    rootLease.CheckFileSet(CancellationToken.None)
                End Using
                Directory.Delete(childRoot, True)
                Using stream = File.OpenRead(payload)
                    Require(DismDriverPackageAudit.HashLocked(stream, CancellationToken.None) = Digest(payload), "cancellable hash matches SHA-256")
                    Using cancelledHash As New CancellationTokenSource()
                        cancelledHash.Cancel()
                        Dim stopped As Boolean = False
                        Try
                            DismDriverPackageAudit.HashLocked(stream, cancelledHash.Token)
                        Catch ex As OperationCanceledException
                            stopped = True
                        End Try
                        Require(stopped, "cancellable hash honors cancellation")
                    End Using
                End Using
                Dim original As New DismPackageAuditResult(New DismPackageAuditRow() {New DismPackageAuditRow("fixture.inf", True, "synthetic", New String("A"c, 64)), New DismPackageAuditRow("fixture.sys", True, "synthetic", New String("B"c, 64))}, New String("C"c, 64))
                original.RequireUnchanged(original)
                Require(original.MatchesIdentity("fixture.inf", New String("A"c, 64), New String("C"c, 64)), "snapshot binds INF and CAT hashes")
                Dim modified As New DismPackageAuditResult(New DismPackageAuditRow() {New DismPackageAuditRow("fixture.inf", True, "synthetic", New String("A"c, 64)), New DismPackageAuditRow("fixture.sys", True, "synthetic", New String("D"c, 64))}, New String("C"c, 64))
                Dim rejected As Boolean = False
                Try
                    original.RequireUnchanged(modified)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "changed member digest blocks reviewed package")
                Dim other = Path.Combine(root, "other.inf")
                File.Copy(inf, other)
                Dim mixed = DismDriverPackageAudit.Audit(inf, cat, CancellationToken.None)
                Require(mixed.UsesProjection AndAlso Not mixed.MatchesIdentity("fixture.inf", Digest(inf), Digest(cat)), "mixed folder cannot authorize an INF with malformed CAT")
                Dim blocked As Boolean = False
                File.Delete(other)
                Using cancelled As New CancellationTokenSource()
                    cancelled.Cancel()
                    blocked = False
                    Try
                        DismDriverPackageAudit.Audit(inf, cat, cancelled.Token)
                    Catch ex As OperationCanceledException
                        blocked = True
                    End Try
                    Require(blocked, "package audit honors cancellation")
                End Using
            Finally
                Directory.Delete(root, True)
            End Try
        End Sub

        Public Sub TestRealCatalog()
            ' Host driver repository is read only. All mutations occur on
            ' private copies of INF/CAT in a unique temporary directory.
            Dim windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            Dim store = Path.Combine(windows, "System32", "DriverStore", "FileRepository")
            Dim root = Path.Combine(Path.GetTempPath(), "real-catalog-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Try
                Dim attempted As Integer = 0
                Dim diagnostics As New List(Of String)()
                For Each folder In Directory.EnumerateDirectories(store).OrderBy(Function(item) item, StringComparer.OrdinalIgnoreCase)
                    If attempted >= 96 Then Exit For
                    Dim infs = Directory.GetFiles(folder, "*.inf", SearchOption.TopDirectoryOnly)
                    Dim cats = Directory.GetFiles(folder, "*.cat", SearchOption.TopDirectoryOnly)
                    If infs.Length <> 1 OrElse cats.Length <> 1 Then Continue For
                    attempted += 1
                    Dim originalInf = infs(0)
                    Dim originalCat = cats(0)
                    Dim hostAudit = DismCatalogTrust.AuditInf(originalInf, originalCat)
                    If Not hostAudit.Trusted Then
                        If diagnostics.Count < 8 Then diagnostics.Add(Path.GetFileName(folder) & ": " & hostAudit.Detail)
                        Continue For
                    End If
                    Dim inf = Path.Combine(root, Path.GetFileName(originalInf))
                    Dim cat = Path.Combine(root, Path.GetFileName(originalCat))
                    File.Copy(originalInf, inf)
                    File.Copy(originalCat, cat)
                    Dim copyAudit = DismCatalogTrust.AuditInf(inf, cat)
                    Require(copyAudit.Trusted AndAlso copyAudit.CatalogSha256 = hostAudit.CatalogSha256, "real copied INF is trusted by its original CAT")
                    Dim package = DismDriverPackageAudit.Audit(inf, cat, CancellationToken.None)
                    Require(package.AllPresentFilesTrusted AndAlso package.Rows.Count = 1, "real INF/CAT pair passes present-file audit")
                    ' An extra file cannot inherit the valid INF membership.
                    Dim extra = Path.Combine(root, "unlisted-test-payload.bin")
                    File.WriteAllBytes(extra, New Byte() {42, 17, 200, 99, 1})
                    Dim additional = DismDriverPackageAudit.Audit(inf, cat, CancellationToken.None)
                    Require(Not additional.AllPresentFilesTrusted AndAlso Not additional.Rows.Single(Function(item) item.RelativePath = Path.GetFileName(extra)).Trusted, "unlisted package payload rejected by valid CAT")
                    Dim otherCat = Path.Combine(root, "unrelated-test.cat")
                    Dim otherInf = Path.Combine(root, "unrelated-test.inf")
                    File.WriteAllBytes(otherCat, New Byte() {1, 7, 3})
                    File.WriteAllText(otherInf, "[Version]" & Environment.NewLine & "Signature=""$Windows NT$""")
                    Dim isolatedRoot = Path.Combine(Path.GetTempPath(), "driver-isolation-test-" & Guid.NewGuid().ToString("N"))
                    Using lease = DismDriverPackageAudit.OpenAudit(inf, cat, CancellationToken.None)
                        Require(lease.Result.UsesProjection AndAlso lease.Result.MatchesIdentity(Path.GetFileName(inf), Digest(inf), Digest(cat)), "mixed OEM folder retains trust of selected INF")
                        Using isolated = lease.CreateProjection(isolatedRoot, CancellationToken.None)
                            Require(Directory.GetFiles(isolatedRoot, "*", SearchOption.AllDirectories).Length = 2, "isolation copies only selected INF and CAT")
                            Require(Digest(isolated.InfPath) = Digest(inf) AndAlso Digest(isolated.CatalogPath) = Digest(cat), "isolated files match audited bytes")
                            Require(Not File.Exists(Path.Combine(isolatedRoot, Path.GetFileName(otherCat))) AndAlso Not File.Exists(Path.Combine(isolatedRoot, Path.GetFileName(otherInf))) AndAlso Not File.Exists(Path.Combine(isolatedRoot, Path.GetFileName(extra))), "unrelated CAT, INF and payload excluded")
                            isolated.CheckFileSet(CancellationToken.None)
                        End Using
                        Require(Not Directory.Exists(isolatedRoot), "isolated staging directory removed on disposal")
                    End Using
                    Require(File.Exists(otherCat) AndAlso File.Exists(otherInf) AndAlso File.Exists(extra), "source files remain unchanged")
                    File.Delete(otherCat)
                    File.Delete(otherInf)
                    File.Delete(extra)
                    File.SetAttributes(inf, FileAttributes.Normal)
                    Using stream As New FileStream(inf, FileMode.Append, FileAccess.Write, FileShare.None)
                        stream.WriteByte(42)
                    End Using
                    Require(Not DismCatalogTrust.AuditInf(inf, cat).Trusted, "modified INF rejected by original trusted CAT")
                    Require(Digest(originalCat) = hostAudit.CatalogSha256, "host catalog unchanged")
                    Return
                Next
                ' Do not silently pass if the runner has no suitable trusted
                ' SHA-256 catalog or cached revocation information.
                Throw New InvalidOperationException("Real catalog positive test could not establish trust after " & attempted & " pairs. " & String.Join(" | ", diagnostics))
            Finally
                For Each cleanupPath In Directory.EnumerateFiles(root)
                    File.SetAttributes(cleanupPath, FileAttributes.Normal)
                Next
                Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
