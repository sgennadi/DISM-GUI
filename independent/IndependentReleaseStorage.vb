Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Security
Imports System.Threading

Namespace IndependentDismGui
    ' Non-destructive admission guard. Count both complete versions and
    ' abandoned staging/proof folders. Never infer deletion eligibility
    ' from names, age or numerical version ordering.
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
