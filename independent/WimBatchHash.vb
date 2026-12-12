Option Strict On
Imports System
Imports System.IO
Imports System.Collections.Generic
Imports System.Threading
Imports System.Threading.Tasks

Namespace IndependentDismGui
    Friend NotInheritable Class WimBatchHashRow
        Public ReadOnly Property Path As String
        Public ReadOnly Property LeftHash As String
        Public ReadOnly Property RightHash As String
        Public ReadOnly Property Result As String

        Public Sub New(path As String, left As String, right As String, result As String)
            Me.Path = path
            LeftHash = left
            RightHash = right
            Me.Result = result
        End Sub
    End Class

    Friend NotInheritable Class WimBatchHashResult
        Public ReadOnly Property Rows As IReadOnlyList(Of WimBatchHashRow)
        Public ReadOnly Property ResourcesRead As Integer
        Public ReadOnly Property CacheHits As Integer
        Public ReadOnly Property WorkerRequests As Integer
        Public ReadOnly Property UsedFallback As Boolean
        Public Sub New(rows As IReadOnlyList(Of WimBatchHashRow), reads As Integer, hits As Integer, Optional workerRequests As Integer = 0, Optional usedFallback As Boolean = False)
            Me.Rows = rows
            ResourcesRead = reads
            CacheHits = hits
            Me.WorkerRequests = workerRequests
            Me.UsedFallback = usedFallback
        End Sub
    End Class

    Friend NotInheritable Class WimBatchHash
        Public Const MaxRows As Integer = 100

        Private Shared Function Eligible(entry As WimDirectoryEntry) As Boolean
            Return entry IsNot Nothing AndAlso Not entry.IsDirectory AndAlso Not entry.IsReparsePoint AndAlso (entry.Attributes And &H4000) = 0 AndAlso entry.DefaultSize.HasValue AndAlso entry.DefaultSize.Value >= 0 AndAlso Not String.IsNullOrEmpty(entry.StoredSha1)
        End Function

        Private Shared Function SameResource(previous As WimDirectoryEntry, current As WimDirectoryEntry) As Boolean
            If previous Is Nothing OrElse current Is Nothing Then Return previous Is Nothing AndAlso current Is Nothing
            Return String.Equals(previous.FullPath, current.FullPath, StringComparison.Ordinal) AndAlso previous.Attributes = current.Attributes AndAlso previous.ReparseTag = current.ReparseTag AndAlso Nullable.Equals(previous.DefaultSize, current.DefaultSize) AndAlso String.Equals(previous.StoredSha1, current.StoredSha1, StringComparison.OrdinalIgnoreCase) AndAlso Nullable.Equals(previous.NamedStreams, current.NamedStreams)
        End Function

        Private Shared Function ResourceKey(entry As WimDirectoryEntry) As String
            Return entry.StoredSha1.ToUpperInvariant() & ":" & entry.SizeText
        End Function

        Private Shared Sub AddRequest(index As Integer, entry As WimDirectoryEntry, requests As List(Of WimHashRequest), keys As HashSet(Of String))
            If Eligible(entry) AndAlso keys.Add(ResourceKey(entry)) Then requests.Add(New WimHashRequest(index, entry))
        End Sub

        Private Shared Async Function ReadResource(image As String, index As Integer, entry As WimDirectoryEntry, cache As Dictionary(Of String, String), unreadPreloaded As HashSet(Of String), counts As Integer(), cancellation As CancellationToken) As Task(Of String)
            cancellation.ThrowIfCancellationRequested()
            If Not Eligible(entry) Then Return ""
            ' Within one read-locked archive set the stored SHA-1
            ' identifies its resource. Never share this cache across archives.
            Dim key = ResourceKey(entry)
            Dim digest As String = Nothing
            If cache.TryGetValue(key, digest) Then
                If Not unreadPreloaded.Remove(key) Then counts(1) += 1
                Return digest
            End If
            counts(2) += 1
            digest = Await WimFileHash.ComputeAsync(image, index, entry, cancellation).ConfigureAwait(False)
            cache.Add(key, digest)
            counts(0) += 1
            Return digest
        End Function

        Public Shared Async Function CompareAsync(image As String, leftIndex As Integer, rightIndex As Integer, selected As IReadOnlyList(Of WimTreeRow), recursive As Boolean, progress As IProgress(Of Integer), cancellation As CancellationToken, Optional resourceProgress As IProgress(Of String) = Nothing) As Task(Of WimBatchHashResult)
            If selected Is Nothing OrElse selected.Count = 0 OrElse selected.Count > MaxRows Then Throw New ArgumentException("Select 1 to " & MaxRows & " rows.")
            cancellation.ThrowIfCancellationRequested()
            Dim absolutePath = Path.GetFullPath(image)
            Dim rows As New List(Of WimBatchHashRow)()
            Dim cache As New Dictionary(Of String, String)(StringComparer.Ordinal)
            Dim counts(2) As Integer
            Dim unreadPreloaded As New HashSet(Of String)(StringComparer.Ordinal)
            Dim usedFallback As Boolean = False
            ' Refresh path/resource mappings while preventing external writes.
            Using guard As New WimReadArchive(absolutePath)
                Dim wanted As New List(Of String)(selected.Count)
                For Each row In selected
                    wanted.Add(row.Path)
                Next
                Dim found = Await Task.Run(Function() WimLibBridge.ReadSelectedRows(absolutePath, leftIndex, rightIndex, wanted.AsReadOnly(), cancellation), cancellation).ConfigureAwait(False)
                ' Prepare a unique resource list only from revalidated mappings.
                Dim requests As New List(Of WimHashRequest)()
                Dim keys As New HashSet(Of String)(StringComparer.Ordinal)
                For Each previous In selected
                    cancellation.ThrowIfCancellationRequested()
                    Dim current As WimTreeRow = Nothing
                    If found.TryGetValue(previous.Path, current) AndAlso SameResource(previous.LeftEntry, current.LeftEntry) AndAlso SameResource(previous.RightEntry, current.RightEntry) Then
                        AddRequest(leftIndex, current.LeftEntry, requests, keys)
                        AddRequest(rightIndex, current.RightEntry, requests, keys)
                    End If
                Next
                If requests.Count > 0 Then
                    Try
                        counts(2) += 1
                        If resourceProgress IsNot Nothing Then resourceProgress.Report("Reading 0/" & requests.Count & " unique resources")
                        Dim digests = Await WimFileHash.ComputeBatchAsync(absolutePath, requests.AsReadOnly(), cancellation, Sub(done)
                                                                                                                               If resourceProgress IsNot Nothing Then resourceProgress.Report("Reading " & done & "/" & requests.Count & " unique resources")
                                                                                                                           End Sub).ConfigureAwait(False)
                        If digests.Count <> requests.Count Then Throw New InvalidDataException("Incomplete native hash batch.")
                        For i As Integer = 0 To requests.Count - 1
                            Dim key = ResourceKey(requests(i).Entry)
                            cache.Add(key, digests(i))
                            unreadPreloaded.Add(key)
                        Next
                        counts(0) = requests.Count
                    Catch ex As OperationCanceledException
                        Throw
                    Catch ex As Exception
                        cancellation.ThrowIfCancellationRequested()
                        cache.Clear()
                        unreadPreloaded.Clear()
                        counts(0) = 0
                        usedFallback = True
                        If resourceProgress IsNot Nothing Then resourceProgress.Report("Batch read failed; retrying selected resources individually.")
                    End Try
                End If
                For Each previous In selected
                    cancellation.ThrowIfCancellationRequested()
                    Dim row As WimTreeRow = Nothing
                    If Not found.TryGetValue(previous.Path, row) OrElse Not SameResource(previous.LeftEntry, row.LeftEntry) OrElse Not SameResource(previous.RightEntry, row.RightEntry) Then
                        rows.Add(New WimBatchHashRow(previous.Path, "", "", "Source mapping changed or unavailable; rescan"))
                    ElseIf Not Eligible(row.LeftEntry) AndAlso Not Eligible(row.RightEntry) Then
                        rows.Add(New WimBatchHashRow(row.Path, "", "", "No eligible default stream"))
                    Else
                        Dim left As String = ""
                        Dim right As String = ""
                        Try
                            left = Await ReadResource(absolutePath, leftIndex, row.LeftEntry, cache, unreadPreloaded, counts, cancellation).ConfigureAwait(False)
                            right = Await ReadResource(absolutePath, rightIndex, row.RightEntry, cache, unreadPreloaded, counts, cancellation).ConfigureAwait(False)
                            Dim result = If(left.Length = 0 OrElse right.Length = 0, "One side verified", If(String.Equals(left, right, StringComparison.Ordinal), "SHA-256 matches", "SHA-256 differs"))
                            rows.Add(New WimBatchHashRow(row.Path, left, right, result))
                        Catch ex As OperationCanceledException
                            Throw
                        Catch ex As Exception
                            rows.Add(New WimBatchHashRow(row.Path, left, right, "Read failed: " & ex.Message))
                        End Try
                    End If
                    If progress IsNot Nothing Then progress.Report(rows.Count)
                Next
            End Using
            cancellation.ThrowIfCancellationRequested()
            Return New WimBatchHashResult(rows.AsReadOnly(), counts(0), counts(1), counts(2), usedFallback)
        End Function
    End Class
End Namespace
