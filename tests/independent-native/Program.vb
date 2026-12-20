Imports System
Imports System.IO
Imports System.Linq
Imports System.Threading
Imports System.Security.Cryptography
Imports System.Text
Imports IndependentDismGui

Namespace NativeSmoke
    Module Program
        Private Sub Require(ok As Boolean, label As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & label)
            Console.WriteLine("PASS: " & label)
        End Sub

        Private Function Digest(path As String) As String
            Using stream = File.OpenRead(path)
                Return Convert.ToHexString(SHA256.HashData(stream))
            End Using
        End Function

        Private Sub RequireRejected(action As Action, label As String)
            Dim rejected As Boolean = False
            Try
                action()
            Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is InvalidDataException
                rejected = True
            End Try
            Require(rejected, label)
        End Sub

        Private NotInheritable Class CancelBeforeExportVerification
            Implements IProgress(Of String)
            Private ReadOnly cancellation As CancellationTokenSource
            Public Sub New(source As CancellationTokenSource)
                cancellation = source
            End Sub
            Public Sub Report(value As String) Implements IProgress(Of String).Report
                If value.StartsWith("Verifying", StringComparison.Ordinal) Then cancellation.Cancel()
            End Sub
        End Class

        Private Sub TestExport(image As String, index As Integer, fixtureName As String)
            Dim parts As String()
            Dim sourceBoot As UInteger?
            Using source As New WimReadArchive(image)
                parts = source.Paths.ToArray()
                sourceBoot = source.BootIndex
            End Using
            If fixtureName = "WIM" Then Require(sourceBoot.HasValue AndAlso sourceBoot.Value = 2UI, "bootable source fixture index 2")
            Dim before = parts.Select(Function(p) Digest(p)).ToArray()
            Dim work = Path.Combine(Path.GetDirectoryName(image), "export-smoke-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(work)
            Dim output = Path.Combine(work, "result.wim")
            Try
                Dim expected = WimLibBridge.ReadInventory(image)(index - 1)
                Require(WimLibBridge.ExportIndex(image, index, output, CancellationToken.None) = output, fixtureName & " index export")
                Using exported As New WimReadArchive(output)
                    Require(exported.Paths.Count = 1 AndAlso exported.ImageCount = 1 AndAlso exported.BootIndex.HasValue AndAlso exported.BootIndex.Value = If(sourceBoot.HasValue AndAlso sourceBoot.Value = CUInt(index), 1UI, 0UI), fixtureName & " exported standalone WIM and boot index")
                End Using
                Dim actual = WimLibBridge.ReadInventory(output).Single()
                Require(actual.ReadValue("Name") = expected.ReadValue("Name") AndAlso actual.ReadValue("Description") = expected.ReadValue("Description"), fixtureName & " exported image metadata")
                Dim original = WimLibBridge.ListDirectory(image, index, "\").Entries
                Dim exportedEntries = WimLibBridge.ListDirectory(output, 1, "\").Entries
                Require(original.Select(Function(e) e.FullPath).OrderBy(Function(x) x, StringComparer.Ordinal).SequenceEqual(exportedEntries.Select(Function(e) e.FullPath).OrderBy(Function(x) x, StringComparer.Ordinal)), fixtureName & " exported root paths")
                Dim item = original.First(Function(e) Not e.IsDirectory AndAlso Not e.IsReparsePoint AndAlso e.DefaultSize.HasValue AndAlso e.DefaultSize.Value > 0)
                Dim matched = exportedEntries.Single(Function(e) e.FullPath = item.FullPath)
                Require(WimFileHash.ComputeAsync(image, index, item, CancellationToken.None).GetAwaiter().GetResult() = WimFileHash.ComputeAsync(output, 1, matched, CancellationToken.None).GetAwaiter().GetResult(), fixtureName & " exported stream bytes")
                Require(WimLibBridge.VerifyIntegrity(output, CancellationToken.None) = 1, fixtureName & " exported resource integrity")
                Dim outputHash = Digest(output)
                RequireRejected(Sub() WimLibBridge.ExportIndex(image, index, output, CancellationToken.None), fixtureName & " refuses existing output")
                Require(Digest(output) = outputHash, fixtureName & " existing output unchanged")
                Dim cancelledOutput = Path.Combine(work, "cancelled.wim")
                Using cancel As New CancellationTokenSource()
                    cancel.Cancel()
                    Dim rejected = False
                    Try
                        WimLibBridge.ExportIndex(image, index, cancelledOutput, cancel.Token)
                    Catch ex As OperationCanceledException
                        rejected = True
                    End Try
                    Require(rejected AndAlso Not File.Exists(cancelledOutput), fixtureName & " cancelled export unpublished")
                End Using
                Using cancel As New CancellationTokenSource()
                    Dim rejected = False
                    Try
                        WimLibBridge.ExportIndex(image, index, cancelledOutput, cancel.Token, New CancelBeforeExportVerification(cancel))
                    Catch ex As OperationCanceledException
                        rejected = True
                    End Try
                    Require(rejected AndAlso Not File.Exists(cancelledOutput), fixtureName & " cancellation after native write stays unpublished")
                End Using
                Require(parts.Select(Function(p) Digest(p)).SequenceEqual(before), fixtureName & " original archive parts unchanged")
                Require(Directory.GetFileSystemEntries(work).Length = 1, fixtureName & " export staging removed")
            Finally
                If File.Exists(output) Then File.Delete(output)
                Directory.Delete(work, False)
            End Try
        End Sub

        Private Sub TestMultiExport(image As String, fixtureName As String)
            Dim parts As String()
            Dim sourceBoot As UInteger?
            Using source As New WimReadArchive(image)
                parts = source.Paths.ToArray()
                sourceBoot = source.BootIndex
            End Using
            Dim before = parts.Select(Function(p) Digest(p)).ToArray()
            Dim work = Path.Combine(Path.GetDirectoryName(image), "multi-export-smoke-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(work)
            Dim output = Path.Combine(work, "selected.wim")
            ' Deliberately reorder the bootable image in one case, and
            ' verify that the logical index maps rather than merely counting.
            Dim selected As Integer() = If(fixtureName = "WIM", New Integer() {2, 1}, New Integer() {1, 2})
            Try
                For Each bad In New List(Of Integer()) From {Array.Empty(Of Integer)(), New Integer() {1, 1}, New Integer() {0}, New Integer() {3}}
                    Dim rejected = False
                    Try
                        WimLibBridge.ExportIndexes(image, bad, output, CancellationToken.None)
                    Catch ex As ArgumentException
                        rejected = True
                    End Try
                    Require(rejected AndAlso Not File.Exists(output), fixtureName & " invalid multi-index selection rejected")
                Next
                Require(Directory.GetFileSystemEntries(work).Length = 0, fixtureName & " invalid selections leave no staging")
                Dim originalInventory = WimLibBridge.ReadInventory(image)
                Require(WimLibBridge.ExportIndexes(image, selected, output, CancellationToken.None) = output, fixtureName & " multi-index export")
                Dim expectedBoot As UInteger = If(sourceBoot.HasValue AndAlso sourceBoot.Value <> 0UI, CUInt(Array.IndexOf(selected, CInt(sourceBoot.GetValueOrDefault())) + 1), 0UI)
                Using exported As New WimReadArchive(output)
                    Require(exported.Paths.Count = 1 AndAlso exported.ImageCount = 2 AndAlso exported.BootIndex.HasValue AndAlso exported.BootIndex.Value = expectedBoot, fixtureName & " multi-index boot index remapped")
                End Using
                Dim exportedInventory = WimLibBridge.ReadInventory(output)
                For i As Integer = 0 To selected.Length - 1
                    Dim sourceIndex = selected(i)
                    Require(exportedInventory(i).ReadValue("Name") = originalInventory(sourceIndex - 1).ReadValue("Name"), fixtureName & " exact selected order")
                    Dim sourceEntries = WimLibBridge.ListDirectory(image, sourceIndex, "\").Entries
                    Dim destEntries = WimLibBridge.ListDirectory(output, i + 1, "\").Entries
                    Require(sourceEntries.Select(Function(x) x.FullPath).OrderBy(Function(x) x, StringComparer.Ordinal).SequenceEqual(destEntries.Select(Function(x) x.FullPath).OrderBy(Function(x) x, StringComparer.Ordinal)), fixtureName & " multi-index root paths")
                    Dim data = sourceEntries.Single(Function(x) x.Name = "data.txt")
                    Dim destData = destEntries.Single(Function(x) x.FullPath = data.FullPath)
                    Require(WimFileHash.ComputeAsync(image, sourceIndex, data, CancellationToken.None).GetAwaiter().GetResult() = WimFileHash.ComputeAsync(output, i + 1, destData, CancellationToken.None).GetAwaiter().GetResult(), fixtureName & " multi-index bytes map correctly")
                Next
                Require(WimLibBridge.VerifyIntegrity(output, CancellationToken.None) = 2, fixtureName & " multi-index resources verified")
                Dim rows = WimLibBridge.CompareTrees(output, 1, 2, True, CancellationToken.None).Rows.Where(Function(row) row.Path = "\same.txt" OrElse row.Path = "\data.txt").ToArray()
                Dim batch = WimBatchHash.CompareAsync(output, 1, 2, rows, True, Nothing, CancellationToken.None).GetAwaiter().GetResult()
                Require(batch.Rows.Any(Function(row) row.Path = "\same.txt" AndAlso row.Result = "SHA-256 matches") AndAlso batch.Rows.Any(Function(row) row.Path = "\data.txt" AndAlso row.Result = "SHA-256 differs") AndAlso batch.ResourcesRead = 3 AndAlso batch.CacheHits = 1, fixtureName & " shared resource and distinct content retained")
                Require(parts.Select(Function(p) Digest(p)).SequenceEqual(before), fixtureName & " multi-index source unchanged")
                Require(Directory.GetFileSystemEntries(work).Length = 1, fixtureName & " multi-index staging removed")
            Finally
                If File.Exists(output) Then File.Delete(output)
                Directory.Delete(work, False)
            End Try
        End Sub


        ' Match the GUI's actual access pattern: the browser's worker keeps
        ' the original read-locked while the edit engine publishes a new copy.
        Private Function EditWhileBrowsing(image As String, imagePath As String, mode As WimLibBridge.FileEditMode, payload As String, destination As String) As String
            Using browser As New WimDirectorySession(image, 1)
                Dim before = browser.ListAsync("\", CancellationToken.None).GetAwaiter().GetResult().Entries.Select(Function(item) item.FullPath).ToArray()
                Dim worker = browser.WorkerId
                Dim output = WimLibBridge.EditFileToNewWim(image, 1, imagePath, mode, payload, destination, CancellationToken.None)
                Dim after = browser.ListAsync("\", CancellationToken.None).GetAwaiter().GetResult().Entries.Select(Function(item) item.FullPath).ToArray()
                Require(Not browser.IsClosed AndAlso browser.WorkerId = worker AndAlso before.SequenceEqual(after), "read-only browser stays on original during " & mode.ToString())
                Return output
            End Using
        End Function

        Private Sub TestDirectFileEdit(image As String)
            Dim originalHash = Digest(image)
            Dim work = Path.Combine(Path.GetDirectoryName(image), "direct-edit-smoke-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(work)
            Dim payload = Path.Combine(work, "input.bin")
            Dim added = Path.Combine(work, "added.wim")
            Dim replaced = Path.Combine(work, "replaced.wim")
            Dim removed = Path.Combine(work, "removed.wim")
            Dim rejected = Path.Combine(work, "rejected.wim")
            Const target As String = "\new-file.bin"
            Try
                File.WriteAllBytes(payload, New Byte() {0, 1, 255, 10, 13})
                Require(EditWhileBrowsing(image, target, WimLibBridge.FileEditMode.Add, payload, added) = added, "ISO-WCX direct add through DLL")
                Dim item = WimLibBridge.ListDirectory(added, 1, "\").Entries.Single(Function(e) e.FullPath = target)
                Require(WimFileHash.ComputeAsync(added, 1, item, CancellationToken.None).GetAwaiter().GetResult() = Digest(payload), "added file verified")
                Require(Not WimLibBridge.ListDirectory(added, 2, "\").Entries.Any(Function(e) e.FullPath = target), "other index not modified")
                Dim addedHash = Digest(added)
                RequireRejected(Sub() WimLibBridge.EditFileToNewWim(added, 1, target, WimLibBridge.FileEditMode.Add, payload, rejected, CancellationToken.None), "add refuses existing path")
                RequireRejected(Sub() WimLibBridge.EditFileToNewWim(added, 1, "\NEW-FILE.BIN", WimLibBridge.FileEditMode.Add, payload, rejected, CancellationToken.None), "add refuses case alias")
                RequireRejected(Sub() WimLibBridge.EditFileToNewWim(image, 1, target, WimLibBridge.FileEditMode.Delete, Nothing, rejected, CancellationToken.None), "delete refuses missing file")
                RequireRejected(Sub() WimLibBridge.EditFileToNewWim(image, 1, "\missing\new-file.bin", WimLibBridge.FileEditMode.Add, payload, rejected, CancellationToken.None), "add refuses missing parent")
                RequireRejected(Sub() WimLibBridge.EditFileToNewWim(image, 1, target, WimLibBridge.FileEditMode.Add, payload, added, CancellationToken.None), "edit refuses existing output")
                Require(Not File.Exists(rejected) AndAlso Digest(added) = addedHash, "refused edits leave original and output unchanged")
                File.WriteAllBytes(payload, New Byte() {2, 3, 4, 5, 6, 7})
                Require(EditWhileBrowsing(added, target, WimLibBridge.FileEditMode.Replace, payload, replaced) = replaced, "ISO-WCX direct replacement through DLL")
                item = WimLibBridge.ListDirectory(replaced, 1, "\").Entries.Single(Function(e) e.FullPath = target)
                Require(WimFileHash.ComputeAsync(replaced, 1, item, CancellationToken.None).GetAwaiter().GetResult() = Digest(payload), "replacement bytes verified")
                Require(EditWhileBrowsing(replaced, target, WimLibBridge.FileEditMode.Delete, Nothing, removed) = removed, "ISO-WCX direct delete through DLL")
                Require(Not WimLibBridge.ListDirectory(removed, 1, "\").Entries.Any(Function(e) e.FullPath = target), "deleted file absent")
                Using source As New WimReadArchive(image), result As New WimReadArchive(removed)
                    Require(source.ImageCount = result.ImageCount AndAlso source.BootIndex.GetValueOrDefault() = result.BootIndex.GetValueOrDefault(), "all indexes and boot flag preserved")
                End Using
                Dim oldIndex2 = WimLibBridge.ListDirectory(image, 2, "\").Entries.Single(Function(e) e.Name = "data.txt")
                Dim newIndex2 = WimLibBridge.ListDirectory(removed, 2, "\").Entries.Single(Function(e) e.Name = "data.txt")
                Require(WimFileHash.ComputeAsync(image, 2, oldIndex2, CancellationToken.None).GetAwaiter().GetResult() = WimFileHash.ComputeAsync(removed, 2, newIndex2, CancellationToken.None).GetAwaiter().GetResult(), "unrelated index bytes preserved")
                Using cancel As New CancellationTokenSource()
                    Dim cancelled = False
                    Try
                        WimLibBridge.EditFileToNewWim(image, 1, target, WimLibBridge.FileEditMode.Add, payload, rejected, cancel.Token, New CancelBeforeExportVerification(cancel))
                    Catch ex As OperationCanceledException
                        cancelled = True
                    End Try
                    Require(cancelled AndAlso Not File.Exists(rejected), "cancel after native edit before publication")
                End Using
                Require(Digest(image) = originalHash AndAlso Digest(added) = addedHash, "original WIMs remain byte-identical")
                Require(Directory.GetFileSystemEntries(work).Length = 4, "direct edit staging removed")
            Finally
                For Each pathValue In New String() {payload, added, replaced, removed, rejected}
                    If File.Exists(pathValue) Then File.Delete(pathValue)
                Next
                Directory.Delete(work, False)
            End Try
        End Sub

        Private Sub TestSplit(image As String, swm As String)
            Dim parts As String()
            Using archive As New WimReadArchive(swm)
                parts = archive.Paths.ToArray()
                Require(archive.ImageCount = 2 AndAlso parts.Length >= 2, "validated multi-part SWM set")
                For Each partPath In parts
                    Dim candidate = partPath
                    RequireRejected(Sub()
                                        Using probe As New FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
                                        End Using
                                    End Sub, "SWM part write lock: " & Path.GetFileName(candidate))
                Next
            End Using
            Dim before = parts.Select(Function(p) Digest(p)).ToArray()
            Require(WimLibBridge.ReadInventory(swm).Count = 2, "SWM two-index inventory")
            Using session As New WimDirectorySession(swm, 1)
                Dim root = session.ListAsync("\", CancellationToken.None).GetAwaiter().GetResult()
                Require(root.Entries.Any(Function(e) e.Name = "payload-1.bin"), "SWM directory session")
                Dim nested = session.ListAsync("\nested", CancellationToken.None).GetAwaiter().GetResult()
                Require(nested.Entries.Count = 1 AndAlso nested.Entries(0).Name = "child.txt", "SWM nested navigation")
                For Each partPath In parts
                    Dim candidate = partPath
                    RequireRejected(Sub()
                                        Using probe As New FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
                                        End Using
                                    End Sub, "SWM browser retains part lock: " & Path.GetFileName(candidate))
                Next
            End Using
            Dim original = WimLibBridge.ListDirectory(image, 1, "\").Entries
            Dim split = WimLibBridge.ListDirectory(swm, 1, "\").Entries
            Dim requests = split.Where(Function(e) e.Name.StartsWith("payload-", StringComparison.Ordinal)).Select(Function(e) New WimHashRequest(1, e)).ToArray()
            Require(requests.Length = 3, "all SWM payload resources enumerated")
            Dim hashes = WimFileHash.ComputeBatchAsync(swm, requests, CancellationToken.None).GetAwaiter().GetResult()
            For i As Integer = 0 To requests.Length - 1
                Dim entry = requests(i).Entry
                Dim matching = original.Single(Function(e) e.FullPath = entry.FullPath)
                Require(hashes(i) = WimFileHash.ComputeAsync(image, 1, matching, CancellationToken.None).GetAwaiter().GetResult(), "SWM payload matches original: " & entry.Name)
            Next
            Dim comparison = WimLibBridge.CompareTrees(swm, 1, 2, True, CancellationToken.None)
            Dim selection = comparison.Rows.Where(Function(row) row.Path.EndsWith("\data.txt", StringComparison.Ordinal) OrElse row.Path.EndsWith("\same.txt", StringComparison.Ordinal)).ToArray()
            Dim batch = WimBatchHash.CompareAsync(swm, 1, 2, selection, True, Nothing, CancellationToken.None).GetAwaiter().GetResult()
            Require(batch.ResourcesRead = 3 AndAlso batch.CacheHits = 1 AndAlso batch.WorkerRequests = 1 AndAlso Not batch.UsedFallback, "SWM comparison and single-worker hashing")
            Require(WimLibBridge.VerifyIntegrity(swm, CancellationToken.None) = 2, "complete SWM integrity verification")
            Require(parts.Select(Function(p) Digest(p)).SequenceEqual(before), "all SWM parts unchanged")
            RequireRejected(Sub() WimLibBridge.ReadInventory(parts(1)), "non-first SWM selection rejected")
            Dim second = parts(1)
            Dim backup = second & ".held"
            File.Move(second, backup)
            Try
                RequireRejected(Sub() WimLibBridge.ReadInventory(swm), "missing SWM part rejected")
                File.Copy(backup, second)
                Using stream As New FileStream(second, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    stream.Position = 24
                    Dim old = stream.ReadByte()
                    stream.Position = 24
                    stream.WriteByte(CByte(old Xor 1))
                End Using
                RequireRejected(Sub() WimLibBridge.ReadInventory(swm), "foreign SWM GUID rejected")
            Finally
                If File.Exists(second) Then File.Delete(second)
                File.Move(backup, second)
            End Try
            Require(parts.Select(Function(p) Digest(p)).SequenceEqual(before), "SWM fixture restored after negative tests")
        End Sub

        Private Sub TestSolidEsd(image As String, esd As String)
            Dim before = Digest(esd)
            Require(WimLibBridge.ReadInventory(esd).Count = 2, "solid LZMS ESD two-index inventory")
            Dim left = WimLibBridge.ListDirectory(esd, 1, "\").Entries
            Dim right = WimLibBridge.ListDirectory(esd, 2, "\").Entries
            Dim binary = left.Single(Function(entry) entry.Name = "binary.bin")
            Dim data = left.Single(Function(entry) entry.Name = "data.txt")
            Dim changed = right.Single(Function(entry) entry.Name = "data.txt")
            Dim requests As WimHashRequest() = {New WimHashRequest(1, binary), New WimHashRequest(2, changed), New WimHashRequest(1, data)}
            Require(WimFileHash.ReadOrder(requests).SequenceEqual(New Integer() {0, 2, 1}), "native streaming groups interleaved requests by image index")
            Dim completed As New List(Of Integer)()
            Dim timer = System.Diagnostics.Stopwatch.StartNew()
            Dim hashes = WimFileHash.ComputeBatchAsync(esd, requests, CancellationToken.None, Sub(done) completed.Add(done)).GetAwaiter().GetResult()
            timer.Stop()
            Require(completed.SequenceEqual(New Integer() {1, 2, 3}), "resource progress is monotonic")
            Require(hashes.SequenceEqual(New String() {Convert.ToHexString(SHA256.HashData(New Byte() {0, 10, 13, 26, 255, 128, 10})), Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("xyz"))), Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("abc")))}), "solid ESD stream bytes and original request order")
            Console.WriteLine("METRIC: ESD grouped 3 resources; elapsed ms=" & timer.ElapsedMilliseconds)
            Using session As New WimDirectorySession(esd, 1)
                Require(session.ListAsync("\nested", CancellationToken.None).GetAwaiter().GetResult().Entries.Any(Function(entry) entry.Name = "child.txt"), "solid ESD persistent directory navigation")
            End Using
            Dim comparison = WimLibBridge.CompareTrees(esd, 1, 2, True, CancellationToken.None)
            Dim selected = comparison.Rows.Where(Function(row) row.Path = "\data.txt" OrElse row.Path = "\same.txt").ToArray()
            Dim batch = WimBatchHash.CompareAsync(esd, 1, 2, selected, True, Nothing, CancellationToken.None).GetAwaiter().GetResult()
            Require(batch.Rows.Count = 2 AndAlso batch.ResourcesRead = 3 AndAlso batch.CacheHits = 1 AndAlso batch.WorkerRequests = 1 AndAlso Not batch.UsedFallback, "solid ESD grouped tree batch and resource reuse")
            Require(batch.Rows.Any(Function(row) row.Path = "\data.txt" AndAlso row.Result = "SHA-256 differs") AndAlso batch.Rows.Any(Function(row) row.Path = "\same.txt" AndAlso row.Result = "SHA-256 matches"), "solid ESD comparisons match expected content")
            Require(WimLibBridge.VerifyIntegrity(esd, CancellationToken.None) = 2, "solid ESD native integrity verification")
            Require(Digest(esd) = before, "solid ESD remains unchanged")
        End Sub

        Sub Main(args As String())
            If WimNativeStreamWorker.TryRun(args) Then Return
            If args.Length > 0 AndAlso args(0) = "--update-launch-test" Then
                IndependentUpdateLaunchSmoke.Run(args)
                Return
            End If
            If args.Length > 0 AndAlso (args(0) = "--offline-driver-test" OrElse args(0) = "--offline-driver-auto-test") Then
                DismOfflineDriverTest.Run(args)
                Return
            End If
            If args.Length <> 4 Then Throw New ArgumentException("Expected WIM, corrupt copy, first SWM part and solid ESD.")
            Dim image = args(0)
            Dim before = Digest(image)
            Dim inventory = WimLibBridge.ReadInventory(image)
            Require(inventory.Count = 2, "two indexes")
            Dim entries = WimLibBridge.ListDirectory(image, 1, "\").Entries
            Using session As New WimDirectorySession(image, 1)
                Dim root = session.ListAsync("\", CancellationToken.None).GetAwaiter().GetResult()
                Dim workerId = session.WorkerId
                Require(root.Entries.Any(Function(e) e.Name = "data.txt"), "persistent directory root")
                Dim nested = session.ListAsync("\nested", CancellationToken.None).GetAwaiter().GetResult()
                Require(nested.Entries.Count = 1 AndAlso nested.Entries(0).Name = "child.txt", "persistent nested directory")
                Dim missingRejected As Boolean = False
                Try
                    session.ListAsync("\missing-folder", CancellationToken.None).GetAwaiter().GetResult()
                Catch ex As IOException
                    missingRejected = True
                End Try
                Require(missingRejected AndAlso Not session.IsClosed, "missing directory rejected without ending session")
                Dim fileRejected As Boolean = False
                Try
                    session.ListAsync("\data.txt", CancellationToken.None).GetAwaiter().GetResult()
                Catch ex As IOException
                    fileRejected = True
                End Try
                Require(fileRejected AndAlso Not session.IsClosed, "regular file cannot be browsed as directory")
                Dim second = session.ListAsync("\", CancellationToken.None).GetAwaiter().GetResult()
                Require(second.Entries.Count = root.Entries.Count AndAlso session.WorkerId = workerId, "same worker reused across navigation")
                Dim writeBlocked As Boolean = False
                Try
                    Using writeProbe As New FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
                    End Using
                Catch ex As IOException
                    writeBlocked = True
                End Try
                Require(writeBlocked, "directory session prevents archive writes")
            End Using
            Using writeProbe As New FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
                Require(writeProbe.CanWrite, "directory session releases archive lock")
            End Using
            Dim data = entries.Single(Function(e) e.Name = "data.txt")
            Require(data.DefaultSize.GetValueOrDefault(-1L) = 3L, "default stream byte length")
            Require(data.StoredSha1 = Convert.ToHexString(SHA1.HashData(Encoding.ASCII.GetBytes("abc"))), "native stored SHA-1 matches known bytes")
            Require(data.NamedStreams.GetValueOrDefault(-1) = 0, "named stream count")
            Dim binary = entries.Single(Function(e) e.Name = "binary.bin")
            Require(WimFileHash.ComputeAsync(image, 1, binary, CancellationToken.None).GetAwaiter().GetResult() = Convert.ToHexString(SHA256.HashData(New Byte() {0, 10, 13, 26, 255, 128, 10})), "binary stdout SHA-256 preserves all bytes")
            Require(WimFileHash.ComputeAsync(image, 1, data, CancellationToken.None).GetAwaiter().GetResult() = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("abc"))), "fresh file SHA-256")
            Dim changed = WimLibBridge.ListDirectory(image, 2, "\").Entries.Single(Function(e) e.Name = "data.txt")
            Require(WimFileHash.ComputeAsync(image, 2, changed, CancellationToken.None).GetAwaiter().GetResult() = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("xyz"))), "fresh changed-file SHA-256")
            Dim result = WimLibBridge.CompareTrees(image, 1, 2, True, CancellationToken.None)
            Require(Not result.LeftTruncated AndAlso Not result.RightTruncated, "complete tree")
            Require(result.Rows.Any(Function(row) row.Path.EndsWith("\left.txt", StringComparison.Ordinal) AndAlso row.Status = "Left only"), "left only")
            Require(result.Rows.Any(Function(row) row.Path.EndsWith("\right.txt", StringComparison.Ordinal) AndAlso row.Status = "Right only"), "right only")
            Require(result.Rows.Any(Function(row) row.Path.EndsWith("\data.txt", StringComparison.Ordinal) AndAlso row.Status = "Stored SHA-1 differs"), "same-length content change")
            Require(result.Rows.Any(Function(row) row.Path.EndsWith("\same.txt", StringComparison.Ordinal) AndAlso row.Status = "Stored SHA-1 matches"), "stored hash match")
            Require(result.Rows.Any(Function(row) row.Path.EndsWith("\length.txt", StringComparison.Ordinal) AndAlso row.Status = "Size differs"), "size change")
            Dim selection = result.Rows.Where(Function(row) row.Path.EndsWith("\data.txt", StringComparison.Ordinal) OrElse row.Path.EndsWith("\same.txt", StringComparison.Ordinal)).ToArray()
            Dim targeted = WimLibBridge.ReadSelectedRows(image, 1, 2, New String() {"\data.txt", "\left.txt", "\right.txt", "\does-not-exist.txt"}, CancellationToken.None)
            Require(targeted.Count = 3 AndAlso Not targeted.ContainsKey("\does-not-exist.txt"), "exact lookup excludes absent path")
            Require(targeted("\left.txt").Status = "Left only" AndAlso targeted("\right.txt").Status = "Right only", "exact lookup handles missing sides")
            Require(targeted("\data.txt").LeftEntry.StoredSha1 = data.StoredSha1 AndAlso targeted("\data.txt").RightEntry.StoredSha1 = changed.StoredSha1, "exact lookup matches index inventory")
            Dim singleSide = WimBatchHash.CompareAsync(image, 1, 2, New WimTreeRow() {targeted("\left.txt")}, True, Nothing, CancellationToken.None).GetAwaiter().GetResult()
            Require(singleSide.ResourcesRead = 1 AndAlso singleSide.Rows(0).Result = "One side verified", "batch verifies a left-only file")
            Dim wrong = New WimDirectoryEntry(data.Name, data.FullPath, False, False, data.Attributes, data.ReparseTag, 4L, data.StoredSha1, data.NamedStreams)
            Dim stale = New WimTreeRow(data.FullPath, wrong, changed, False, False)
            Dim staleResult = WimBatchHash.CompareAsync(image, 1, 2, New WimTreeRow() {stale}, True, Nothing, CancellationToken.None).GetAwaiter().GetResult()
            Require(staleResult.ResourcesRead = 0 AndAlso staleResult.Rows(0).Result.StartsWith("Source mapping changed", StringComparison.Ordinal), "stale selected mapping rejected")
            Dim batch = WimBatchHash.CompareAsync(image, 1, 2, selection, True, Nothing, CancellationToken.None).GetAwaiter().GetResult()
            Require(batch.Rows.Count = 2 AndAlso batch.ResourcesRead = 3 AndAlso batch.CacheHits = 1, "batch reads distinct resources once")
            Require(batch.WorkerRequests = 1 AndAlso Not batch.UsedFallback, "one native worker request for all three unique resources")
            Dim combined = WimFileHash.ComputeBatchAsync(image, New WimHashRequest() {New WimHashRequest(1, binary), New WimHashRequest(2, changed), New WimHashRequest(1, data)}, CancellationToken.None).GetAwaiter().GetResult()
            Require(combined.Count = 3 AndAlso combined(0) = Convert.ToHexString(SHA256.HashData(New Byte() {0, 10, 13, 26, 255, 128, 10})) AndAlso combined(1) = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("xyz"))) AndAlso combined(2) = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("abc"))), "multi-resource binary stream boundaries and index switches")
            Require(batch.Rows.Any(Function(row) row.Path.EndsWith("\data.txt", StringComparison.Ordinal) AndAlso row.Result = "SHA-256 differs"), "batch changed bytes")
            Require(batch.Rows.Any(Function(row) row.Path.EndsWith("\same.txt", StringComparison.Ordinal) AndAlso row.Result = "SHA-256 matches"), "batch matching bytes")
            Require(WimLibBridge.VerifyIntegrity(image, CancellationToken.None) = 2, "native full verification")
            Require(before = Digest(image), "source remains unchanged")
            TestSplit(image, args(2))
            TestSolidEsd(image, args(3))
            TestExport(image, 2, "WIM")
            TestExport(args(2), 1, "SWM")
            TestExport(args(3), 2, "ESD")
            TestMultiExport(image, "WIM")
            TestMultiExport(args(2), "SWM")
            TestMultiExport(args(3), "ESD")
            TestDirectFileEdit(image)
            IndependentWindowGeometrySmoke.Run()
            IndependentUpdateSmoke.Run()
            IndependentUpdateArchiveSmoke.Run()
            IndependentUpdateJournalSmoke.Run()
            IndependentUpdateSlotsSmoke.Run()
            DismMountSmoke.TestRecoveryPolicy()
            DismDriverSmoke.TestFilters()
            DismDriverSmoke.TestComparison()
            DismDriverSmoke.TestStagePolicy()
            DismDriverSmoke.TestCatalogFailures()
            DismCatalogSmoke.TestPackageFailures()
            DismInfDependencySmoke.Run()
            If String.Equals(Environment.GetEnvironmentVariable("TARGET_ARCH"), "x64", StringComparison.OrdinalIgnoreCase) Then
                DismMountSmoke.Run(image)
                DismDriverSmoke.TestNativeOnline()
                DismCatalogSmoke.TestRealCatalog()
            Else
                Console.WriteLine("NOT RUN: privileged mount lifecycle test is restricted to the x64 Windows runner.")
            End If
            Dim rejected As Boolean = False
            Try
                WimLibBridge.VerifyIntegrity(args(1), CancellationToken.None)
            Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is InvalidDataException
                rejected = True
            End Try
            Require(rejected, "corrupt copy rejected")
            Using cancelled As New CancellationTokenSource()
                cancelled.Cancel()
                Dim observed As Boolean = False
                Try
                    WimLibBridge.VerifyIntegrity(image, cancelled.Token)
                Catch ex As OperationCanceledException
                    observed = True
                End Try
                Require(observed, "cancellation honored")
            End Using
        End Sub
    End Module
End Namespace
