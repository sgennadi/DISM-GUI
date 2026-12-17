Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class WimExportSelectionWindow
        Inherits Form

        Private ReadOnly choices As New CheckedListBox() With {.Dock = DockStyle.Fill, .CheckOnClick = True, .IntegralHeight = False, .HorizontalScrollbar = True}
        Private bulkSelection As Boolean
        Private ReadOnly exportButton As New Button() With {.Text = "Export", .AutoSize = True, .DialogResult = DialogResult.OK}

        Public Sub New(inventory As IReadOnlyList(Of Wim360Index), initialIndex As Integer)
            Text = "Export WIM indexes"
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            MinimumSize = New Size(420, 300)
            Size = New Size(660, 430)
            ShowInTaskbar = False
            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 3, .Padding = New Padding(12)}
            layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Dim prompt As New Label() With {.Text = "Select indexes (source order).", .AutoSize = True, .Dock = DockStyle.Fill}
            layout.Controls.Add(prompt, 0, 0)
            layout.Controls.Add(choices, 0, 1)
            Dim commands As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            Dim all As New Button() With {.Text = "Select all", .AutoSize = True}
            Dim clear As New Button() With {.Text = "Clear", .AutoSize = True}
            Dim cancel As New Button() With {.Text = "Cancel", .AutoSize = True, .DialogResult = DialogResult.Cancel}
            commands.Controls.Add(all)
            commands.Controls.Add(clear)
            commands.Controls.Add(exportButton)
            commands.Controls.Add(cancel)
            layout.Controls.Add(commands, 0, 2)
            Controls.Add(layout)
            IndependentWindowLayout.Attach(Me, New Size(420, 300))
            choices.BeginUpdate()
            Try
                For Each item In inventory
                    choices.Items.Add(item, item.Index = initialIndex)
                Next
            Finally
                choices.EndUpdate()
            End Try
            UpdateCount(choices.CheckedItems.Count)
            AddHandler choices.ItemCheck, Sub(sender, e)
                If bulkSelection Then Return
                Dim pending = choices.CheckedItems.Count
                If e.CurrentValue = CheckState.Checked Then pending -= 1
                If e.NewValue = CheckState.Checked Then pending += 1
                UpdateCount(pending)
            End Sub
            AddHandler all.Click, Sub(sender, e) SetAll(True)
            AddHandler clear.Click, Sub(sender, e) SetAll(False)
            AcceptButton = exportButton
            CancelButton = cancel
        End Sub

        Private Sub SetAll(value As Boolean)
            bulkSelection = True
            choices.BeginUpdate()
            Try
                For i As Integer = 0 To choices.Items.Count - 1
                    choices.SetItemChecked(i, value)
                Next
            Finally
                choices.EndUpdate()
                bulkSelection = False
            End Try
            UpdateCount(choices.CheckedItems.Count)
        End Sub

        Private Sub UpdateCount(count As Integer)
            exportButton.Text = "Export (" & count & ")"
            exportButton.Enabled = count > 0
        End Sub

        Friend Function SelectedIndexes() As Integer()
            Dim result As New List(Of Integer)()
            For i As Integer = 0 To choices.Items.Count - 1
                If choices.GetItemChecked(i) Then result.Add(DirectCast(choices.Items(i), Wim360Index).Index)
            Next
            Return result.ToArray()
        End Function
    End Class
End Namespace
