Imports System
Imports System.Diagnostics
Imports System.Drawing
Imports System.IO
Imports System.Threading.Tasks
Imports System.Threading
Imports System.Security.Cryptography
Imports System.Windows.Forms

Namespace IndependentDismGui
    Public NotInheritable Class MainWindow
        Inherits Form

        Private ReadOnly imagePath As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Select a WIM, ESD or first SWM part"}
        Private ReadOnly output As New TextBox() With {.Dock = DockStyle.Fill, .Multiline = True, .ReadOnly = True, .ScrollBars = ScrollBars.Both, .WordWrap = False}
        Private ReadOnly inspectButton As New Button() With {.Text = "Inspect image", .AutoSize = True}
        Private ReadOnly engine As New ComboBox() With {.DropDownStyle = ComboBoxStyle.DropDownList, .Dock = DockStyle.Fill}
        Private ReadOnly mountManagerButton As New Button() With {.Text = "Mount Manager", .AutoSize = True}
        Private ReadOnly mountsButton As New Button() With {.Text = "Mounted images", .AutoSize = True}
        Private ReadOnly browseButton As New Button() With {.Text = "Browse...", .AutoSize = True}
        Private ReadOnly wim360Button As New Button() With {.Text = "WIM 360", .AutoSize = True}
        Private ReadOnly verifyButton As New Button() With {.Text = "Verify / SHA-256", .AutoSize = True}
        Private verificationCancellation As CancellationTokenSource
        Private ReadOnly copyButton As New Button() With {.Text = "Copy output", .AutoSize = True}
        Private ReadOnly status As New Label() With {.Text = "Ready. Read-only image inspection.", .Dock = DockStyle.Fill, .AutoEllipsis = True}

        Public Sub New()
            Text = "DISM GUI Independent - .NET 11"
            MinimumSize = New Size(720, 460)
            Size = New Size(1000, 680)
            StartPosition = FormStartPosition.CenterScreen
            AutoScaleMode = AutoScaleMode.Dpi

            Dim root As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 3, .Padding = New Padding(12)}
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Dim controls As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 5, .AutoSize = True}
            controls.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
            controls.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            controls.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            controls.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            controls.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 110))
            engine.Items.AddRange(New Object() {"Auto", "DISM API", "DISM.exe", "wimlib"})
            engine.SelectedIndex = 0
            controls.Controls.Add(imagePath, 0, 0)
            controls.Controls.Add(browseButton, 1, 0)
            controls.Controls.Add(inspectButton, 2, 0)
            controls.Controls.Add(mountsButton, 3, 0)
            controls.Controls.Add(engine, 4, 0)
            root.Controls.Add(controls, 0, 0)
            root.Controls.Add(output, 0, 1)
            Dim footer As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 5}
            footer.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
            footer.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            footer.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            footer.Controls.Add(status, 0, 0)
            footer.Controls.Add(wim360Button, 1, 0)
            footer.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            footer.Controls.Add(verifyButton, 2, 0)
            footer.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            footer.Controls.Add(mountManagerButton, 3, 0)
            footer.Controls.Add(copyButton, 4, 0)
            root.Controls.Add(footer, 0, 2)
            AddHandler copyButton.Click, Sub(sender, e)
                                             If output.TextLength > 0 Then
                                                 Try
                                                     Clipboard.SetText(output.Text)
                                                 Catch ex As System.Runtime.InteropServices.ExternalException
                                                     MessageBox.Show(Me, "Clipboard unavailable. Try again.")
                                                 End Try
                                             End If
                                         End Sub
            Me.Controls.Add(root)
            IndependentWindowLayout.Attach(Me)
            AddHandler browseButton.Click, AddressOf BrowseImage
            AddHandler inspectButton.Click, AddressOf InspectImage
            AddHandler mountsButton.Click, AddressOf InspectMounts
            AddHandler mountManagerButton.Click, AddressOf OpenMountManager
            AddHandler wim360Button.Click, AddressOf OpenWim360
            AddHandler verifyButton.Click, AddressOf OpenVerification
            AddHandler FormClosing, AddressOf CancelVerificationOnClose
        End Sub

        Private Sub OpenMountManager(sender As Object, e As EventArgs)
            Using dialog As New DismMountManagerWindow(imagePath.Text.Trim())
                dialog.ShowDialog(Me)
            End Using
            status.Text = "Mount Manager closed. Refresh inspection if the image was changed."
            output.Clear()
        End Sub

        Private Shared Function IsSupportedImage(path As String) As Boolean
            Dim ext = IO.Path.GetExtension(path)
            Return String.Equals(ext, ".wim", StringComparison.OrdinalIgnoreCase) OrElse String.Equals(ext, ".esd", StringComparison.OrdinalIgnoreCase) OrElse String.Equals(ext, ".swm", StringComparison.OrdinalIgnoreCase)
        End Function

        Private Sub BrowseImage(sender As Object, e As EventArgs)
            Using dialog As New OpenFileDialog() With {.Filter = "Windows images|*.wim;*.esd;*.swm|All files|*.*", .CheckFileExists = True}
                If dialog.ShowDialog(Me) = DialogResult.OK Then imagePath.Text = dialog.FileName
            End Using
        End Sub

        Private Async Sub InspectImage(sender As Object, e As EventArgs)
            Dim selected = imagePath.Text.Trim()
            If Not IsSupportedImage(selected) Then
                MessageBox.Show(Me, "Select a WIM, ESD or first SWM part.")
                Return
            End If
            If Not File.Exists(selected) Then
                MessageBox.Show(Me, "Select an existing image file.", "Image not found", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                Return
            End If
            Dim mode = CStr(engine.SelectedItem)
            inspectButton.Enabled = False
            mountsButton.Enabled = False
            mountManagerButton.Enabled = False
            wim360Button.Enabled = False
            verifyButton.Enabled = False
            engine.Enabled = False
            browseButton.Enabled = False
            imagePath.ReadOnly = True
            status.Text = "Inspecting image..."
            Try
                Dim result = Await Task.Run(Function() InspectWithEngine(selected, mode))
                output.Text = result
                status.Text = "Inspection finished."
            Catch ex As Exception
                output.Text = ex.ToString()
                status.Text = "Inspection failed."
            Finally
                inspectButton.Enabled = True
                mountsButton.Enabled = True
                mountManagerButton.Enabled = True
                wim360Button.Enabled = True
                verifyButton.Enabled = True
                engine.Enabled = True
                browseButton.Enabled = True
                imagePath.ReadOnly = False
            End Try
        End Sub

        Private Async Sub InspectMounts(sender As Object, e As EventArgs)
            mountsButton.Enabled = False
            mountManagerButton.Enabled = False
            wim360Button.Enabled = False
            verifyButton.Enabled = False
            inspectButton.Enabled = False
            status.Text = "Inspecting mounted images..."
            Try
                Dim mode = CStr(engine.SelectedItem)
                output.Text = Await Task.Run(Function() ReadMountedInventory(mode))
                status.Text = "Mounted-image inventory finished."
            Catch ex As Exception
                output.Text = ex.ToString()
                status.Text = "Mounted-image inventory failed."
            Finally
                mountsButton.Enabled = True
                mountManagerButton.Enabled = True
                wim360Button.Enabled = True
                verifyButton.Enabled = True
                inspectButton.Enabled = True
            End Try
        End Sub

        Private Async Sub OpenWim360(sender As Object, e As EventArgs)
            Dim selected = imagePath.Text.Trim()
            If Not File.Exists(selected) OrElse (Not IsSupportedImage(selected)) Then
                MessageBox.Show(Me, "Select an existing WIM, ESD or first SWM part.", "WIM 360", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Return
            End If
            inspectButton.Enabled = False
            mountsButton.Enabled = False
            mountManagerButton.Enabled = False
            wim360Button.Enabled = False
            verifyButton.Enabled = False
            browseButton.Enabled = False
            engine.Enabled = False
            imagePath.ReadOnly = True
            status.Text = "Reading WIM 360 metadata with wimlib..."
            Try
                Dim inventory = Await Task.Run(Function() WimLibBridge.ReadInventory(selected))
                If IsDisposed OrElse Disposing Then Return
                Using dialog As New Wim360Window(selected, inventory)
                    dialog.ShowDialog(Me)
                End Using
                status.Text = "WIM 360 inspection finished."
            Catch ex As Exception
                If Not IsDisposed AndAlso Not Disposing Then
                    MessageBox.Show(Me, ex.Message, "WIM 360 metadata unavailable", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                    status.Text = "WIM 360 requires the matching wimlib DLL."
                End If
            Finally
                If Not IsDisposed AndAlso Not Disposing Then
                    inspectButton.Enabled = True
                    mountsButton.Enabled = True
                    mountManagerButton.Enabled = True
                    wim360Button.Enabled = True
                verifyButton.Enabled = True
                    browseButton.Enabled = True
                    engine.Enabled = True
                    imagePath.ReadOnly = False
                End If
            End Try
        End Sub

        Private Sub CancelVerificationOnClose(sender As Object, e As FormClosingEventArgs)
            If verificationCancellation Is Nothing Then Return
            e.Cancel = True
            verificationCancellation.Cancel()
            status.Text = "Cancelling verification before closing..."
        End Sub

        Private Async Sub OpenVerification(sender As Object, e As EventArgs)
            If verificationCancellation IsNot Nothing Then
                verificationCancellation.Cancel()
                verifyButton.Enabled = False
                status.Text = "Cancelling verification..."
                Return
            End If
            Dim selected = imagePath.Text.Trim()
            If Not File.Exists(selected) OrElse (Not IsSupportedImage(selected)) Then
                MessageBox.Show(Me, "Select an existing WIM, ESD or first SWM part.", "Verify image", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Return
            End If
            Dim choice = MessageBox.Show(Me, "Yes: verify WIM resources and the integrity table, if present, using wimlib." & Environment.NewLine & "No: calculate the SHA-256 fingerprint of each physical archive file." & Environment.NewLine & "Cancel: do not run either operation.", "Verification mode", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question)
            If choice = DialogResult.Cancel Then Return
            Dim tokenSource As New CancellationTokenSource()
            verificationCancellation = tokenSource
            inspectButton.Enabled = False
            mountsButton.Enabled = False
            mountManagerButton.Enabled = False
            wim360Button.Enabled = False
            engine.Enabled = False
            browseButton.Enabled = False
            imagePath.ReadOnly = True
            verifyButton.Text = "Cancel verify"
            output.Clear()
            status.Text = If(choice = DialogResult.Yes, "Verifying WIM resources...", "Calculating archive SHA-256...")
            Try
                Dim result As String
                If choice = DialogResult.Yes Then
                    Dim count = Await Task.Run(Function() WimLibBridge.VerifyIntegrity(selected, tokenSource.Token))
                    result = "WIM resource verification passed." & Environment.NewLine & "Image indexes: " & count & Environment.NewLine & "The WIM integrity table was checked if present." & Environment.NewLine & "This is not a trusted-source authenticity check."
                Else
                    result = Await ComputeArchiveHashAsync(selected, tokenSource.Token)
                End If
                tokenSource.Token.ThrowIfCancellationRequested()
                output.Text = "Source: " & selected & Environment.NewLine & result
                status.Text = "Verification operation finished."
            Catch ex As OperationCanceledException
                output.Text = "Cancelled. No verification result retained."
                status.Text = "Cancelled."
            Catch ex As Exception
                output.Text = ex.ToString()
                status.Text = "Verification failed."
            Finally
                verificationCancellation = Nothing
                tokenSource.Dispose()
                inspectButton.Enabled = True
                mountsButton.Enabled = True
                mountManagerButton.Enabled = True
                wim360Button.Enabled = True
                engine.Enabled = True
                browseButton.Enabled = True
                imagePath.ReadOnly = False
                verifyButton.Text = "Verify / SHA-256"
                verifyButton.Enabled = True
            End Try
        End Sub

        Private Shared Async Function ComputeArchiveHashAsync(image As String, cancellation As CancellationToken) As Task(Of String)
            Dim report As New System.Text.StringBuilder()
            Using archive As New WimReadArchive(image)
                For Each partPath In archive.Paths
                    cancellation.ThrowIfCancellationRequested()
                    Using stream As New FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous Or FileOptions.SequentialScan)
                        Dim digest = Await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(False)
                        report.AppendLine(Path.GetFileName(partPath) & " SHA-256: " & Convert.ToHexString(digest))
                    End Using
                Next
            End Using
            cancellation.ThrowIfCancellationRequested()
            report.Append("Physical archive fingerprints only; no comparison against expected hashes or file-level verification.")
            Return report.ToString()
        End Function

        Private Shared Function ReadMountedInventory(mode As String) As String
            If mode = "DISM.exe" Then Return "Engine: DISM.exe" & Environment.NewLine & RunDism("/Get-MountedWimInfo")
            Try
                Return "Engine: Microsoft DISM API" & Environment.NewLine & DismNativeInventory.ReadMounts()
            Catch ex As Exception When mode <> "DISM API" AndAlso IsInventoryFailure(ex)
                Return "Engine: DISM.exe (read-only fallback)" & Environment.NewLine & "DISM API unavailable: " & ex.Message & Environment.NewLine & RunDism("/Get-MountedWimInfo")
            End Try
        End Function

        Private Shared Function IsInventoryFailure(ex As Exception) As Boolean
            Return TypeOf ex Is IOException OrElse TypeOf ex Is InvalidDataException OrElse TypeOf ex Is DllNotFoundException OrElse TypeOf ex Is EntryPointNotFoundException OrElse TypeOf ex Is BadImageFormatException OrElse TypeOf ex Is TimeoutException OrElse TypeOf ex Is InvalidOperationException OrElse TypeOf ex Is System.ComponentModel.Win32Exception
        End Function

        Private Shared Function ReadMicrosoftImage(image As String, allowFallback As Boolean) As String
            Try
                Return "Engine: Microsoft DISM API" & Environment.NewLine & DismNativeInventory.ReadImage(image)
            Catch ex As Exception When allowFallback AndAlso IsInventoryFailure(ex)
                Return "Engine: DISM.exe (read-only fallback)" & Environment.NewLine & "DISM API unavailable: " & ex.Message & Environment.NewLine & RunDism("/Get-WimInfo", "/WimFile:" & image)
            End Try
        End Function

        Private Shared Function InspectWithEngine(image As String, mode As String) As String
            If String.Equals(Path.GetExtension(image), ".swm", StringComparison.OrdinalIgnoreCase) Then
                If mode = "DISM API" OrElse mode = "DISM.exe" Then Throw New NotSupportedException("Select Auto or wimlib for split SWM inspection.")
                Return "Engine: wimlib (complete SWM set)" & Environment.NewLine & WimLibBridge.ReadMetadata(image)
            End If
            If mode = "wimlib" Then Return "Engine: wimlib (image XML metadata)" & Environment.NewLine & WimLibBridge.ReadMetadata(image)
            If mode = "DISM API" Then Return ReadMicrosoftImage(image, False)
            If mode = "DISM.exe" Then Return "Engine: DISM.exe" & Environment.NewLine & RunDism("/Get-WimInfo", "/WimFile:" & image)
            Dim native As String
            Try
                native = WimLibBridge.ReadMetadata(image)
            Catch ex As Exception When IsInventoryFailure(ex)
                Return "wimlib unavailable: " & ex.Message & Environment.NewLine & ReadMicrosoftImage(image, True)
            End Try
            ' Keep the native XML inventory even if the complementary Microsoft
            ' reader is unavailable. Do not misreport the native read as failed.
            Try
                Return "Engine: wimlib (XML metadata)" & Environment.NewLine & native & Environment.NewLine & ReadMicrosoftImage(image, True)
            Catch ex As Exception When IsInventoryFailure(ex)
                Return "Engine: wimlib (XML metadata)" & Environment.NewLine & native & Environment.NewLine & "Microsoft inventory unavailable: " & ex.Message
            End Try
        End Function

        Private Shared Function RunDism(ParamArray arguments As String()) As String
            Dim start As New ProcessStartInfo() With {
                .FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), If(Environment.Is64BitOperatingSystem AndAlso Not Environment.Is64BitProcess, "Sysnative", "System32"), "dism.exe"),
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }
            start.ArgumentList.Add("/English")
            For Each argument In arguments
                start.ArgumentList.Add(argument)
            Next
            Using proc As New Process() With {.StartInfo = start}
                If Not proc.Start() Then Throw New InvalidOperationException("DISM failed to start.")
                Dim stdoutTask = proc.StandardOutput.ReadToEndAsync()
                Dim stderrTask = proc.StandardError.ReadToEndAsync()
                If Not proc.WaitForExit(120000) Then
                    proc.Kill(True)
                    proc.WaitForExit()
                    Throw New TimeoutException("Read-only DISM inspection exceeded 120 seconds.")
                End If
                Dim result = stdoutTask.GetAwaiter().GetResult() & Environment.NewLine & stderrTask.GetAwaiter().GetResult()
                If proc.ExitCode <> 0 Then Throw New InvalidOperationException("DISM exit code " & proc.ExitCode.ToString() & Environment.NewLine & result)
                Return result
            End Using
        End Function
    End Class
End Namespace
