Option Strict On
Imports System
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Reflection
Imports System.Runtime.InteropServices
Imports System.Text
Imports System.Windows.Forms

Namespace IndependentDismGui
    ' Internal, bounded-by-caller diagnostic mode. No mount, staging,
    ' update activation, settings change or user image access.
    Friend NotInheritable Class IndependentStartupHealth
        Friend Const Argument As String = "--internal-startup-health"
        Friend Const SessionArgument As String = "--internal-launch-session"

        Private Shared Sub WriteReady(challenge As String, dpi As Integer)
            Dim version = Assembly.GetExecutingAssembly().GetName().Version
            Dim architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            Using writer As New StreamWriter(Console.OpenStandardOutput(), New UTF8Encoding(False), 1024, True)
                writer.WriteLine("READY|" & challenge & "|" & architecture & "|" & version.ToString() & "|" & dpi.ToString(CultureInfo.InvariantCulture))
                writer.Flush()
            End Using
        End Sub

        Friend Shared Function TryRun(args As String()) As Boolean
            If args.Length = 0 Then Return False
            Dim keepRunning = String.Equals(args(0), SessionArgument, StringComparison.Ordinal)
            If Not keepRunning AndAlso Not String.Equals(args(0), Argument, StringComparison.Ordinal) Then Return False
            Environment.ExitCode = 1
            Try
                If args.Length <> 2 OrElse args(1).Length <> 64 OrElse Not args(1).All(Function(ch) Uri.IsHexDigit(ch)) Then Throw New ArgumentException("Invalid health challenge.")
                WimLibBridge.CheckRuntime()
                ' Native DISM inventory is read-only. Its availability is part
                ' of this VM/launcher diagnostic, not an elevation request.
                Dim mounts = DismNativeInventory.GetMountRecords()
                If mounts Is Nothing Then Throw New IOException("No DISM inventory result.")
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException)
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
                Application.EnableVisualStyles()
                Application.SetCompatibleTextRenderingDefault(False)
                Dim dpi As Integer = 0
                Dim responded As Boolean = False
                Using main As New MainWindow()
                    AddHandler main.Shown, Sub(sender, e)
                                               main.BeginInvoke(New Action(Sub()
                                                                               If Not main.IsHandleCreated OrElse Not main.Visible OrElse main.ClientSize.Width <= 0 OrElse main.ClientSize.Height <= 0 Then Throw New InvalidOperationException("Main window did not become usable.")
                                                                               dpi = main.DeviceDpi
                                                                               If dpi < 48 OrElse dpi > 768 Then Throw New InvalidOperationException("Invalid main-window DPI.")
                                                                               If keepRunning Then WriteReady(args(1), dpi)
                                                                               responded = True
                                                                               If Not keepRunning Then main.Close()
                                                                           End Sub))
                                           End Sub
                    Application.Run(main)
                End Using
                If Not responded Then Throw New InvalidOperationException("Main-window message loop did not respond.")
                If Not keepRunning Then WriteReady(args(1), dpi)
                Environment.ExitCode = 0
            Catch ex As Exception
                Using writer As New StreamWriter(Console.OpenStandardError(), New UTF8Encoding(False), 1024, True)
                    writer.WriteLine("Startup health failed: " & ex.GetType().Name & ": " & ex.Message)
                    writer.Flush()
                End Using
            End Try
            Return True
        End Function
    End Class
End Namespace
