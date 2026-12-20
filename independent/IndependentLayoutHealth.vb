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
    ' auto-load is suppressed for servicing dialogs. The directory browser
    ' loads real read-only fixture rows and checks edit command selection;
    ' no write action is clicked.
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
                Dim critical = TypeOf child Is ButtonBase OrElse TypeOf child Is TextBoxBase OrElse TypeOf child Is ComboBox OrElse TypeOf child Is NumericUpDown OrElse TypeOf child Is DataGridView OrElse TypeOf child Is CheckedListBox
                If critical Then
                    count += 1
                    Dim caption = If(String.IsNullOrWhiteSpace(child.Text), child.GetType().Name, child.Text)
                    If caption.Length > 80 Then caption = caption.Substring(0, 80)
                    Dim allowed = parent.ClientRectangle
                    allowed.Inflate(Pixels(3, dpi), Pixels(3, dpi))
                    If child.Width <= 0 OrElse child.Height <= 0 OrElse Not allowed.Contains(child.Bounds) Then failures.Add("Clipped or outside parent: " & caption & " " & child.Bounds.ToString())
                    If TypeOf child Is ButtonBase Then
                        If DirectCast(child, ButtonBase).UseMnemonic AndAlso child.Text.Contains(" & ", StringComparison.Ordinal) Then failures.Add("Hidden ampersand in button caption: " & caption)
                        Dim preferred = child.GetPreferredSize(Size.Empty)
                        If child.Width + Pixels(4, dpi) < preferred.Width OrElse child.Height + Pixels(4, dpi) < preferred.Height Then failures.Add("Button content smaller than preferred size: " & caption)
                    ElseIf TypeOf child Is ComboBox OrElse TypeOf child Is TextBoxBase Then
                        If child.Width < Pixels(64, dpi) Then failures.Add("Input field too narrow: " & caption)
                    ElseIf TypeOf child Is CheckedListBox Then
                        If child.Width < Pixels(200, dpi) OrElse child.Height < Pixels(64, dpi) Then failures.Add("Export index list viewport too small.")
                    ElseIf TypeOf child Is DataGridView Then
                        Dim grid = DirectCast(child, DataGridView)
                        For Each column As DataGridViewColumn In grid.Columns
                            If Not column.Visible OrElse Not grid.ColumnHeadersVisible Then Continue For
                            Dim preferred = column.GetPreferredWidth(DataGridViewAutoSizeColumnMode.ColumnHeader, True)
                            If column.Width < preferred Then failures.Add("Clipped header: " & column.HeaderText & " width=" & column.Width & " required=" & preferred)
                        Next
                        If child.Width < Pixels(200, dpi) OrElse child.Height < Pixels(64, dpi) Then failures.Add("Grid viewport too small: " & caption)
                    End If
                    ' Native/composite controls own internal children (scrollbars,
                    ' editing widgets, spinner buttons). Do not measure those.
                Else
                    ' A docked layout container can itself exceed the viewport.
                    ' Checking only its children would miss a clipped last button
                    ' even if each child fits inside that oversized container.
                    If TypeOf child Is TableLayoutPanel OrElse TypeOf child Is FlowLayoutPanel Then
                        Dim allowed = parent.ClientRectangle
                        allowed.Inflate(Pixels(3, dpi), Pixels(3, dpi))
                        If child.Width <= 0 OrElse child.Height <= 0 OrElse Not allowed.Contains(child.Bounds) Then failures.Add("Layout container outside parent: " & child.GetType().Name & " " & child.Bounds.ToString())
                    End If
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

        ' A 200% display may be secondary. Query a real HWND on each screen
        ' without altering display configuration, registry or process scaling.
        Private Shared Function FindDisplay(requiredDpi As Integer, writer As TextWriter) As Screen
            Dim selected As Screen = Nothing
            Dim observed As New List(Of String)()
            For Each display In Screen.AllScreens
                Dim area = display.WorkingArea
                If area.Width <= 0 OrElse area.Height <= 0 Then Continue For
                Using probe As New Form() With {.StartPosition = FormStartPosition.Manual, .ShowInTaskbar = False, .FormBorderStyle = FormBorderStyle.None, .AutoScaleMode = AutoScaleMode.None}
                    probe.Bounds = New Rectangle(area.Left + area.Width \ 2, area.Top + area.Height \ 2, 8, 8)
                    Dim dpi = CInt(GetDpiForWindow(probe.Handle))
                    If Not Screen.FromHandle(probe.Handle).Equals(display) Then Continue For
                    observed.Add(dpi.ToString(CultureInfo.InvariantCulture))
                    If dpi = requiredDpi AndAlso selected Is Nothing Then selected = display
                End Using
            Next
            writer.WriteLine("LAYOUT-DISPLAYS|dpi=" & String.Join(",", observed))
            If requiredDpi <> 0 AndAlso selected Is Nothing Then Throw New IOException("LAYOUT-DPI-MISMATCH: required=" & requiredDpi & "; available=" & String.Join(",", observed))
            Return selected
        End Function

        Private Shared Sub Exercise(window As Form, name As String, folder As String, writer As TextWriter, failures As List(Of String), requiredDpi As Integer, display As Screen)
            If display Is Nothing Then
                window.StartPosition = FormStartPosition.CenterScreen
            Else
                Dim area = display.WorkingArea
                window.StartPosition = FormStartPosition.Manual
                window.Location = New Point(area.Left + Math.Max(0, (area.Width - window.Width) \ 2), area.Top + Math.Max(0, (area.Height - window.Height) \ 2))
            End If
            Dim finished As Boolean = False
            Dim failure As Exception = Nothing
            AddHandler window.Shown, Sub(sender, e)
                                         window.BeginInvoke(New Action(Async Sub()
                                                                           Try
                                                                               Dim browser = TryCast(window, WimDirectoryWindow)
                                                                               If browser IsNot Nothing Then
                                                                                   Await browser.PrepareEditLayoutAsync()
                                                                                   writer.WriteLine("WIM-EDIT-UI|selection=PASS|dpi=" & browser.DeviceDpi.ToString(CultureInfo.InvariantCulture))
                                                                               End If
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
                    Dim display = FindDisplay(requiredDpi, writer)
                    Using window As New MainWindow()
                        Exercise(window, "main", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New Wim360Window(image, inventory)
                        Exercise(window, "wim360", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New WimExportSelectionWindow(inventory, 2)
                        Dim selected = window.SelectedIndexes()
                        If selected.Length <> 1 OrElse selected(0) <> 2 Then Throw New IOException("Export picker default selection mismatch.")
                        Exercise(window, "wim-export", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New WimTreeCompareWindow(image, 1, 2)
                        Exercise(window, "tree-compare", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New WimDirectoryWindow(image, 1, False)
                        Exercise(window, "directory", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New DismMountManagerWindow(image, False)
                        Exercise(window, "mount-manager", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New DismDriverInventoryWindow(mount, False)
                        Exercise(window, "driver-inventory", output, writer, failures, requiredDpi, display)
                    End Using
                    Using window As New DismInfScanWindow(mount, "")
                        Exercise(window, "driver-studio", output, writer, failures, requiredDpi, display)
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
