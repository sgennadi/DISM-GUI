Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Text

Namespace IndependentDismGui
    Friend NotInheritable Class WimStreamPath
        Public ReadOnly Property ImageIndex As Integer
        Public ReadOnly Property ImagePath As String

        Public Sub New(index As Integer, path As String)
            ImageIndex = index
            ImagePath = path
        End Sub
    End Class

    Friend Module WimNativeStreamWorker
        Friend Const WorkerArgument As String = "--internal-wim-stream"
        Friend Const BatchArgument As String = "--internal-wim-stream-batch"
        Friend Const DirectoryArgument As String = "--internal-wim-directory"
        Friend Const MaxRequests As Integer = 200
        Private Const MaxEncodedPathLength As Integer = 262144

        Private Function ParseIndex(value As String) As Integer
            Dim number As Integer
            If Not Integer.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, number) OrElse number < 1 Then Throw New ArgumentException("Invalid native worker index.")
            Return number
        End Function

        Private Function ReadManifest() As IReadOnlyList(Of WimStreamPath)
            If Not Console.IsInputRedirected Then Throw New InvalidOperationException("Batch worker requires redirected stdin.")
            Dim count = ParseIndex(Console.In.ReadLine())
            If count > MaxRequests Then Throw New InvalidDataException("Too many batch requests.")
            Dim requests As New List(Of WimStreamPath)(count)
            Dim utf8 As New UTF8Encoding(False, True)
            For i As Integer = 1 To count
                Dim line = Console.In.ReadLine()
                If line Is Nothing OrElse line.Length > MaxEncodedPathLength Then Throw New InvalidDataException("Invalid stream manifest record.")
                Dim separator = line.IndexOf(":"c)
                If separator < 1 Then Throw New InvalidDataException("Invalid stream manifest record.")
                Dim index = ParseIndex(line.Substring(0, separator))
                Dim path = utf8.GetString(Convert.FromBase64String(line.Substring(separator + 1)))
                requests.Add(New WimStreamPath(index, path))
            Next
            If Console.In.ReadLine() IsNot Nothing Then Throw New InvalidDataException("Unexpected trailing manifest data.")
            Return requests.AsReadOnly()
        End Function

        Public Function TryRun(args As String()) As Boolean
            If args.Length = 0 Then Return False
            Dim isSingle = String.Equals(args(0), WorkerArgument, StringComparison.Ordinal)
            Dim batch = String.Equals(args(0), BatchArgument, StringComparison.Ordinal)
            Dim directory = String.Equals(args(0), DirectoryArgument, StringComparison.Ordinal)
            If Not isSingle AndAlso Not batch AndAlso Not directory Then Return False
            Environment.ExitCode = 1
            Try
                If isSingle Then
                    If args.Length <> 4 Then Throw New ArgumentException("Invalid native worker arguments.")
                    WimLibBridge.StreamDefaultFile(args(1), ParseIndex(args(2)), args(3))
                ElseIf directory Then
                    If args.Length <> 3 Then Throw New ArgumentException("Invalid directory worker arguments.")
                    WimLibBridge.ServeDirectorySession(args(1), ParseIndex(args(2)))
                Else
                    If args.Length <> 2 Then Throw New ArgumentException("Invalid batch worker arguments.")
                    WimLibBridge.StreamDefaultFiles(args(1), ReadManifest())
                End If
                Environment.ExitCode = 0
            Catch ex As Exception
                Console.Error.WriteLine(ex.Message)
            End Try
            Return True
        End Function
    End Module
End Namespace
