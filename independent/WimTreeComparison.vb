Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class WimTreeRow
        Public ReadOnly Property Path As String
        Public ReadOnly Property LeftEntry As WimDirectoryEntry
        Public ReadOnly Property RightEntry As WimDirectoryEntry
        Public ReadOnly Property Status As String

        Public Sub New(path As String, left As WimDirectoryEntry, right As WimDirectoryEntry, leftTruncated As Boolean, rightTruncated As Boolean)
            Me.Path = path
            LeftEntry = left
            RightEntry = right
            If left Is Nothing Then
                Status = If(leftTruncated, "Unknown left", "Right only")
            ElseIf right Is Nothing Then
                Status = If(rightTruncated, "Unknown right", "Left only")
            ElseIf left.Kind <> right.Kind OrElse left.Attributes <> right.Attributes OrElse left.ReparseTag <> right.ReparseTag Then
                Status = "Metadata differs"
            ElseIf left.DefaultSize.HasValue AndAlso right.DefaultSize.HasValue AndAlso left.DefaultSize.Value <> right.DefaultSize.Value Then
                Status = "Size differs"
            ElseIf left.NamedStreams.HasValue AndAlso right.NamedStreams.HasValue AndAlso left.NamedStreams.Value <> right.NamedStreams.Value Then
                Status = "Stream count differs"
            ElseIf Not String.IsNullOrEmpty(left.StoredSha1) AndAlso Not String.IsNullOrEmpty(right.StoredSha1) AndAlso Not String.Equals(left.StoredSha1, right.StoredSha1, StringComparison.Ordinal) Then
                Status = "Stored SHA-1 differs"
            ElseIf left.DefaultSize.HasValue AndAlso right.DefaultSize.HasValue AndAlso Not String.IsNullOrEmpty(left.StoredSha1) AndAlso String.Equals(left.StoredSha1, right.StoredSha1, StringComparison.Ordinal) AndAlso left.NamedStreams.GetValueOrDefault(-1) = 0 AndAlso right.NamedStreams.GetValueOrDefault(-1) = 0 Then
                Status = "Stored SHA-1 matches"
            Else
                Status = "Both - unverified"
            End If
        End Sub
    End Class

    Friend NotInheritable Class WimTreeComparisonResult
        Public ReadOnly Property Rows As IReadOnlyList(Of WimTreeRow)
        Public ReadOnly Property LeftTruncated As Boolean
        Public ReadOnly Property RightTruncated As Boolean

        Public Sub New(rows As IReadOnlyList(Of WimTreeRow), leftTruncated As Boolean, rightTruncated As Boolean)
            Me.Rows = rows
            Me.LeftTruncated = leftTruncated
            Me.RightTruncated = rightTruncated
        End Sub
    End Class

    Friend NotInheritable Class WimTreeComparison
        Private Shared Function IndexEntries(listing As WimDirectoryListing, cancellation As CancellationToken) As Dictionary(Of String, WimDirectoryEntry)
            ' Compare exact WIM paths; do not silently merge case-sensitive siblings.
            Dim result As New Dictionary(Of String, WimDirectoryEntry)(StringComparer.Ordinal)
            For Each entry In listing.Entries
                cancellation.ThrowIfCancellationRequested()
                If Not result.TryAdd(entry.FullPath, entry) Then Throw New InvalidDataException("Duplicate image path: " & entry.FullPath)
            Next
            Return result
        End Function

        Public Shared Function Compare(left As WimDirectoryListing, right As WimDirectoryListing, cancellation As CancellationToken) As WimTreeComparisonResult
            Dim leftByPath = IndexEntries(left, cancellation)
            Dim rightByPath = IndexEntries(right, cancellation)
            Dim keys As New List(Of String)(leftByPath.Keys)
            For Each key In rightByPath.Keys
                cancellation.ThrowIfCancellationRequested()
                If Not leftByPath.ContainsKey(key) Then keys.Add(key)
            Next
            keys.Sort(StringComparer.Ordinal)
            Dim rows As New List(Of WimTreeRow)(keys.Count)
            For Each key In keys
                cancellation.ThrowIfCancellationRequested()
                Dim leftEntry As WimDirectoryEntry = Nothing
                Dim rightEntry As WimDirectoryEntry = Nothing
                leftByPath.TryGetValue(key, leftEntry)
                rightByPath.TryGetValue(key, rightEntry)
                rows.Add(New WimTreeRow(key, leftEntry, rightEntry, left.Truncated, right.Truncated))
            Next
            Return New WimTreeComparisonResult(rows.AsReadOnly(), left.Truncated, right.Truncated)
        End Function
    End Class
End Namespace
