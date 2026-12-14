Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.Drawing.Imaging
Imports System.Globalization
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Text
Imports System.Windows.Forms

Namespace IndependentDismGui
    ' Opt-in CI geometry/render smoke. These windows use a read-only fixture;
    ' auto-load is suppressed for servicing dialogs. No action is clicked.
    ' It reports real monitor DPI, not an invented high-DPI result.
    Friend NotInheritable Class IndependentLayoutHealth
        <DllImport("user32.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function GetDpiForWindow(hwnd As IntPtr) As UInteger
        End Function

        Private Shared Function Pixels(logical As Integer, dpi As Integer) As Integer
            Return CInt(Math.Round(logical * dpi / 96.0R))
        End Function

        Private Shared Sub CheckControls(parent As Control, dpi As Integer, failures As List(Of String), ByRef count As Integer)
            For Each child As Control In parent.Controls
                If Not child.Visible Then Continue For
                Dim critical = TypeOf child Is ButtonBase OrElse TypeOf child Is TextBoxBase OrElse TypeOf child Is ComboBox OrElse TypeOf child Is NumericUpDown OrElse TypeOf child Is DataGridView
                If critical Then
                    count += 1
                    Dim caption = If(String.IsNullOrWhiteSpace(child.Text), child.GetType().Name, child.Text)
                    If caption.Length > 80 Then caption = caption.Substring(0, 80)
                    Dim allowed = parent.ClientRectangle
                    allowed.Inflate(Pixels(3, dpi), Pixels(3, dpi))
                    If child.Width <= 0 OrElse child.Height <= 0 OrElse Not allowed.Contains(child.Bounds) Then failures.Add("Clipped or outside parent: " & caption & " " & child.Bounds.ToString())
                    If TypeOf child Is ButtonBase Then
                        Dim preferred = child.GetPreferredSize(Size.Empty)
                        If child.Width + Pixels(4, dpi) < preferred.Width OrElse child.Height + Pixels(4, dpi) < preferred.Height Then failures.Add("Button content smaller than preferred size: " & caption)
                    ElseIf TypeOf child Is ComboBox OrElse TypeOf child Is TextBoxBase Then
                        If child.Width < Pixels(64, dpi) Then failures.Add("Input field too narrow: " & caption)
                    ElseIf TypeOf child Is DataGridView Then
                        If child.Width < Pixels(200, dpi) OrElse child.Height < Pixels(64, dpi) Then failures.Add("Grid viewport too small: " & caption)
                    End If
                    ' Native/composite controls own internal children (scrollbars,
                    ' editing widgets, spinner buttons). Do not measure those.
                Else
                    CheckControls(child, dpi, failures, count)
                End If
            Next
        End Sub

        Private Shared Sub Snapshot(window As Form, name As String, phase As String, folder As String, writer As TextWriter, failures As List(Of String), requiredDpi As Integer)
            window.PerformLayout()
            Dim localFailures As New List(Of String)()
            Dim checked As Integer
            Dim dpi = window.DeviceDpi
            Dim nativeDpi = CInt(GetDpiForWindow(window.Handle))
            If nativeDpi <> dpi OrElse dpi < 48 OrElse dpi > 768 Then Throw New IOException("LAYOUT-DPI-MISMATCH: WinForms=" & dpi & "; Windows=" & nativeDpi)
            If requiredDpi <> 0 AndAlso dpi <> requiredDpi Then Throw New IOException("LAYOUT-DPI-MISMATCH: required=" & requiredDpi & "; actual=" & dpi)
            CheckControls(window, dpi, localFailures, checked)
            If checked = 0 Then localFailures.Add("No actionable controls found.")
            Dim screenArea = Screen.FromControl(window).WorkingArea
            If Not screenArea.Contains(window.Bounds) Then localFailures.Add("Window outside monitor working area.")
            Dim output = Path.Combine(folder, name & "-" & phase & ".png")
            If File.Exists(output) Then Throw New IOException("Layout output already exists: " & output)
            ' Render this application window only, never capture the desktop.
            Using canvas As New Bitmap(window.Width, window.Height)
                window.DrawToBitmap(canvas, New Rectangle(Point.Empty, canvas.Size))
                canvas.Save(output, ImageFormat.Png)
            End Using
            writer.WriteLine("LAYOUT|" & name & "|" & phase & "|dpi=" & dpi.ToString(CultureInfo.InvariantCulture) & "|client=" & window.ClientSize.Width.ToString(CultureInfo.InvariantCulture) & "x" & window.ClientSize.Height.ToString(CultureInfo.InvariantCulture) & "|controls=" & checked.ToString(CultureInfo.InvariantCulture) & "|" & If(localFailures.Count = 0, "PASS", "FAIL"))
            For Each message In localFailures
                failures.Add(name & "/" & phase & ": " & message)
                writer.WriteLine("LAYOUT-FAIL: " & failures(failures.Count - 1))
            Next
            writer.Flush()
        End Sub

        Private Shared Sub Exercise(window As Form, name As String, folder As String, writer As TextWriter, failures As List(Of String), requiredDpi As Integer)
            window.StartPosition = FormStartPosition.CenterScreen
            Dim finished As Boolean = False
            Dim failure As Exception = Nothing
            AddHandler window.Shown, Sub(sender, e)
                                         window.BeginInvoke(New Action(Sub()
                                                                           Try
                                                                               Snapshot(window, name, "default", folder, writer, failures, requiredDpi)
                                                                               Dim area = Screen.FromControl(window).WorkingArea
                                                                               window.Size = New Size(Math.Min(area.Width, Pixels(900, window.DeviceDpi)), Math.Min(area.Height, Pixels(540, window.DeviceDpi)))
                                                                               IndependentWindowLayout.FitWorkingArea(window)
                                                                               Snapshot(window, name, "compact", folder, writer, failures, requiredDpi)
                                                                               finished = True
                                                                           Catch ex As Exception
                                                                               failure = ex
                                                                           Finally
                                                                               window.Close()
                                                                           End Try
                                                                       End Sub))
                                     End Sub
            Application.Run(window)
            If failure IsNot Nothing Then Throw New IOException("Layout diagnostic failed for " & name, failure)
            If Not finished Then Throw New IOException("Layout message loop did not complete for " & name)
        End Sub

        Friend Shared Function TryRun(args As String()) As Boolean
            If args.Length = 0 OrElse Not String.Equals(args(0), "--internal-layout-health", StringComparison.Ordinal) Then Return False
            Environment.ExitCode = 1
            Try
                If args.Length <> 3 AndAlso args.Length <> 4 Then Throw New ArgumentException("Expected fixture WIM, existing output directory and optional required real DPI.")
                Dim requiredDpi As Integer = 0
                If args.Length = 4 AndAlso (Not Integer.TryParse(args(3), NumberStyles.None, CultureInfo.InvariantCulture, requiredDpi) OrElse requiredDpi < 48 OrElse requiredDpi > 768) Then Throw New ArgumentException("Required DPI must be 48-768.")
                Dim image = Path.GetFullPath(args(1))
                Dim output = Path.GetFullPath(args(2))
                If Not File.Exists(image) OrElse Not Directory.Exists(output) Then Throw New IOException("Layout test fixture or output directory is missing.")
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException)
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
                Application.EnableVisualStyles()
                Application.SetCompatibleTextRenderingDefault(False)
                Dim inventory = WimLibBridge.ReadInventory(image)
                If inventory.Count < 2 Then Throw New IOException("Two-index read-only fixture required.")
                ' Synthetic UI context only; no actual registration or staging.
                Dim mount As New DismMountRecord(Path.Combine(Path.GetDirectoryName(image), "layout-only-not-mounted"), image, 1UI, 1, 0)
                Dim failures As New List(Of String)()
                Using writer As New StreamWriter(Console.OpenStandardOutput(), New UTF8Encoding(False), 1024, True)
                    Using window As New MainWindow()
                        Exercise(window, "main", output, writer, failures, requiredDpi)
                    End Using
                    Using window As New Wim360Window(image, inventory)
                        Exercise(window, "wim360", output, writer, failures, requiredDpi)
                    End Using
                    Using window As New WimTreeCompareWindow(image, 1, 2)
                        Exercise(window, "tree-compare", output, writer, failures, requiredDpi)
                    End Using
                    Using window As New WimDirectoryWindow(image, 1, False)
                        Exercise(window, "directory", output, writer, failures, requiredDpi)
                    End Using
                    Using window As New DismMountManagerWindow(image, False)
                        Exercise(window, "mount-manager", output, writer, failures, requiredDpi)
                    End Using
                    Using window As New DismDriverInventoryWindow(mount, False)
                        Exercise(window, "driver-inventory", output, writer, failures, requiredDpi)
                    End Using
                    Using window As New DismInfScanWindow(mount, "")
                        Exercise(window, "driver-studio", output, writer, failures, requiredDpi)
                    End Using
                    writer.WriteLine("LAYOUT-SUMMARY|" & If(failures.Count = 0, "PASS", "FAIL") & "|failures=" & failures.Count.ToString(CultureInfo.InvariantCulture))
                    writer.Flush()
                End Using
                If failures.Count <> 0 Then Throw New IOException("Layout checks failed: " & String.Join("; ", failures))
                Environment.ExitCode = 0
            Catch ex As Exception
                Using writer As New StreamWriter(Console.OpenStandardError(), New UTF8Encoding(False), 1024, True)
                    writer.WriteLine(ex.ToString())
                    writer.Flush()
                End Using
            End Try
            Return True
        End Function
    End Class
End Namespace
