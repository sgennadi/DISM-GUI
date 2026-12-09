Option Strict On
Imports System
Imports System.Drawing
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class WimDirectoryWindow
        Inherits Form

        Private ReadOnly source As String
        Private ReadOnly imageIndex As Integer
        Private currentPath As String = "\"
        Private currentListing As WimDirectoryListing
        Private busy As Boolean
        Private ReadOnly upButton As New Button() With {.Text = "Up", .AutoSize = True}
        Private ReadOnly reloadButton As New Button() With {.Text = "Refresh", .AutoSize = True}
        Private ReadOnly address As New TextBox() With {.ReadOnly = True, .Dock = DockStyle.Fill}
        Private ReadOnly searchBox As New TextBox() With {.PlaceholderText = "Filter this folder", .Dock = DockStyle.Fill}
        Private ReadOnly status As New Label() With {.AutoSize = True, .Dock = DockStyle.Fill}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .MultiSelect = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}

        Public Sub New(image As String, index As Integer)
            source = image
            imageIndex = index
            Text = "WIM 360 - Files - Index " & index
            Size = New Size(960, 660)
            MinimumSize = New Size(650, 420)
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            Dim root As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 4, .Padding = New Padding(12)}
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Dim toolbar As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 3}
            toolbar.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            toolbar.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            toolbar.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
            toolbar.Controls.Add(upButton, 0, 0)
            toolbar.Controls.Add(reloadButton, 1, 0)
            toolbar.Controls.Add(address, 2, 0)
            root.Controls.Add(toolbar, 0, 0)
            root.Controls.Add(searchBox, 0, 1)
            grid.Columns.Add("Name", "Name")
            grid.Columns.Add("Kind", "Type")
            grid.Columns(0).FillWeight = 75
            grid.Columns(1).FillWeight = 25
            root.Controls.Add(grid, 0, 2)
            root.Controls.Add(status, 0, 3)
            Me.Controls.Add(root)
            AddHandler Shown, Async Sub(sender, e)
                                  Await NavigateAsync("\")
                              End Sub
            AddHandler upButton.Click, Async Sub(sender, e)
                                           Dim pos = currentPath.LastIndexOf("\"c)
                                           Await NavigateAsync(If(pos <= 0, "\", currentPath.Substring(0, pos)))
                                       End Sub
            AddHandler reloadButton.Click, Async Sub(sender, e)
                                               Await NavigateAsync(currentPath)
                                           End Sub
            AddHandler searchBox.TextChanged, Sub(sender, e) RenderListing()
            AddHandler grid.CellDoubleClick, AddressOf OpenDirectory
        End Sub

        Private Async Sub OpenDirectory(sender As Object, e As DataGridViewCellEventArgs)
            If busy OrElse e.RowIndex < 0 Then Return
            Dim entry = TryCast(grid.Rows(e.RowIndex).Tag, WimDirectoryEntry)
            If entry Is Nothing OrElse Not entry.IsDirectory OrElse entry.IsReparsePoint Then Return
            Await NavigateAsync(entry.FullPath)
        End Sub

        Private Async Function NavigateAsync(target As String) As Task
            If busy Then Return
            busy = True
            upButton.Enabled = False
            reloadButton.Enabled = False
            grid.Enabled = False
            status.Text = "Reading " & target & " ..."
            Try
                Dim listing = Await Task.Run(Function() WimLibBridge.ListDirectory(source, imageIndex, target))
                If IsDisposed OrElse Disposing Then Return
                currentPath = target.TrimEnd("\"c)
                If currentPath.Length = 0 Then currentPath = "\"
                address.Text = currentPath
                currentListing = listing
                RenderListing()
            Catch ex As Exception
                If Not IsDisposed AndAlso Not Disposing Then status.Text = "Read failed: " & ex.Message
            Finally
                busy = False
                If Not IsDisposed AndAlso Not Disposing Then
                    upButton.Enabled = currentPath <> "\"
                    reloadButton.Enabled = True
                    grid.Enabled = True
                End If
            End Try
        End Function

        Private Sub RenderListing()
            grid.Rows.Clear()
            If currentListing Is Nothing Then Return
            Dim term = searchBox.Text.Trim()
            For Each entry In currentListing.Entries
                If term.Length > 0 AndAlso Not entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) Then Continue For
                Dim row = grid.Rows.Add(entry.Name, entry.Kind)
                grid.Rows(row).Tag = entry
            Next
            status.Text = grid.Rows.Count & "/" & currentListing.Entries.Count & " entries shown. " & If(currentListing.Truncated, "PARTIAL LIST: folder limit reached. ", "") & "Read-only; reparse points are not followed."
        End Sub
    End Class
End Namespace
