Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.IO
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class Wim360Window
        Inherits Form

        Private ReadOnly leftIndex As New ComboBox() With {.Dock = DockStyle.Fill, .DropDownStyle = ComboBoxStyle.DropDownList}
        Private ReadOnly rightIndex As New ComboBox() With {.Dock = DockStyle.Fill, .DropDownStyle = ComboBoxStyle.DropDownList}
        Private ReadOnly filter As New ComboBox() With {.Dock = DockStyle.Fill, .DropDownStyle = ComboBoxStyle.DropDownList}
        Private ReadOnly searchBox As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Search metadata"}
        Private ReadOnly summary As New Label() With {.Dock = DockStyle.Fill, .AutoSize = True}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText}
        Private ReadOnly swapButton As New Button() With {.Text = "Swap", .AutoSize = True}
        Private ReadOnly browseLeft As New Button() With {.Text = "Browse left", .AutoSize = True}
        Private ReadOnly browseRight As New Button() With {.Text = "Browse right", .AutoSize = True}
        Private ReadOnly compareTreeButton As New Button() With {.Text = "Compare files", .AutoSize = True}
        Private ReadOnly exportButton As New Button() With {.Text = "Export indexes...", .AutoSize = True}
        Private exportCancellation As CancellationTokenSource
        Private ReadOnly sourcePath As String
        Private updating As Boolean

        Public Sub New(source As String, inventory As IReadOnlyList(Of Wim360Index))
            sourcePath = source
            Text = "WIM 360 - Metadata comparison"
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            MinimumSize = New Size(780, 480)
            Size = New Size(1100, 680)

            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 5, .Padding = New Padding(12)}
            layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Dim sourceLabel As New Label() With {.Text = source, .UseMnemonic = False, .Dock = DockStyle.Fill, .AutoSize = False, .AutoEllipsis = True, .Height = 24}
            layout.Controls.Add(sourceLabel, 0, 0)
            Dim pick As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 4, .RowCount = 2}
            pick.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            pick.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 50))
            pick.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            pick.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 50))
            pick.Controls.Add(New Label() With {.Text = "Left index", .AutoSize = True, .Anchor = AnchorStyles.Left}, 0, 0)
            pick.Controls.Add(leftIndex, 1, 0)
            pick.Controls.Add(New Label() With {.Text = "Right index", .AutoSize = True, .Anchor = AnchorStyles.Left}, 2, 0)
            pick.Controls.Add(rightIndex, 3, 0)
            Dim commands As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            commands.Controls.Add(swapButton)
            commands.Controls.Add(browseLeft)
            commands.Controls.Add(browseRight)
            commands.Controls.Add(compareTreeButton)
            commands.Controls.Add(exportButton)
            pick.Controls.Add(commands, 0, 1)
            pick.SetColumnSpan(commands, 4)
            layout.Controls.Add(pick, 0, 1)
            Dim filters As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 3}
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 30))
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 70))
            filters.Controls.Add(New Label() With {.Text = "Show", .AutoSize = True, .Anchor = AnchorStyles.Left}, 0, 0)
            filters.Controls.Add(filter, 1, 0)
            filters.Controls.Add(searchBox, 2, 0)
            layout.Controls.Add(filters, 0, 2)
            grid.Columns.Add("Field", "Property")
            grid.Columns.Add("LeftValue", "Left index")
            grid.Columns.Add("RightValue", "Right index")
            grid.Columns.Add("Status", "Result")
            grid.Columns(3).FillWeight = 65
            For Each column As DataGridViewColumn In grid.Columns
                column.SortMode = DataGridViewColumnSortMode.Automatic
            Next
            layout.Controls.Add(grid, 0, 3)
            layout.Controls.Add(summary, 0, 4)
            Me.Controls.Add(layout)
            IndependentWindowLayout.Attach(Me, New Size(780, 480))

            For Each item In inventory
                leftIndex.Items.Add(item)
                rightIndex.Items.Add(item)
            Next
            filter.Items.AddRange(New Object() {"All", "Differences", "Different", "Same", "Left only", "Right only", "Not recorded"})
            filter.SelectedIndex = 0
            If inventory.Count > 0 Then
                leftIndex.SelectedIndex = 0
                rightIndex.SelectedIndex = If(inventory.Count > 1, 1, 0)
            End If
            swapButton.Enabled = inventory.Count > 1
            AddHandler leftIndex.SelectedIndexChanged, AddressOf RefreshComparison
            AddHandler rightIndex.SelectedIndexChanged, AddressOf RefreshComparison
            AddHandler filter.SelectedIndexChanged, AddressOf RefreshComparison
            AddHandler searchBox.TextChanged, AddressOf RefreshComparison
            AddHandler swapButton.Click, AddressOf SwapIndexes
            AddHandler compareTreeButton.Click, AddressOf OpenTreeCompare
            AddHandler browseLeft.Click, Sub(sender, e) BrowseIndex(leftIndex)
            AddHandler browseRight.Click, Sub(sender, e) BrowseIndex(rightIndex)
            AddHandler exportButton.Click, AddressOf ExportIndexes
            AddHandler FormClosing, AddressOf CancelExportOnClose
            RefreshComparison(Me, EventArgs.Empty)
        End Sub

        Private Sub CancelExportOnClose(sender As Object, e As FormClosingEventArgs)
            If exportCancellation Is Nothing Then Return
            e.Cancel = True
            exportCancellation.Cancel()
            exportButton.Enabled = False
            summary.Text = "Cancelling export before closing..."
        End Sub

        Private Async Sub ExportIndexes(sender As Object, e As EventArgs)
            If exportCancellation IsNot Nothing Then
                exportCancellation.Cancel()
                exportButton.Enabled = False
                summary.Text = "Cancelling export..."
                Return
            End If
            Dim selected = TryCast(leftIndex.SelectedItem, Wim360Index)
            If selected Is Nothing Then Return
            Dim inventory As New List(Of Wim360Index)()
            For Each item As Object In leftIndex.Items
                inventory.Add(DirectCast(item, Wim360Index))
            Next
            Dim indexes As Integer()
            Using picker As New WimExportSelectionWindow(inventory, selected.Index)
                If picker.ShowDialog(Me) <> DialogResult.OK Then Return
                indexes = picker.SelectedIndexes()
            End Using
            If indexes.Length = 0 Then Return
            Dim destination As String
            Dim suffix = If(indexes.Length = 1, "-index-" & indexes(0), "-selected")
            Using dialog As New SaveFileDialog() With {.Filter = "Windows image (*.wim)|*.wim", .DefaultExt = "wim", .AddExtension = True, .CheckPathExists = True, .OverwritePrompt = False, .FileName = Path.GetFileNameWithoutExtension(sourcePath) & suffix & ".wim"}
                If dialog.ShowDialog(Me) <> DialogResult.OK Then Return
                destination = dialog.FileName
            End Using
            If File.Exists(destination) OrElse Directory.Exists(destination) Then
                MessageBox.Show(Me, "Choose a new filename. Existing files are never overwritten.", "Export index", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Return
            End If
            If MessageBox.Show(Me, "Export " & indexes.Length & " selected index(es) to a new, verified standalone LZX WIM? The source will not be modified.", "Export indexes", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) <> DialogResult.OK Then Return
            Dim tokenSource As New CancellationTokenSource()
            exportCancellation = tokenSource
            exportButton.Text = "Cancel export"
            Dim blocked As Control() = {leftIndex, rightIndex, swapButton, browseLeft, browseRight, compareTreeButton, filter, searchBox}
            Dim previous As New Dictionary(Of Control, Boolean)()
            For Each control In blocked
                previous.Add(control, control.Enabled)
                control.Enabled = False
            Next
            summary.Text = "Preparing export..."
            Dim progress As IProgress(Of String) = New Progress(Of String)(Sub(message)
                If exportCancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then summary.Text = message
            End Sub)
            Try
                Dim output = Await Task.Run(Function() WimLibBridge.ExportIndexes(sourcePath, indexes, destination, tokenSource.Token, progress))
                summary.Text = "Export complete. New WIM verified."
                MessageBox.Show(Me, output, "Export complete", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Catch ex As OperationCanceledException
                summary.Text = "Export cancelled. No new WIM published."
            Catch ex As Exception
                summary.Text = "Export failed."
                MessageBox.Show(Me, ex.Message, "Export failed", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Finally
                exportCancellation = Nothing
                tokenSource.Dispose()
                exportButton.Text = "Export indexes..."
                exportButton.Enabled = True
                For Each state In previous
                    state.Key.Enabled = state.Value
                Next
            End Try
        End Sub

        Private Sub OpenTreeCompare(sender As Object, e As EventArgs)
            Dim left = TryCast(leftIndex.SelectedItem, Wim360Index)
            Dim right = TryCast(rightIndex.SelectedItem, Wim360Index)
            If left Is Nothing OrElse right Is Nothing Then Return
            Using dialog As New WimTreeCompareWindow(sourcePath, left.Index, right.Index)
                dialog.ShowDialog(Me)
            End Using
        End Sub

        Private Sub BrowseIndex(selector As ComboBox)
            Dim selected = TryCast(selector.SelectedItem, Wim360Index)
            If selected Is Nothing Then Return
            Using dialog As New WimDirectoryWindow(sourcePath, selected.Index)
                dialog.ShowDialog(Me)
            End Using
        End Sub

        Private Sub SwapIndexes(sender As Object, e As EventArgs)
            updating = True
            Try
                Dim previous = leftIndex.SelectedIndex
                leftIndex.SelectedIndex = rightIndex.SelectedIndex
                rightIndex.SelectedIndex = previous
            Finally
                updating = False
            End Try
            RefreshComparison(Me, EventArgs.Empty)
        End Sub

        Private Sub RefreshComparison(sender As Object, e As EventArgs)
            If updating Then Return
            grid.Rows.Clear()
            Dim left = TryCast(leftIndex.SelectedItem, Wim360Index)
            Dim right = TryCast(rightIndex.SelectedItem, Wim360Index)
            If left Is Nothing OrElse right Is Nothing Then
                summary.Text = "No image indexes available."
                Return
            End If
            grid.Columns(1).HeaderText = "Index " & left.Index
            grid.Columns(2).HeaderText = "Index " & right.Index
            Dim rows = Wim360Comparison.Compare(left, right)
            Dim different As Integer = 0
            Dim unknown As Integer = 0
            For Each entry In rows
                If entry.Status = "Not recorded" Then
                    unknown += 1
                ElseIf entry.Status <> "Same" Then
                    different += 1
                End If
                If Not Wim360Comparison.Matches(entry, CStr(filter.SelectedItem), searchBox.Text) Then Continue For
                Dim rowNumber = grid.Rows.Add(entry.Field, If(String.IsNullOrEmpty(entry.LeftValue), "(not recorded)", entry.LeftValue), If(String.IsNullOrEmpty(entry.RightValue), "(not recorded)", entry.RightValue), entry.Status)
                Dim cell = grid.Rows(rowNumber).Cells(3)
                If entry.Status = "Different" OrElse entry.Status = "Left only" OrElse entry.Status = "Right only" Then
                    cell.Style.ForeColor = Color.DarkRed
                    cell.Style.SelectionForeColor = SystemColors.HighlightText
                End If
            Next
            summary.Text = If(left.Index = right.Index, "Same index selected. ", "") & grid.Rows.Count & "/" & rows.Count & " shown; " & different & " differences; " & unknown & " not recorded. XML metadata only; file contents not compared."
        End Sub
    End Class
End Namespace
