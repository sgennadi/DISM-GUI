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

        Sub Main(args As String())
            If WimNativeStreamWorker.TryRun(args) Then Return
            If args.Length <> 2 Then Throw New ArgumentException("Expected fixture and corrupt copy.")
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
