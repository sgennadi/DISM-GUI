Option Strict On
Imports System
Imports System.Globalization

Namespace IndependentDismGui
    Friend Module WimNativeStreamWorker
        Friend Const WorkerArgument As String = "--internal-wim-stream"

        Public Function TryRun(args As String()) As Boolean
            If args.Length = 0 OrElse Not String.Equals(args(0), WorkerArgument, StringComparison.Ordinal) Then Return False
            Environment.ExitCode = 1
            Try
                Dim index As Integer
                If args.Length <> 4 OrElse Not Integer.TryParse(args(2), NumberStyles.None, CultureInfo.InvariantCulture, index) OrElse index < 1 Then Throw New ArgumentException("Invalid native worker arguments.")
                WimLibBridge.StreamDefaultFile(args(1), index, args(3))
                Environment.ExitCode = 0
            Catch ex As Exception
                Console.Error.WriteLine(ex.Message)
            End Try
            Return True
        End Function
    End Module
End Namespace
