Option Strict On
Imports System
Imports System.Drawing
Imports System.IO
Imports System.Linq
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class DismInfScanWindow
        Inherits Form

        Private ReadOnly target As DismMountRecord
        Private ReadOnly folderBox As New TextBox() With {.Dock = DockStyle.Fill, .ReadOnly = True, .PlaceholderText = "Select driver folder"}
        Private ReadOnly chooseButton As New Button() With {.Text = "Choose folder...", .AutoSize = True}
        Private ReadOnly refreshButton As New Button() With {.Text = "Refresh", .AutoSize = True, .Enabled = False}
        Private ReadOnly cancelButton As New Button() With {.Text = "Cancel scan", .AutoSize = True, .Enabled = False}
        Private ReadOnly searchBox As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Search INF, provider, version or result"}
        Private ReadOnly filterBox As New ComboBox() With {.Dock = DockStyle.Fill, .DropDownStyle = ComboBoxStyle.DropDownList}
        Private ReadOnly status As New Label() With {.Dock = DockStyle.Fill, .AutoSize = True}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .VirtualMode = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}
        Private result As DismInfScanResult
        Private rows As DismInfCandidate() = Array.Empty(Of DismInfCandidate)()
        Private cancellation As CancellationTokenSource
        Private closePending As Boolean

        Public Sub New(mount As DismMountRecord, initialFolder As String)
            If mount Is Nothing Then Throw New ArgumentNullException(NameOf(mount))
            target = mount
            folderBox.Text = If(initialFolder, "")
            Text = "Driver Studio - INF comparison"
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            Size = New Size(1240, 730)
            MinimumSize = New Size(760, 470)
            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 5, .Padding = New Padding(12)}
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.Controls.Add(New Label() With {.Text = mount.ImagePath & " | Index " & mount.ImageIndex & " | Read-only comparison", .Dock = DockStyle.Fill, .AutoEllipsis = True, .Height = 24}, 0, 0)

            Dim sourceRow As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 4}
            sourceRow.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
            For i As Integer = 1 To 3
                sourceRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
            Next
            sourceRow.Controls.Add(folderBox, 0, 0)
            sourceRow.Controls.Add(chooseButton, 1, 0)
            sourceRow.Controls.Add(refreshButton, 2, 0)
            sourceRow.Controls.Add(cancelButton, 3, 0)
            layout.Controls.Add(sourceRow, 0, 1)
            Dim filters As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 2}
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 76))
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 24))
            filterBox.Items.AddRange(New Object() {"All", "Candidates", "Review / skipped"})
            filterBox.SelectedIndex = 0
            filters.Controls.Add(searchBox, 0, 0)
            filters.Controls.Add(filterBox, 1, 0)
            layout.Controls.Add(filters, 0, 2)
            For Each header In New String() {"INF path", "Provider", "Class", "Version", "Date", "Result", "Reason"}
                grid.Columns.Add(New DataGridViewTextBoxColumn() With {.HeaderText = header, .Name = header, .SortMode = DataGridViewColumnSortMode.NotSortable})
            Next
            grid.Columns(0).FillWeight = 200
            grid.Columns(6).FillWeight = 220
            grid.ShowCellToolTips = True
            layout.Controls.Add(grid, 0, 3)
            layout.Controls.Add(status, 0, 4)
            Me.Controls.Add(layout)

            AddHandler grid.CellValueNeeded, AddressOf ReadCell
            AddHandler grid.CellToolTipTextNeeded, AddressOf ReadTooltip
            AddHandler searchBox.TextChanged, Sub(sender, e) ApplyFilter()
            AddHandler filterBox.SelectedIndexChanged, Sub(sender, e) ApplyFilter()
            AddHandler chooseButton.Click, AddressOf ChooseFolder
            AddHandler refreshButton.Click, Async Sub(sender, e)
                                                Await ScanAsync()
                                            End Sub
            AddHandler cancelButton.Click, Sub(sender, e) RequestCancel()
            AddHandler FormClosing, AddressOf OnClosing
            AddHandler Shown, Async Sub(sender, e)
                                  If Directory.Exists(folderBox.Text) Then Await ScanAsync()
                              End Sub
            refreshButton.Enabled = Directory.Exists(folderBox.Text)
            status.Text = "Choose a source folder to compare. No drivers are installed by this window."
        End Sub

        Public ReadOnly Property SourceFolder As String
            Get
                Return folderBox.Text
            End Get
        End Property

        Private Async Sub ChooseFolder(sender As Object, e As EventArgs)
            If cancellation IsNot Nothing Then Return
            Using dialog As New FolderBrowserDialog() With {.Description = "Select a trusted driver repository", .ShowNewFolderButton = False}
                If Directory.Exists(folderBox.Text) Then dialog.SelectedPath = folderBox.Text
                If dialog.ShowDialog(Me) <> DialogResult.OK Then Return
                folderBox.Text = dialog.SelectedPath
            End Using
            Await ScanAsync()
        End Sub

        Private Sub RequestCancel()
            If cancellation Is Nothing Then Return
            cancellation.Cancel()
            cancelButton.Enabled = False
            status.Text = "Cancelling after the current native query..."
        End Sub

        Private Sub OnClosing(sender As Object, e As FormClosingEventArgs)
            If cancellation Is Nothing Then Return
            e.Cancel = True
            closePending = True
            RequestCancel()
        End Sub

        Private Async Function ScanAsync() As Task
            If cancellation IsNot Nothing OrElse Not Directory.Exists(folderBox.Text) Then Return
            Dim source = folderBox.Text
            Dim tokenSource As New CancellationTokenSource()
            cancellation = tokenSource
            result = Nothing
            grid.RowCount = 0
            rows = Array.Empty(Of DismInfCandidate)()
            chooseButton.Enabled = False
            refreshButton.Enabled = False
            cancelButton.Enabled = True
            searchBox.Enabled = False
            filterBox.Enabled = False
            status.Text = "Reading driver folder and mounted image..."
            Dim progress As New Progress(Of String)(Sub(message)
                                                        If cancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = message
                                                    End Sub)
            Try
                Dim scan = Await Task.Run(Function() DismNativeInventory.ScanDriverFolder(target, source, tokenSource.Token, progress))
                tokenSource.Token.ThrowIfCancellationRequested()
                result = scan
                ApplyFilter()
            Catch ex As OperationCanceledException
                status.Text = "Scan cancelled. Partial results discarded."
            Catch ex As Exception
                status.Text = "INF comparison failed: " & ex.Message
            Finally
                cancellation = Nothing
                tokenSource.Dispose()
                chooseButton.Enabled = True
                refreshButton.Enabled = Directory.Exists(folderBox.Text)
                cancelButton.Enabled = False
                searchBox.Enabled = True
                filterBox.Enabled = True
                If closePending Then Close()
            End Try
        End Function

        Private Shared Function ArchitectureText(value As UInteger) As String
            Select Case value
                Case 0UI : Return "x86"
                Case 9UI : Return "x64"
                Case 12UI : Return "ARM64"
                Case Else : Return "Unknown (" & value & ")"
            End Select
        End Function

        Private Shared Function PackageOf(item As DismInfCandidate) As DismDriverRecord
            Return If(item.Details Is Nothing, Nothing, item.Details.Package)
        End Function

        Private Function Matches(item As DismInfCandidate) As Boolean
            Dim mode = CStr(filterBox.SelectedItem)
            If mode = "Candidates" AndAlso Not item.Decision.Eligible Then Return False
            If mode = "Review / skipped" AndAlso item.Decision.Eligible Then Return False
            Dim term = searchBox.Text.Trim()
            If term.Length = 0 Then Return True
            If item.InfPath.Contains(term, StringComparison.OrdinalIgnoreCase) OrElse item.Decision.Status.Contains(term, StringComparison.OrdinalIgnoreCase) OrElse item.Decision.Reason.Contains(term, StringComparison.OrdinalIgnoreCase) Then Return True
            Dim package = PackageOf(item)
            Return package IsNot Nothing AndAlso package.Matches(term, True)
        End Function

        Private Sub ApplyFilter()
            If result Is Nothing Then Return
            grid.RowCount = 0
            rows = result.Candidates.Where(Function(item) Matches(item)).ToArray()
            grid.RowCount = rows.Length
            grid.Invalidate()
            status.Text = ArchitectureText(result.Architecture) & " | " & rows.Length & "/" & result.Candidates.Count & " INF shown | " & result.Candidates.Where(Function(item) item.Decision.Eligible).Count() & " candidates | " & result.SkippedLinks & " links skipped. Candidates need review; no driver changes performed."
        End Sub

        Private Sub ReadCell(sender As Object, e As DataGridViewCellValueEventArgs)
            If e.RowIndex < 0 OrElse e.RowIndex >= rows.Length Then Return
            Dim item = rows(e.RowIndex)
            Dim package = PackageOf(item)
            Select Case e.ColumnIndex
                Case 0 : e.Value = If(result Is Nothing, item.InfPath, Path.GetRelativePath(result.Folder, item.InfPath))
                Case 1 : e.Value = If(package Is Nothing, "", package.Provider)
                Case 2 : e.Value = If(package Is Nothing, "", package.ClassName)
                Case 3 : e.Value = If(package Is Nothing, "", package.Version)
                Case 4 : e.Value = If(package Is Nothing, "", package.DriverDate)
                Case 5 : e.Value = item.Decision.Status
                Case 6 : e.Value = item.Decision.Reason
            End Select
        End Sub

        Private Sub ReadTooltip(sender As Object, e As DataGridViewCellToolTipTextNeededEventArgs)
            If e.RowIndex < 0 OrElse e.RowIndex >= rows.Length Then Return
            Dim item = rows(e.RowIndex)
            If e.ColumnIndex = 0 Then e.ToolTipText = item.InfPath
            If e.ColumnIndex = 5 OrElse e.ColumnIndex = 6 Then e.ToolTipText = item.Decision.Reason
        End Sub
    End Class
End Namespace
