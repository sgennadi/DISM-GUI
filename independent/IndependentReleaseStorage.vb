Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Security
Imports System.Threading

Namespace IndependentDismGui
    ' Retire only authenticated obsolete pairs under the activation lock.
    ' Admission also counts abandoned or unknown storage without deleting it.
    Friend NotInheritable Class IndependentReleaseStorage
        Friend Const MaximumSlotsPerTree As Integer = 8
        Private Const MaximumTreeEntries As Integer = 16384
        Private Const ExpandedSlotLimit As Long = 2147483648L
        Private Const ProofSlotLimit As Long = 1073741824L + 32768L
        Private Const ReserveBytes As Long = 268435456L

        Private Shared Function CountTree(parent As String, expectedArchitecture As String, perSlotLimit As Long, cancellation As CancellationToken) As Integer
            IndependentUpdateAccess.RequireDirectory(parent)
            Dim architectures As New DirectoryInfo(parent)
            Dim count As Integer = 0
            For Each architectureDirectory In architectures.EnumerateFileSystemInfos()
                cancellation.ThrowIfCancellationRequested()
                If Not TypeOf architectureDirectory Is DirectoryInfo OrElse Not String.Equals(architectureDirectory.Name, expectedArchitecture, StringComparison.Ordinal) Then Throw New SecurityException("Unexpected release storage architecture directory.")
                IndependentUpdateAccess.RequireDirectory(architectureDirectory.FullName)
                For Each slot In DirectCast(architectureDirectory, DirectoryInfo).EnumerateFileSystemInfos()
                    cancellation.ThrowIfCancellationRequested()
                    count += 1
                    If count >= MaximumSlotsPerTree Then Throw New IOException("Release storage limit reached. Existing releases and proofs were preserved; inspect retention before another update.")
                    If Not TypeOf slot Is DirectoryInfo Then Throw New SecurityException("Unexpected release storage entry.")
                    Dim todo As New Stack(Of DirectoryInfo)()
                    todo.Push(DirectCast(slot, DirectoryInfo))
                    Dim entries As Integer = 0
                    Dim bytes As Long = 0
                    While todo.Count > 0
                        cancellation.ThrowIfCancellationRequested()
                        Dim folder = todo.Pop()
                        IndependentUpdateAccess.RequireDirectory(folder.FullName)
                        For Each entry In folder.EnumerateFileSystemInfos()
                            cancellation.ThrowIfCancellationRequested()
                            entries += 1
                            If entries > MaximumTreeEntries Then Throw New IOException("Release storage entry limit exceeded; no files removed.")
                            If (entry.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in retained release storage.")
                            If TypeOf entry Is DirectoryInfo Then
                                todo.Push(DirectCast(entry, DirectoryInfo))
                            ElseIf TypeOf entry Is FileInfo Then
                                IndependentUpdateAccess.RequireFile(entry.FullName)
                                Dim length = DirectCast(entry, FileInfo).Length
                                If length < 0 OrElse length > perSlotLimit - bytes Then Throw New IOException("Retained release storage byte limit exceeded; no files removed.")
                                bytes += length
                            Else
                                Throw New SecurityException("Unsupported release storage entry.")
                            End If
                        Next
                    End While
                Next
            Next
            Return count
        End Function

        ' Only the journal's actual preceding confirmed version establishes
        ' the retirement boundary. A migrated journal with no such identity
        ' must not prune. Failed newer trials remain available for diagnosis.
        ' Call while holding the journal lock and verified current payload.
        Friend Shared Sub RetireObsolete(root As String, journal As IndependentUpdateJournal, key As Byte(), cancellation As CancellationToken)
            Dim state = journal.State
            If state.Pending IsNot Nothing OrElse state.PreviousConfirmed Is Nothing Then Return
            cancellation.ThrowIfCancellationRequested()
            IndependentUpdateAccess.RequireDirectory(root, True)
            ' A missing or damaged rollback baseline disables pruning; do
            ' not sacrifice another release to compensate for its loss.
            Try
                Using previous = IndependentUpdateProof.OpenPayload(root, IndependentUpdateState.Initial(state.Architecture, state.PreviousConfirmed), key, cancellation)
                    previous.CheckFileSet(cancellation)
                End Using
            Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is SecurityException OrElse TypeOf ex Is UnauthorizedAccessException OrElse TypeOf ex Is System.Security.Cryptography.CryptographicException
                System.Diagnostics.Trace.TraceWarning("Release retention skipped: previous proof unavailable: " & ex.Message)
                Return
            End Try
            Dim versionRoot = Path.Combine(root, "versions", state.Architecture)
            Dim proofRoot = Path.Combine(root, "proofs", state.Architecture)
            IndependentUpdateAccess.RequireDirectory(Path.GetDirectoryName(versionRoot))
            IndependentUpdateAccess.RequireDirectory(versionRoot)
            IndependentUpdateAccess.RequireDirectory(Path.GetDirectoryName(proofRoot))
            IndependentUpdateAccess.RequireDirectory(proofRoot)
            Dim entries = New DirectoryInfo(versionRoot).EnumerateFileSystemInfos().Take(MaximumSlotsPerTree + 1).ToArray()
            If entries.Length > MaximumSlotsPerTree Then Return
            For Each entry In entries
                cancellation.ThrowIfCancellationRequested()
                Dim obsolete As Version = Nothing
                If Not TypeOf entry Is DirectoryInfo OrElse Not Version.TryParse(entry.Name, obsolete) OrElse obsolete.Build < 0 OrElse obsolete.Revision <> -1 OrElse Not String.Equals(entry.Name, obsolete.ToString(3), StringComparison.Ordinal) OrElse obsolete.CompareTo(state.PreviousConfirmed) >= 0 Then Continue For
                Dim proof = IndependentUpdateProof.ProofDirectory(root, state.Architecture, obsolete)
                Dim asset = "DISM-GUI-Independent-" & obsolete.ToString(3) & "-win-" & state.Architecture & ".zip"
                Dim proofFiles = New String() {"release.json", "release.sig", asset}
                Try
                    ' Exact signature, ZIP hash, PE roles, file set, payload
                    ' hashes, ACLs and reparse checks are identical to normal
                    ' confirmed-slot verification. This does not activate it.
                    Using verified = IndependentUpdateProof.OpenPayload(root, IndependentUpdateState.Initial(state.Architecture, obsolete), key, cancellation)
                        verified.CheckFileSet(cancellation)
                        For Each name In proofFiles
                            IndependentUpdateAccess.RequireFile(Path.Combine(proof, name))
                        Next
                        cancellation.ThrowIfCancellationRequested()
                        ' Keep the proof intact until the entire verified
                        ' executable tree has been removed. An interruption
                        ' leaves a partial/orphan pair, never a new active slot.
                        verified.RemoveVerifiedTree(cancellation)
                    End Using
                    IndependentUpdateAccess.RequireDirectory(proof)
                    Dim actual = New DirectoryInfo(proof).EnumerateFileSystemInfos().Take(4).Select(Function(item) item.Name).OrderBy(Function(name) name, StringComparer.Ordinal).ToArray()
                    If Not actual.SequenceEqual(proofFiles.OrderBy(Function(name) name, StringComparer.Ordinal), StringComparer.Ordinal) Then Throw New SecurityException("Retired proof file set changed.")
                    For Each name In proofFiles
                        IndependentUpdateAccess.RequireFile(Path.Combine(proof, name))
                    Next
                    For Each name In proofFiles
                        File.Delete(Path.Combine(proof, name))
                    Next
                    Directory.Delete(proof, False)
                    System.Diagnostics.Trace.TraceInformation("Retired authenticated obsolete release " & obsolete.ToString(3))
                Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is SecurityException OrElse TypeOf ex Is UnauthorizedAccessException OrElse TypeOf ex Is System.Security.Cryptography.CryptographicException
                    ' Never resume by guessing the missing data: the next
                    ' attempt can only remove a complete authenticated pair.
                    ' Partial, tampered, unknown and locked data count toward
                    ' the unchanged admission cap and need explicit review.
                    System.Diagnostics.Trace.TraceWarning("Release retention preserved or deferred " & entry.Name & ": " & ex.Message)
                End Try
            Next
        End Sub

        Friend Shared Sub RequireCapacity(root As String, state As IndependentUpdateState, candidate As IndependentUpdateManifest, cancellation As CancellationToken)
            cancellation.ThrowIfCancellationRequested()
            If state Is Nothing OrElse candidate Is Nothing OrElse state.Pending IsNot Nothing OrElse candidate.Architecture <> state.Architecture Then Throw New SecurityException("Release storage admission requires a resolved matching journal.")
            IndependentUpdateAccess.RequireDirectory(root, True)
            CountTree(Path.Combine(root, "versions"), state.Architecture, ExpandedSlotLimit, cancellation)
            CountTree(Path.Combine(root, "proofs"), state.Architecture, ProofSlotLimit, cancellation)
            ' Budget both the complete expanded candidate and its independent
            ' signed ZIP proof, plus a modest filesystem/journal reserve.
            ' The temporary download, when present, is already allocated.
            Dim required = ExpandedSlotLimit + candidate.ArchiveLength + ReserveBytes
            Dim volume As New DriveInfo(Path.GetPathRoot(root))
            If volume.AvailableFreeSpace < required Then Throw New IOException("Insufficient free space for the candidate and signed proof. Existing release remains unchanged.")
            cancellation.ThrowIfCancellationRequested()
        End Sub
    End Class
End Namespace
