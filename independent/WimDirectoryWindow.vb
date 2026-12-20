Option Strict On
Imports System
Imports System.Drawing
Imports System.IO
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
        Private editCancellation As CancellationTokenSource
        Private directorySession As WimDirectorySession
        Private closePending As Boolean
        Private ReadOnly hashButton As New Button() With {.Text = "SHA-256 selected", .AutoSize = True}
        Private ReadOnly hashOutput As New TextBox() With {.ReadOnly = True, .Dock = DockStyle.Fill, .PlaceholderText = "Default-stream SHA-256"}
        Private ReadOnly upButton As New Button() With {.Text = "Up", .AutoSize = True}
        Private ReadOnly reloadButton As New Button() With {.Text = "Refresh", .AutoSize = True}
        Private ReadOnly addFileButton As New Button() With {.Text = "Add file...", .AutoSize = True, .Enabled = False}
        Private ReadOnly replaceFileButton As New Button() With {.Text = "Replace selected...", .AutoSize = True, .Enabled = False}
        Private ReadOnly deleteFileButton As New Button() With {.Text = "Delete selected...", .AutoSize = True, .Enabled = False}
        Private ReadOnly cancelEditButton As New Button() With {.Text = "Cancel edit", .AutoSize = True, .Enabled = False}
        Private ReadOnly address As New TextBox() With {.ReadOnly = True, .Dock = DockStyle.Fill}
        Private ReadOnly searchBox As New TextBox() With {.PlaceholderText = "Filter this folder", .Dock = DockStyle.Fill, .AccessibleName = "Filter this folder"}
        Private ReadOnly status As New Label() With {.AutoSize = True, .Dock = DockStyle.Fill}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .MultiSelect = False, .VirtualMode = True, .AccessibleName = "WIM directory entries", .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}

        Public Sub New(image As String, index As Integer, Optional autoLoad As Boolean = True)
            source = Path.GetFullPath(image)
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
            Dim navigation As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 1, .RowCount = 3}
            navigation.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            navigation.Controls.Add(address, 0, 0)
            Dim toolbar As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            toolbar.Controls.Add(upButton)
            toolbar.Controls.Add(reloadButton)
            toolbar.Controls.Add(hashButton)
            navigation.Controls.Add(toolbar, 0, 1)
            ' One separate wrapping row keeps the existing navigation/hash
            ' controls usable in compact viewports and at 200% DPI.
            Dim edits As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            edits.Controls.Add(addFileButton)
            edits.Controls.Add(replaceFileButton)
            edits.Controls.Add(deleteFileButton)
            edits.Controls.Add(cancelEditButton)
            navigation.Controls.Add(edits, 0, 2)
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
            AddHandler grid.SelectionChanged, Sub(sender, e) UpdateEditCommands()
            AddHandler addFileButton.Click, Async Sub(sender, e)
                                                Await RequestEditAsync(WimLibBridge.FileEditMode.Add)
                                            End Sub
            AddHandler replaceFileButton.Click, Async Sub(sender, e)
                                                    Await RequestEditAsync(WimLibBridge.FileEditMode.Replace)
                                                End Sub
            AddHandler deleteFileButton.Click, Async Sub(sender, e)
                                                   Await RequestEditAsync(WimLibBridge.FileEditMode.Delete)
                                               End Sub
            AddHandler cancelEditButton.Click, Sub(sender, e) CancelEdit()
            UpdateEditCommands()
            AddHandler FormClosing, AddressOf HandleClosing
        End Sub

        Private Sub HandleClosing(sender As Object, e As FormClosingEventArgs)
            If busy Then
                e.Cancel = True
                closePending = True
                If navigationCancellation IsNot Nothing Then navigationCancellation.Cancel()
                If hashCancellation IsNot Nothing Then hashCancellation.Cancel()
                If editCancellation IsNot Nothing Then
                    CancelEdit()
                Else
                    status.Text = "Closing native session..."
                End If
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
            UpdateEditCommands()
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
                    UpdateEditCommands()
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
            UpdateEditCommands()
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
                UpdateEditCommands()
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
            status.Text = visibleEntries.Length & "/" & currentListing.Entries.Count & " entries shown. " &
                If(currentListing.Truncated, "PARTIAL LIST: folder limit reached. ", "") &
                If(IsLocalWim(), "Original is read-only; edits save a new WIM. ", "Read-only format/source. ") & "Reparse points are not followed."
            UpdateEditCommands()
        End Sub

        Private Function IsLocalWim() As Boolean
            Return String.Equals(Path.GetExtension(source), ".wim", StringComparison.OrdinalIgnoreCase) AndAlso
                Not source.StartsWith("\\", StringComparison.Ordinal)
        End Function

        Private Function CanEditFolder() As Boolean
            Return Not busy AndAlso IsLocalWim() AndAlso currentListing IsNot Nothing AndAlso
                Not currentListing.Truncated AndAlso directorySession IsNot Nothing AndAlso Not directorySession.IsClosed
        End Function

        Private Function SelectedEntry() As WimDirectoryEntry
            If grid.SelectedRows.Count <> 1 Then Return Nothing
            Dim row = grid.SelectedRows(0).Index
            If row < 0 OrElse row >= visibleEntries.Length Then Return Nothing
            Return visibleEntries(row)
        End Function

        Private Shared Function IsOrdinaryEditEntry(entry As WimDirectoryEntry) As Boolean
            ' The backend additionally checks exact DOS/long aliases, hard
            ' links, every parent and the complete native attribute policy.
            Return entry IsNot Nothing AndAlso Not entry.IsDirectory AndAlso Not entry.IsReparsePoint AndAlso
                entry.NamedStreams.HasValue AndAlso entry.NamedStreams.GetValueOrDefault() = 0 AndAlso
                (entry.Attributes And (&H10 Or &H40 Or &H400 Or &H1000 Or &H4000)) = 0
        End Function

        Private Sub UpdateEditCommands()
            Dim folderReady = CanEditFolder()
            Dim fileReady = folderReady AndAlso IsOrdinaryEditEntry(SelectedEntry())
            addFileButton.Enabled = folderReady
            replaceFileButton.Enabled = fileReady
            deleteFileButton.Enabled = fileReady
            cancelEditButton.Enabled = editCancellation IsNot Nothing AndAlso Not editCancellation.IsCancellationRequested
        End Sub

        Private Sub CancelEdit()
            If editCancellation Is Nothing Then Return
            editCancellation.Cancel()
            cancelEditButton.Enabled = False
            status.Text = "Cancelling edit; waiting for native operation and cleanup..."
        End Sub

        Private Async Function RequestEditAsync(mode As WimLibBridge.FileEditMode) As Task
            Try
                Await EditFileAsync(mode)
            Catch ex As Exception
                MessageBox.Show(Me, ex.Message, "Cannot prepare WIM edit", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            End Try
        End Function

        Private Async Function EditFileAsync(mode As WimLibBridge.FileEditMode) As Task
            If Not CanEditFolder() Then Return
            Dim entry = SelectedEntry()
            If mode <> WimLibBridge.FileEditMode.Add AndAlso Not IsOrdinaryEditEntry(entry) Then Return

            Dim payload As String = Nothing
            If mode <> WimLibBridge.FileEditMode.Delete Then
                Using picker As New OpenFileDialog() With {.Title = If(mode = WimLibBridge.FileEditMode.Add, "Select file to add", "Select replacement file"), .Filter = "All files (*.*)|*.*", .CheckFileExists = True, .CheckPathExists = True, .Multiselect = False, .DereferenceLinks = False}
                    If picker.ShowDialog(Me) <> DialogResult.OK Then Return
                    payload = picker.FileName
                End Using
            End If

            Dim imagePath As String
            If mode = WimLibBridge.FileEditMode.Add Then
                ' Add to the exact folder being browsed, not the filtered row
                ' selection. The entire listing is checked, not just visible rows.
                Dim leaf = Path.GetFileName(payload)
                If currentListing.Entries.Any(Function(item) String.Equals(item.Name, leaf, StringComparison.OrdinalIgnoreCase)) Then
                    MessageBox.Show(Me, "A file or directory with that name already exists. Use Replace selected for an ordinary file.", "Add file", MessageBoxButtons.OK, MessageBoxIcon.Information)
                    Return
                End If
                imagePath = currentPath.TrimEnd("\"c) & "\" & leaf
            Else
                imagePath = entry.FullPath
            End If

            Dim destination As String
            Using picker As New SaveFileDialog() With {.Title = "Save edited copy as a new WIM", .Filter = "Windows image (*.wim)|*.wim", .DefaultExt = "wim", .AddExtension = True, .CheckPathExists = True, .OverwritePrompt = False, .FileName = Path.GetFileNameWithoutExtension(source) & "-edited.wim"}
                If picker.ShowDialog(Me) <> DialogResult.OK Then Return
                destination = picker.FileName
            End Using
            If File.Exists(destination) OrElse Directory.Exists(destination) Then
                MessageBox.Show(Me, "Choose a new filename. Existing files are never overwritten.", "WIM edit", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Return
            End If
            Dim prompt = mode.ToString() & " file in index " & imageIndex & "?" & Environment.NewLine &
                "Source: " & source & Environment.NewLine &
                "Image path: " & imagePath & Environment.NewLine &
                If(payload Is Nothing, "", "Input file: " & payload & Environment.NewLine) &
                "New WIM: " & destination & Environment.NewLine & Environment.NewLine &
                "All indexes are retained. The original remains unchanged. " &
                If(mode = WimLibBridge.FileEditMode.Delete, "", "Strict ACL capture requires administrator imaging privileges. ") &
                "Only a verified new copy is published. The browser will continue to show the original."
            If MessageBox.Show(Me, prompt, "Confirm WIM file " & mode.ToString().ToLowerInvariant(), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) <> DialogResult.OK Then Return

            Dim tokenSource As New CancellationTokenSource()
            editCancellation = tokenSource
            busy = True
            filterTimer.Stop()
            upButton.Enabled = False
            reloadButton.Enabled = False
            grid.Enabled = False
            hashButton.Enabled = False
            searchBox.Enabled = False
            hashOutput.Clear()
            UpdateEditCommands()
            status.Text = "Preparing private WIM edit..."
            Dim finished As Boolean = False
            Dim progress As IProgress(Of String) = New Progress(Of String)(Sub(message)
                If Not finished AndAlso editCancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = message
            End Sub)
            Try
                ' Keep the existing read-only browser worker alive: its source
                ' lock prevents normal writes/replacement during confirmation
                ' and editing. The native engine uses its own read-only lease.
                Dim output = Await Task.Run(Function() WimLibBridge.EditFileToNewWim(source, imageIndex, imagePath, mode, payload, destination, tokenSource.Token, progress))
                ' The atomic publication may already have completed when the
                ' user clicks Cancel. Report the returned success truthfully.
                finished = True
                status.Text = "New WIM verified and saved. Browser still shows the original."
                MessageBox.Show(Me, "Verified new WIM:" & Environment.NewLine & output & Environment.NewLine & Environment.NewLine &
                    "Reopen this file to browse or make further edits. The original was not modified.", "WIM edit complete", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Catch ex As OperationCanceledException
                finished = True
                status.Text = "Edit cancelled before publication. No new WIM published."
            Catch ex As Exception
                finished = True
                status.Text = "Edit failed. Original WIM unchanged."
                MessageBox.Show(Me, ex.Message, "WIM edit failed", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Finally
                editCancellation = Nothing
                tokenSource.Dispose()
                busy = False
                upButton.Enabled = currentPath <> "\"
                reloadButton.Enabled = True
                grid.Enabled = True
                searchBox.Enabled = True
                hashButton.Enabled = True
                UpdateEditCommands()
                If closePending Then Close()
            End Try
        End Function

        ' Read-only diagnostic: load actual fixture rows, verify that the edit
        ' controls follow folder/selection state, then render the populated
        ' browser at the measured monitor DPI. Never dispatch a write action.
        Friend Async Function PrepareEditLayoutAsync() As Task
            If addFileButton.Enabled OrElse replaceFileButton.Enabled OrElse deleteFileButton.Enabled OrElse cancelEditButton.Enabled Then Throw New IOException("Edit controls enabled before directory load.")
            Await NavigateAsync("\")
            If Not CanEditFolder() OrElse Not addFileButton.Enabled Then Throw New IOException("WIM edit layout fixture was not browsed.")
            grid.ClearSelection()
            If replaceFileButton.Enabled OrElse deleteFileButton.Enabled Then Throw New IOException("Edit controls enabled without file selection.")
            Dim folderIndex = Array.FindIndex(visibleEntries, Function(item) item.IsDirectory OrElse item.IsReparsePoint)
            If folderIndex >= 0 Then
                grid.CurrentCell = grid.Rows(folderIndex).Cells(0)
                grid.Rows(folderIndex).Selected = True
                If replaceFileButton.Enabled OrElse deleteFileButton.Enabled Then Throw New IOException("Edit controls enabled for directory/reparse entry.")
            End If
            Dim index = Array.FindIndex(visibleEntries, Function(item) IsOrdinaryEditEntry(item))
            If index < 0 Then Throw New IOException("WIM edit layout fixture lacks an ordinary file.")
            grid.CurrentCell = grid.Rows(index).Cells(0)
            grid.Rows(index).Selected = True
            If Not replaceFileButton.Enabled OrElse Not deleteFileButton.Enabled OrElse cancelEditButton.Enabled Then Throw New IOException("WIM edit controls not enabled for regular file.")
        End Function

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
