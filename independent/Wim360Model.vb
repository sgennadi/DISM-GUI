Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Collections.ObjectModel

Namespace IndependentDismGui
    Friend NotInheritable Class Wim360Index
        Public ReadOnly Property Index As Integer
        Public ReadOnly Property Values As IReadOnlyDictionary(Of String, String)

        Public Sub New(number As Integer, properties As IDictionary(Of String, String))
            If number < 1 Then Throw New ArgumentOutOfRangeException(NameOf(number))
            Index = number
            Values = New ReadOnlyDictionary(Of String, String)(New Dictionary(Of String, String)(properties, StringComparer.Ordinal))
        End Sub

        Public Function ReadValue(key As String) As String
            Dim value As String = Nothing
            Values.TryGetValue(key, value)
            Return value
        End Function

        Public Overrides Function ToString() As String
            Return Index.ToString() & " - " & If(String.IsNullOrEmpty(ReadValue("Name")), "(unnamed)", ReadValue("Name"))
        End Function
    End Class

    Friend NotInheritable Class Wim360Difference
        Public ReadOnly Property Field As String
        Public ReadOnly Property LeftValue As String
        Public ReadOnly Property RightValue As String
        Public ReadOnly Property Status As String

        Public Sub New(key As String, left As String, right As String)
            Field = key
            LeftValue = left
            RightValue = right
            If String.IsNullOrEmpty(left) AndAlso String.IsNullOrEmpty(right) Then
                Status = "Not recorded"
            ElseIf String.IsNullOrEmpty(left) Then
                Status = "Right only"
            ElseIf String.IsNullOrEmpty(right) Then
                Status = "Left only"
            ElseIf String.Equals(left, right, StringComparison.Ordinal) Then
                Status = "Same"
            Else
                Status = "Different"
            End If
        End Sub
    End Class

    Friend NotInheritable Class Wim360Comparison
        Public Shared Function Compare(left As Wim360Index, right As Wim360Index) As IReadOnlyList(Of Wim360Difference)
            Dim rows As New List(Of Wim360Difference)()
            Dim seen As New HashSet(Of String)(StringComparer.Ordinal)
            For Each key In left.Values.Keys
                If seen.Add(key) Then rows.Add(New Wim360Difference(key, left.ReadValue(key), right.ReadValue(key)))
            Next
            For Each key In right.Values.Keys
                If seen.Add(key) Then rows.Add(New Wim360Difference(key, left.ReadValue(key), right.ReadValue(key)))
            Next
            Return rows.AsReadOnly()
        End Function

        Public Shared Function Matches(row As Wim360Difference, mode As String, query As String) As Boolean
            If mode = "Differences" Then
                If row.Status = "Same" OrElse row.Status = "Not recorded" Then Return False
            ElseIf mode <> "All" AndAlso row.Status <> mode Then
                Return False
            End If
            If String.IsNullOrWhiteSpace(query) Then Return True
            For Each value In New String() {row.Field, row.LeftValue, row.RightValue, row.Status}
                If value IsNot Nothing AndAlso value.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) Then Return True
            Next
            Return False
        End Function
    End Class
End Namespace
