Option Strict On
Imports System
Imports System.Drawing
Imports System.Linq
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class WimDirectoryWindow
        Inherits Form

        Private ReadOnly source As String
        Private ReadOnly imageIndex As Integer
        Private currentPath As String = "\"
        Private currentListing As WimDirectoryListing
        Private visibleEntries As WimDirectoryEntry() = Array.Empty(Of WimDirectoryEntry)()
        Private ReadOnly filterTimer As New System.Windows.Forms.Timer() With {.Interval = 180}
        Private busy As Boolean
        Private hashCancellation As CancellationTokenSource
        Private navigationCancellation As CancellationTokenSource
        Private directorySession As WimDirectorySession
        Private closePending As Boolean
        Private ReadOnly hashButton As New Button() With {.Text = "SHA-256 selected", .AutoSize = True}
        Private ReadOnly hashOutput As New TextBox() With {.ReadOnly = True, .Dock = DockStyle.Fill, .PlaceholderText = "Default-stream SHA-256"}
        Private ReadOnly upButton As New Button() With {.Text = "Up", .AutoSize = True}
        Private ReadOnly reloadButton As New Button() With {.Text = "Refresh", .AutoSize = True}
        Private ReadOnly address As New TextBox() With {.ReadOnly = True, .Dock = DockStyle.Fill}
        Private ReadOnly searchBox As New TextBox() With {.PlaceholderText = "Filter this folder", .Dock = DockStyle.Fill}
        Private ReadOnly status As New Label() With {.AutoSize = True, .Dock = DockStyle.Fill}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .MultiSelect = False, .VirtualMode = True, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}

        Public Sub New(image As String, index As Integer, Optional autoLoad As Boolean = True)
            source = image
            imageIndex = index
            Text = "WIM 360 - Files - Index " & index
            Size = New Size(960, 660)
            MinimumSize = New Size(650, 420)
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            Dim root As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 5, .Padding = New Padding(12)}
            root.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Dim navigation As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 1, .RowCount = 2}
            navigation.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            navigation.Controls.Add(address, 0, 0)
            Dim toolbar As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            toolbar.Controls.Add(upButton)
            toolbar.Controls.Add(reloadButton)
            toolbar.Controls.Add(hashButton)
            navigation.Controls.Add(toolbar, 0, 1)
            root.Controls.Add(navigation, 0, 0)
            root.Controls.Add(searchBox, 0, 1)
            grid.Columns.Add("Name", "Name")
            grid.Columns.Add("Kind", "Type")
            grid.Columns.Add("Size", "Default bytes")
            grid.Columns.Add("Streams", "Named streams")
            grid.Columns(0).FillWeight = 180
            grid.Columns(1).FillWeight = 85
            grid.Columns(2).FillWeight = 70
            grid.Columns(3).FillWeight = 55
            grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None
            For Each column As DataGridViewColumn In grid.Columns
                column.SortMode = DataGridViewColumnSortMode.NotSortable
            Next
            root.Controls.Add(grid, 0, 2)
            root.Controls.Add(hashOutput, 0, 3)
            root.Controls.Add(status, 0, 4)
            Me.Controls.Add(root)
            If autoLoad Then
                AddHandler Shown, Async Sub(sender, e)
                                      Await NavigateAsync("\")
                                  End Sub
            End If
            AddHandler upButton.Click, Async Sub(sender, e)
                                           Dim pos = currentPath.LastIndexOf("\"c)
                                           Await NavigateAsync(If(pos <= 0, "\", currentPath.Substring(0, pos)))
                                       End Sub
            AddHandler reloadButton.Click, Async Sub(sender, e)
                                               Await NavigateAsync(currentPath)
                                           End Sub
            AddHandler searchBox.TextChanged, Sub(sender, e)
                                                  filterTimer.Stop()
                                                  If Not busy Then filterTimer.Start()
                                              End Sub
            AddHandler filterTimer.Tick, Sub(sender, e)
                                             filterTimer.Stop()
                                             If Not busy Then RenderListing()
                                         End Sub
            AddHandler FormClosed, Sub(sender, e) filterTimer.Dispose()
            AddHandler grid.CellValueNeeded, AddressOf ReadCell
            IndependentWindowLayout.Attach(Me, New Size(650, 420))
            AddHandler grid.CellDoubleClick, AddressOf OpenDirectory
            AddHandler hashButton.Click, AddressOf HashSelected
            AddHandler FormClosing, AddressOf HandleClosing
        End Sub

        Private Sub HandleClosing(sender As Object, e As FormClosingEventArgs)
            If busy Then
                e.Cancel = True
                closePending = True
                If navigationCancellation IsNot Nothing Then navigationCancellation.Cancel()
                If hashCancellation IsNot Nothing Then hashCancellation.Cancel()
                status.Text = "Closing native session..."
                Return
            End If
            If directorySession IsNot Nothing Then
                directorySession.Dispose()
                directorySession = Nothing
            End If
        End Sub

        Private Async Sub OpenDirectory(sender As Object, e As DataGridViewCellEventArgs)
            If busy OrElse e.RowIndex < 0 OrElse e.RowIndex >= visibleEntries.Length Then Return
            Dim entry = visibleEntries(e.RowIndex)
            If entry Is Nothing OrElse Not entry.IsDirectory OrElse entry.IsReparsePoint Then Return
            Await NavigateAsync(entry.FullPath)
        End Sub

        Private Async Function NavigateAsync(target As String) As Task
            If busy Then Return
            busy = True
            Dim tokenSource As New CancellationTokenSource()
            navigationCancellation = tokenSource
            filterTimer.Stop()
            hashButton.Enabled = False
            searchBox.Enabled = False
            hashOutput.Clear()
            upButton.Enabled = False
            reloadButton.Enabled = False
            grid.Enabled = False
            status.Text = "Reading " & target & " ..."
            Try
                If directorySession Is Nothing OrElse directorySession.IsClosed Then
                    If directorySession IsNot Nothing Then directorySession.Dispose()
                    directorySession = New WimDirectorySession(source, imageIndex)
                End If
                Dim listing = Await directorySession.ListAsync(target, tokenSource.Token)
                tokenSource.Token.ThrowIfCancellationRequested()
                If IsDisposed OrElse Disposing Then Return
                currentPath = target.TrimEnd("\"c)
                If currentPath.Length = 0 Then currentPath = "\"
                address.Text = currentPath
                currentListing = listing
                RenderListing()
            Catch ex As OperationCanceledException
                If Not IsDisposed AndAlso Not Disposing Then status.Text = "Directory request cancelled."
            Catch ex As Exception
                If Not IsDisposed AndAlso Not Disposing Then status.Text = "Read failed: " & ex.Message
            Finally
                navigationCancellation = Nothing
                tokenSource.Dispose()
                busy = False
                If Not IsDisposed AndAlso Not Disposing Then
                    upButton.Enabled = currentPath <> "\"
                    reloadButton.Enabled = True
                    grid.Enabled = True
                    hashButton.Enabled = True
                    searchBox.Enabled = True
                    If closePending Then Close()
                End If
            End Try
        End Function

        Private Async Sub HashSelected(sender As Object, e As EventArgs)
            If hashCancellation IsNot Nothing Then
                hashCancellation.Cancel()
                hashButton.Enabled = False
                Return
            End If
            If busy OrElse grid.SelectedRows.Count <> 1 Then Return
            Dim index = grid.SelectedRows(0).Index
            If index < 0 OrElse index >= visibleEntries.Length Then Return
            Dim entry = visibleEntries(index)
            If entry Is Nothing OrElse entry.IsDirectory OrElse entry.IsReparsePoint Then
                MessageBox.Show(Me, "Select a regular file.", "SHA-256", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Return
            End If
            Dim tokenSource As New CancellationTokenSource()
            hashCancellation = tokenSource
            filterTimer.Stop()
            busy = True
            hashButton.Text = "Cancel hash"
            upButton.Enabled = False
            reloadButton.Enabled = False
            grid.Enabled = False
            searchBox.Enabled = False
            hashOutput.Clear()
            status.Text = "Reading default stream: " & entry.FullPath
            Try
                Dim digest = Await WimFileHash.ComputeAsync(source, imageIndex, entry, tokenSource.Token)
                hashOutput.Text = digest
                status.Text = "SHA-256: " & entry.FullPath & " (default data stream; stored SHA-1 checked)."
            Catch ex As OperationCanceledException
                status.Text = "SHA-256 cancelled."
            Catch ex As Exception
                status.Text = "SHA-256 failed: " & ex.Message
            Finally
                hashCancellation = Nothing
                tokenSource.Dispose()
                busy = False
                hashButton.Text = "SHA-256 selected"
                hashButton.Enabled = True
                upButton.Enabled = currentPath <> "\"
                reloadButton.Enabled = True
                grid.Enabled = True
                searchBox.Enabled = True
                If closePending Then Close()
            End Try
        End Sub

        Private Sub RenderListing()
            filterTimer.Stop()
            If currentListing Is Nothing Then Return
            Dim highlighted As String = Nothing
            If grid.SelectedRows.Count = 1 Then
                Dim index = grid.SelectedRows(0).Index
                If index >= 0 AndAlso index < visibleEntries.Length Then highlighted = visibleEntries(index).FullPath
            End If
            Dim term = searchBox.Text.Trim()
            Dim nextEntries = currentListing.Entries.Where(Function(entry) term.Length = 0 OrElse entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray()
            If Not nextEntries.SequenceEqual(visibleEntries) Then
                grid.SuspendLayout()
                Try
                    grid.RowCount = 0
                    visibleEntries = nextEntries
                    grid.RowCount = visibleEntries.Length
                    grid.ClearSelection()
                    If highlighted IsNot Nothing Then
                        Dim index = Array.FindIndex(visibleEntries, Function(entry) String.Equals(entry.FullPath, highlighted, StringComparison.Ordinal))
                        If index >= 0 Then grid.CurrentCell = grid.Rows(index).Cells(0)
                    End If
                    grid.Invalidate()
                Finally
                    grid.ResumeLayout()
                End Try
            End If
            status.Text = visibleEntries.Length & "/" & currentListing.Entries.Count & " entries shown. " & If(currentListing.Truncated, "PARTIAL LIST: folder limit reached. ", "") & "Read-only session; close this window before editing the archive. Reparse points are not followed."
        End Sub

        Private Sub ReadCell(sender As Object, e As DataGridViewCellValueEventArgs)
            If e.RowIndex < 0 OrElse e.RowIndex >= visibleEntries.Length Then Return
            Dim entry = visibleEntries(e.RowIndex)
            Select Case e.ColumnIndex
                Case 0 : e.Value = entry.Name
                Case 1 : e.Value = entry.Kind
                Case 2 : e.Value = entry.SizeText
                Case 3 : e.Value = If(entry.NamedStreams.HasValue, entry.NamedStreams.GetValueOrDefault().ToString(), "")
            End Select
        End Sub
    End Class
End Namespace
