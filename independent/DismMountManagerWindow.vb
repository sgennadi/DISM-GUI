Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.IO
Imports System.Linq
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class DismMountManagerWindow
        Inherits Form

        Private ReadOnly sourceBox As New TextBox() With {.Dock = DockStyle.Fill}
        Private ReadOnly folderBox As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Automatic short NTFS path (leave empty)"}
        Private ReadOnly indexBox As New NumericUpDown() With {.Minimum = 1, .Maximum = 100000, .Value = 1, .Width = 70}
        Private ReadOnly readOnlyBox As New CheckBox() With {.Text = "Read-only", .Checked = True, .AutoSize = True}
        Private ReadOnly optimizeBox As New CheckBox() With {.Text = "Optimize", .AutoSize = True}
        Private ReadOnly integrityBox As New CheckBox() With {.Text = "Check integrity", .Checked = True, .AutoSize = True}
        Private ReadOnly sourceButton As New Button() With {.Text = "Browse WIM", .AutoSize = True}
        Private ReadOnly folderButton As New Button() With {.Text = "Browse folder", .AutoSize = True}
        Private ReadOnly mountButton As New Button() With {.Text = "Mount", .AutoSize = True}
        Private ReadOnly refreshButton As New Button() With {.Text = "Refresh", .AutoSize = True}
        Private ReadOnly saveButton As New Button() With {.Text = "Commit", .AutoSize = True}
        Private ReadOnly unmountButton As New Button() With {.Text = "Commit & unmount", .UseMnemonic = False, .AutoSize = True}
        Private ReadOnly discardButton As New Button() With {.Text = "Unmount", .UseMnemonic = False, .AutoSize = True}
        Private ReadOnly remountButton As New Button() With {.Text = "Remount", .AutoSize = True}
        Private ReadOnly driversButton As New Button() With {.Text = "Drivers", .AutoSize = True}
        Private ReadOnly cleanupButton As New Button() With {.Text = "Cleanup invalid mounts", .AutoSize = True}
        Private ReadOnly progressBar As New ProgressBar() With {.Dock = DockStyle.Fill, .Visible = False}
        Private ReadOnly status As New Label() With {.AutoSize = True, .Dock = DockStyle.Fill}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .MultiSelect = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}
        Private currentRecords As IReadOnlyList(Of DismMountRecord) = Array.Empty(Of DismMountRecord)()
        Private busy As Boolean
        Private ReadOnly administrator As Boolean

        Public Sub New(source As String, Optional autoLoad As Boolean = True)
            Text = "Native Mount Manager - Microsoft DISM API"
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            MinimumSize = New Size(780, 500)
            Size = New Size(1080, 650)
            administrator = DismNativeInventory.IsAdministrator()
            sourceBox.Text = source

            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 7, .Padding = New Padding(12)}
            layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            For i As Integer = 0 To 2
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Next
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            For i As Integer = 4 To 6
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Next
            layout.Controls.Add(PathRow("Source WIM", sourceBox, sourceButton), 0, 0)
            layout.Controls.Add(PathRow("Mount folder", folderBox, folderButton), 0, 1)
            Dim options As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            options.Controls.Add(New Label() With {.Text = "Index", .AutoSize = True, .Margin = New Padding(3, 7, 3, 3)})
            options.Controls.Add(indexBox)
            options.Controls.Add(readOnlyBox)
            options.Controls.Add(optimizeBox)
            options.Controls.Add(integrityBox)
            options.Controls.Add(mountButton)
            layout.Controls.Add(options, 0, 2)
            grid.Columns.Add("MountPath", "Mount path")
            grid.Columns.Add("ImagePath", "Source image")
            grid.Columns.Add("ImageIndex", "Index")
            grid.Columns.Add("Mode", "Access")
            grid.Columns.Add("Status", "State")
            grid.Columns.Add("Recovery", "Recovery")
            grid.Columns(0).FillWeight = 145
            grid.Columns(1).FillWeight = 155
            grid.Columns(2).FillWeight = 35
            layout.Controls.Add(grid, 0, 3)
            Dim actions As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            For Each button In New Button() {refreshButton, driversButton, saveButton, unmountButton, discardButton, remountButton, cleanupButton}
                actions.Controls.Add(button)
            Next
            layout.Controls.Add(actions, 0, 4)
            layout.Controls.Add(progressBar, 0, 5)
            layout.Controls.Add(status, 0, 6)
            Me.Controls.Add(layout)
            IndependentWindowLayout.Attach(Me, New Size(780, 500))
            AddHandler sourceButton.Click, AddressOf BrowseSource
            AddHandler folderButton.Click, AddressOf BrowseFolder
            AddHandler mountButton.Click, AddressOf StartMount
            AddHandler refreshButton.Click, Async Sub(sender, e)
                                                Await RefreshAsync()
                                            End Sub
            AddHandler grid.SelectionChanged, Sub(sender, e) UpdateActions()
            AddHandler saveButton.Click, Async Sub(sender, e)
                                             Await ChangeAsync(DismMountAction.SaveChanges)
                                         End Sub
            AddHandler unmountButton.Click, Async Sub(sender, e)
                                                Await ChangeAsync(DismMountAction.SaveAndUnmount)
                                            End Sub
            AddHandler discardButton.Click, Async Sub(sender, e)
                                                Await ChangeAsync(DismMountAction.DiscardAndUnmount)
                                            End Sub
            AddHandler remountButton.Click, Async Sub(sender, e)
                                                Await ChangeAsync(DismMountAction.Remount)
                                            End Sub
            AddHandler cleanupButton.Click, AddressOf CleanupAsync
            AddHandler driversButton.Click, AddressOf OpenDriverInventory
            If autoLoad Then
                AddHandler Shown, Async Sub(sender, e)
                                      Await RefreshAsync()
                                  End Sub
            End If
            AddHandler FormClosing, Sub(sender, e)
                                        If busy Then
                                            e.Cancel = True
                                            status.Text = "A native DISM operation is active. Do not terminate the application."
                                        End If
                                    End Sub
            UpdateActions()
        End Sub

        Private Shared Function PathRow(caption As String, field As TextBox, browse As Button) As Control
            Dim row As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 3}
            row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 132))
            row.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
            row.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            row.Controls.Add(New Label() With {.Text = caption, .AutoSize = True, .Anchor = AnchorStyles.Left}, 0, 0)
            row.Controls.Add(field, 1, 0)
            row.Controls.Add(browse, 2, 0)
            Return row
        End Function

        Private Sub BrowseSource(sender As Object, e As EventArgs)
            Using dialog As New OpenFileDialog() With {.Filter = "Windows image|*.wim", .CheckFileExists = True}
                If dialog.ShowDialog(Me) = DialogResult.OK Then sourceBox.Text = dialog.FileName
            End Using
        End Sub

        Private Sub BrowseFolder(sender As Object, e As EventArgs)
            Using dialog As New FolderBrowserDialog() With {.Description = "Choose an empty local NTFS directory", .ShowNewFolderButton = True}
                If dialog.ShowDialog(Me) = DialogResult.OK Then folderBox.Text = dialog.SelectedPath
            End Using
        End Sub

        Private Function SelectedMount() As DismMountRecord
            If grid.SelectedRows.Count <> 1 Then Return Nothing
            Return TryCast(grid.SelectedRows(0).Tag, DismMountRecord)
        End Function

        Private Sub UpdateActions()
            Dim selected = SelectedMount()
            Dim canManage = administrator AndAlso Not busy
            mountButton.Enabled = canManage
            refreshButton.Enabled = Not busy
            sourceBox.Enabled = canManage
            folderBox.Enabled = canManage
            sourceButton.Enabled = canManage
            folderButton.Enabled = canManage
            indexBox.Enabled = canManage
            readOnlyBox.Enabled = canManage
            optimizeBox.Enabled = canManage
            integrityBox.Enabled = canManage
            grid.Enabled = Not busy
            Dim supported = canManage AndAlso selected IsNot Nothing AndAlso String.Equals(Path.GetExtension(selected.ImagePath), ".wim", StringComparison.OrdinalIgnoreCase)
            Dim healthy = supported AndAlso selected.Status = 0
            saveButton.Enabled = healthy AndAlso selected.Mode = 0
            unmountButton.Enabled = healthy AndAlso selected.Mode = 0
            discardButton.Enabled = healthy AndAlso (selected.Mode = 0 OrElse selected.Mode = 1)
            discardButton.Text = If(selected IsNot Nothing AndAlso selected.Mode = 0, "Discard & unmount", "Unmount")
            remountButton.Enabled = supported AndAlso selected.Status = 1
            driversButton.Enabled = healthy AndAlso (selected.Mode = 0 OrElse selected.Mode = 1)
            cleanupButton.Enabled = canManage AndAlso DismRecoveryPolicy.CanCleanup(currentRecords)
        End Sub

        Private Sub Render(records As IReadOnlyList(Of DismMountRecord))
            currentRecords = records
            grid.Rows.Clear()
            For Each item In records
                Dim row = grid.Rows.Add(item.MountPath, item.ImagePath, item.ImageIndex, item.ModeText, item.StatusText, DismRecoveryPolicy.Recommendation(item))
                grid.Rows(row).Tag = item
            Next
            grid.ClearSelection()
            status.Text = records.Count & " mounts; " & records.Where(Function(item) item.Status = 1).Count() & " need remount; " & records.Where(Function(item) item.Status = 2).Count() & " invalid. " & If(administrator, "Native DISM API.", "Run as administrator to change mounts.")
        End Sub

        Private Async Function RefreshAsync() As Task
            If busy Then Return
            busy = True
            UpdateActions()
            Try
                status.Text = "Reading mounted images..."
                Render(Await Task.Run(Function() DismNativeInventory.GetMountRecords()))
            Catch ex As Exception
                currentRecords = Array.Empty(Of DismMountRecord)()
                grid.Rows.Clear()
                status.Text = "Inventory failed: " & ex.Message
            Finally
                busy = False
                UpdateActions()
            End Try
        End Function

        Private Async Function ExecuteAsync(operation As Func(Of IProgress(Of Integer), IReadOnlyList(Of DismMountRecord)), caption As String) As Task
            If busy Then Return
            busy = True
            UpdateActions()
            progressBar.Value = 0
            progressBar.Visible = True
            status.Text = caption & "..."
            Dim report As New Progress(Of Integer)(Sub(percent)
                                                       If busy Then progressBar.Value = Math.Max(0, Math.Min(100, percent))
                                                   End Sub)
            Try
                Dim failure As Exception = Nothing
                Try
                    Render(Await Task.Run(Function() operation(report)))
                    status.Text = caption & " completed. " & status.Text
                Catch ex As Exception
                    failure = ex
                End Try
                ' VB does not permit Await in a Catch block.
                If failure IsNot Nothing Then
                    currentRecords = Array.Empty(Of DismMountRecord)()
                    grid.Rows.Clear()
                    Try
                        Render(Await Task.Run(Function() DismNativeInventory.GetMountRecords()))
                    Catch
                        currentRecords = Array.Empty(Of DismMountRecord)()
                        grid.Rows.Clear()
                    End Try
                    status.Text = caption & " failed or could not be verified. Refresh before retrying."
                    MessageBox.Show(Me, failure.Message, "DISM API", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                End If
            Finally
                progressBar.Visible = False
                busy = False
                UpdateActions()
            End Try
        End Function

        Private Sub OpenDriverInventory(sender As Object, e As EventArgs)
            Dim selected = SelectedMount()
            If busy OrElse Not administrator OrElse selected Is Nothing OrElse selected.Status <> 0 Then Return
            Using dialog As New DismDriverInventoryWindow(selected)
                dialog.ShowDialog(Me)
            End Using
        End Sub

        Private Async Sub CleanupAsync(sender As Object, e As EventArgs)
            If busy OrElse Not administrator OrElse Not DismRecoveryPolicy.CanCleanup(currentRecords) Then Return
            Dim snapshot = currentRecords.ToArray()
            Dim lines = snapshot.Select(Function(item) item.MountPath & " | " & item.ImagePath & " | Index " & item.ImageIndex)
            Dim warning = "Machine-wide cleanup. DISM may discard unrecoverable mount state and unsaved changes. This is not a repair or commit operation." & Environment.NewLine & Environment.NewLine & String.Join(Environment.NewLine, lines)
            Using review As New Form() With {.Text = "Review invalid mount cleanup", .StartPosition = FormStartPosition.CenterParent, .AutoScaleMode = AutoScaleMode.Dpi, .Size = New Size(840, 480), .MinimumSize = New Size(540, 320)}
                Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 3, .Padding = New Padding(12)}
                layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
                layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                Dim details As New TextBox() With {.Dock = DockStyle.Fill, .Multiline = True, .ReadOnly = True, .ScrollBars = ScrollBars.Both, .WordWrap = False, .Text = warning}
                Dim acknowledge As New CheckBox() With {.Text = "I understand cleanup is machine-wide and may lose unsaved changes.", .AutoSize = True}
                Dim buttons As New FlowLayoutPanel() With {.AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .Dock = DockStyle.Fill, .FlowDirection = FlowDirection.RightToLeft}
                Dim cancel As New Button() With {.Text = "Cancel", .AutoSize = True, .DialogResult = DialogResult.Cancel}
                Dim confirm As New Button() With {.Text = "Run cleanup", .AutoSize = True, .DialogResult = DialogResult.OK, .Enabled = False}
                AddHandler acknowledge.CheckedChanged, Sub(s, ev) confirm.Enabled = acknowledge.Checked
                buttons.Controls.Add(cancel)
                buttons.Controls.Add(confirm)
                layout.Controls.Add(details, 0, 0)
                layout.Controls.Add(acknowledge, 0, 1)
                layout.Controls.Add(buttons, 0, 2)
                review.Controls.Add(layout)
                review.CancelButton = cancel
                IndependentWindowLayout.Attach(review, New Size(540, 320))
                If review.ShowDialog(Me) <> DialogResult.OK OrElse Not acknowledge.Checked Then Return
            End Using
            Await ExecuteAsync(Function(report) DismNativeInventory.CleanupInvalidMounts(snapshot), "Cleanup invalid mounts")
        End Sub

        Private Async Sub StartMount(sender As Object, e As EventArgs)
            Dim image = sourceBox.Text.Trim()
            Dim mount = folderBox.Text.Trim()
            Dim index = CInt(indexBox.Value)
            Dim ro = readOnlyBox.Checked
            Dim optimize = optimizeBox.Checked
            Dim integrity = integrityBox.Checked
            Dim location = If(String.IsNullOrWhiteSpace(mount), "Automatic short local NTFS directory", mount)
            If Not ro AndAlso MessageBox.Show(Me, "Open this WIM for read/write servicing?" & Environment.NewLine & image & Environment.NewLine & "Index " & index & Environment.NewLine & location, "Read/write mount", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return
            Await ExecuteAsync(Function(report) DismNativeInventory.MountWim(image, index, mount, ro, optimize, integrity, report), "Mount")
        End Sub

        Private Async Function ChangeAsync(action As DismMountAction) As Task
            Dim selected = SelectedMount()
            If busy OrElse selected Is Nothing Then Return
            Dim caption As String
            Select Case action
                Case DismMountAction.SaveChanges : caption = "Commit changes and keep mounted"
                Case DismMountAction.SaveAndUnmount : caption = "Commit changes and unmount"
                Case DismMountAction.DiscardAndUnmount : caption = If(selected.Mode = 1, "Unmount read-only image", "Discard uncommitted changes and unmount")
                Case Else : caption = "Remount"
            End Select
            If MessageBox.Show(Me, caption & "?" & Environment.NewLine & selected.ImagePath & Environment.NewLine & "Index " & selected.ImageIndex & Environment.NewLine & selected.MountPath, "Confirm native operation", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return
            Await ExecuteAsync(Function(report) DismNativeInventory.ChangeMount(selected, action, report), caption)
        End Function
    End Class
End Namespace
