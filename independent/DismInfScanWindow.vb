Option Strict On
Imports System
Imports System.Drawing
Imports System.Diagnostics
Imports System.Collections.Generic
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
        Private ReadOnly cancelOperationButton As New Button() With {.Text = "Cancel scan", .AutoSize = True, .Enabled = False}
        Private ReadOnly searchBox As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Search INF, provider, version or result"}
        Private ReadOnly filterBox As New ComboBox() With {.Dock = DockStyle.Fill, .DropDownStyle = ComboBoxStyle.DropDownList}
        Private ReadOnly auditButton As New Button() With {.Text = "Audit package", .AutoSize = True, .Enabled = False}
        Private ReadOnly addButton As New Button() With {.Text = "Add selected to WIM", .AutoSize = True, .Enabled = False}
        Private ReadOnly selectNewButton As New Button() With {.Text = "Select new", .AutoSize = True, .Enabled = False}
        Private ReadOnly clearButton As New Button() With {.Text = "Clear all", .AutoSize = True, .Enabled = False}
        Private ReadOnly selectionTips As New ToolTip()
        Private ReadOnly chosen As New HashSet(Of DismInfCandidate)()
        Private ReadOnly filterTimer As New System.Windows.Forms.Timer() With {.Interval = 180}
        Private filtering As Boolean
        Private visibleCandidates As New HashSet(Of DismInfCandidate)()
        Private hasNewInView As Boolean
        Private stageActive As Boolean
        Private ReadOnly status As New Label() With {.Dock = DockStyle.Fill, .AutoSize = True, .UseMnemonic = False}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = False, .VirtualMode = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .MultiSelect = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}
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
            AutoScaleDimensions = New SizeF(96.0F, 96.0F)
            AutoScaleMode = AutoScaleMode.Dpi
            Size = New Size(1120, 700)
            MinimumSize = New Size(640, 400)
            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 7, .Padding = New Padding(8)}
            layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            ' Keep the mount mode and index visible even when the path needs ellipsis.
            Dim context = "Index " & mount.ImageIndex & If(mount.Mode = 0, " | Read/write mount", " | Read-only comparison")
            layout.Controls.Add(New Label() With {.Text = context & " | " & mount.ImagePath, .UseMnemonic = False, .Dock = DockStyle.Fill, .AutoEllipsis = True, .Height = 24}, 0, 0)

            ' Give the path its own row; action buttons may wrap on narrow
            ' screens instead of squeezing or clipping the source field.
            layout.Controls.Add(folderBox, 0, 1)
            Dim sourceActions As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            sourceActions.Controls.Add(chooseButton)
            sourceActions.Controls.Add(refreshButton)
            sourceActions.Controls.Add(cancelOperationButton)
            layout.Controls.Add(sourceActions, 0, 2)
            Dim filters As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 2}
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 76))
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 24))
            filterBox.Items.AddRange(New Object() {"All", "Candidates", "Review / skipped", "New INF families", "Newer versions", "Same date/version", "CopyINF", "Include / Needs", "Selected"})
            filterBox.SelectedIndex = 0
            filters.Controls.Add(searchBox, 0, 0)
            filters.Controls.Add(filterBox, 1, 0)
            layout.Controls.Add(filters, 0, 3)
            For Each header In New String() {"INF path", "Provider", "Class", "Version", "Date", "Result", "Reason"}
                grid.Columns.Add(New DataGridViewTextBoxColumn() With {.HeaderText = header, .Name = header, .ReadOnly = True, .SortMode = DataGridViewColumnSortMode.NotSortable})
            Next
            grid.Columns.Add(New DataGridViewCheckBoxColumn() With {.Name = "Include", .HeaderText = "Add", .FillWeight = 45, .SortMode = DataGridViewColumnSortMode.NotSortable})
            grid.Columns(0).FillWeight = 170
            grid.Columns(6).FillWeight = 200
            grid.Columns(7).DisplayIndex = 0
            grid.Columns(7).MinimumWidth = 44
            grid.Columns(7).FillWeight = 40
            grid.Columns(0).MinimumWidth = 110
            grid.Columns(5).MinimumWidth = 82
            grid.Columns(6).MinimumWidth = 120
            grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None
            grid.ShowCellToolTips = True
            layout.Controls.Add(grid, 0, 4)
            Dim actions As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .FlowDirection = FlowDirection.RightToLeft, .WrapContents = True}
            actions.Controls.Add(addButton)
            actions.Controls.Add(clearButton)
            actions.Controls.Add(selectNewButton)
            actions.Controls.Add(auditButton)
            selectionTips.SetToolTip(selectNewButton, "Replace all selections with visible, unambiguous new INF families. Excludes upgrades and boot-critical packages.")
            selectionTips.SetToolTip(clearButton, "Clear all checks, including those hidden by filters.")
            AddHandler selectNewButton.Click, Sub(sender, e) ChangeChecks(True)
            AddHandler clearButton.Click, Sub(sender, e) ChangeChecks(False)
            layout.Controls.Add(actions, 0, 5)
            layout.Controls.Add(status, 0, 6)
            AddHandler layout.SizeChanged, Sub(sender, e)
                                               status.MaximumSize = New Size(Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal - status.Margin.Horizontal), 0)
                                           End Sub
            Me.Controls.Add(layout)

            AddHandler grid.CellValueNeeded, AddressOf ReadCell
            AddHandler grid.CellValuePushed, AddressOf WriteCell
            AddHandler grid.CellBeginEdit, Sub(sender, e)
                                               If e.ColumnIndex <> 7 OrElse e.RowIndex < 0 OrElse e.RowIndex >= rows.Length OrElse cancellation IsNot Nothing OrElse target.Mode <> 0 OrElse Not rows(e.RowIndex).Decision.Eligible OrElse result Is Nothing OrElse (result.Architecture <> 9UI AndAlso result.Architecture <> 12UI) Then e.Cancel = True
                                           End Sub
            AddHandler grid.CurrentCellDirtyStateChanged, Sub(sender, e)
                                                              If grid.IsCurrentCellDirty Then grid.CommitEdit(DataGridViewDataErrorContexts.Commit)
                                                          End Sub
            AddHandler addButton.Click, AddressOf AddSelected
            AddHandler auditButton.Click, AddressOf AuditSelectedPackage
            AddHandler grid.SelectionChanged, Sub(sender, e)
                                                  If Not filtering Then UpdateAuditButton()
                                              End Sub
            AddHandler grid.CellToolTipTextNeeded, AddressOf ReadTooltip
            AddHandler searchBox.TextChanged, Sub(sender, e)
                                                  filterTimer.Stop()
                                                  If result IsNot Nothing AndAlso cancellation Is Nothing Then filterTimer.Start()
                                              End Sub
            AddHandler filterTimer.Tick, Sub(sender, e)
                                             filterTimer.Stop()
                                             If cancellation Is Nothing Then ApplyFilter()
                                         End Sub
            AddHandler filterBox.SelectedIndexChanged, Sub(sender, e)
                                                           filterTimer.Stop()
                                                           ApplyFilter()
                                                       End Sub
            AddHandler FormClosed, Sub(sender, e)
                                       filterTimer.Dispose()
                                       selectionTips.Dispose()
                                   End Sub
            AddHandler chooseButton.Click, AddressOf ChooseFolder
            AddHandler refreshButton.Click, Async Sub(sender, e)
                                                Await ScanAsync()
                                            End Sub
            AddHandler cancelOperationButton.Click, Sub(sender, e) RequestCancel()
            AddHandler FormClosing, AddressOf HandleWindowClosing
            AddHandler Shown, Async Sub(sender, e)
                                  If Directory.Exists(folderBox.Text) Then Await ScanAsync()
                              End Sub
            IndependentWindowLayout.Attach(Me, New Size(640, 400))
            refreshButton.Enabled = Directory.Exists(folderBox.Text)
            status.Text = "Choose a trusted driver folder to compare."
        End Sub

        ' A native package audit can emit thousands of status updates.
        ' Throttle before posting to the UI synchronization context.
        Private NotInheritable Class ScanProgress
            Implements IProgress(Of String)
            Private ReadOnly receiver As IProgress(Of String)
            Private last As Long
            Private started As Boolean
            Public Sub New(callback As Action(Of String))
                receiver = New Progress(Of String)(callback)
            End Sub
            Public Sub Report(message As String) Implements IProgress(Of String).Report
                Dim now = Stopwatch.GetTimestamp()
                If started AndAlso Stopwatch.GetElapsedTime(last, now).TotalMilliseconds < 100 Then Return
                started = True
                last = now
                receiver.Report(message)
            End Sub
        End Class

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
            cancelOperationButton.Enabled = False
            status.Text = If(stageActive, "Stopping after the current package is verified...", "Cancelling after the current native query...")
        End Sub

        Private Sub HandleWindowClosing(sender As Object, e As FormClosingEventArgs)
            If cancellation Is Nothing Then Return
            e.Cancel = True
            closePending = True
            RequestCancel()
        End Sub

        Private Async Function ScanAsync() As Task
            If cancellation IsNot Nothing OrElse Not Directory.Exists(folderBox.Text) Then Return
            filterTimer.Stop()
            Dim source = folderBox.Text
            Dim tokenSource As New CancellationTokenSource()
            cancellation = tokenSource
            result = Nothing
            chosen.Clear()
            addButton.Enabled = False
            selectNewButton.Enabled = False
            clearButton.Enabled = False
            auditButton.Enabled = False
            grid.RowCount = 0
            rows = Array.Empty(Of DismInfCandidate)()
            visibleCandidates.Clear()
            hasNewInView = False
            chooseButton.Enabled = False
            refreshButton.Enabled = False
            cancelOperationButton.Enabled = True
            searchBox.Enabled = False
            filterBox.Enabled = False
            status.Text = "Reading driver folder and mounted image..."
            Dim progress As New ScanProgress(Sub(message)
                                                        If cancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = message
                                                    End Sub)
            Try
                Dim scan = Await Task.Run(Function() DismNativeInventory.ScanDriverFolder(target, source, tokenSource.Token, progress))
                tokenSource.Token.ThrowIfCancellationRequested()
                result = scan
                If target.Mode = 0 Then
                    For Each item In DismDriverStagePolicy.DefaultSelection(scan)
                        chosen.Add(item)
                    Next
                End If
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
                cancelOperationButton.Enabled = False
                searchBox.Enabled = True
                filterBox.Enabled = True
                UpdateSelectionStatus()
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
            If mode = "Selected" AndAlso Not chosen.Contains(item) Then Return False
            If mode = "New INF families" AndAlso item.Decision.Status <> "New INF family" Then Return False
            If mode = "Newer versions" AndAlso item.Decision.Status <> "Newer candidate" Then Return False
            If mode = "Same date/version" AndAlso item.Decision.Status <> "Same date/version" Then Return False
            If mode = "CopyINF" AndAlso (item.DependencyAudit Is Nothing OrElse item.DependencyAudit.CopyInfReferences.Count = 0) Then Return False
            If mode = "Include / Needs" AndAlso (item.DependencyAudit Is Nothing OrElse item.DependencyAudit.TargetFiles.Count = 0) Then Return False
            Dim term = searchBox.Text.Trim()
            If term.Length = 0 Then Return True
            If item.InfPath.Contains(term, StringComparison.OrdinalIgnoreCase) OrElse item.Decision.Status.Contains(term, StringComparison.OrdinalIgnoreCase) OrElse item.Decision.Reason.Contains(term, StringComparison.OrdinalIgnoreCase) Then Return True
            Dim package = PackageOf(item)
            Return package IsNot Nothing AndAlso package.Matches(term, True)
        End Function

        Private Sub ApplyFilter()
            If result Is Nothing OrElse filtering Then Return
            filterTimer.Stop()
            Dim previous As DismInfCandidate = Nothing
            If grid.CurrentCell IsNot Nothing AndAlso grid.CurrentCell.RowIndex >= 0 AndAlso grid.CurrentCell.RowIndex < rows.Length Then previous = rows(grid.CurrentCell.RowIndex)
            Dim previousColumn = If(grid.CurrentCell Is Nothing, 0, grid.CurrentCell.ColumnIndex)
            Dim nextRows = result.Candidates.Where(Function(item) Matches(item)).ToArray()
            If Not rows.SequenceEqual(nextRows) Then
                filtering = True
                grid.SuspendLayout()
                Try
                    grid.EndEdit()
                    grid.RowCount = 0
                    rows = nextRows
                    visibleCandidates = New HashSet(Of DismInfCandidate)(rows)
                    hasNewInView = rows.Any(Function(item) item.Decision.Eligible AndAlso item.Decision.Status = "New INF family")
                    grid.RowCount = rows.Length
                    If previous IsNot Nothing Then
                        Dim index = Array.IndexOf(rows, previous)
                        If index >= 0 Then grid.CurrentCell = grid.Rows(index).Cells(previousColumn)
                    End If
                Finally
                    grid.ResumeLayout()
                    filtering = False
                End Try
                grid.Invalidate()
            End If
            UpdateSelectionStatus()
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
                Case 7 : e.Value = chosen.Contains(item)
            End Select
        End Sub

        Private Sub ChangeChecks(onlyNew As Boolean)
            If cancellation IsNot Nothing OrElse result Is Nothing OrElse target.Mode <> 0 OrElse filtering Then Return
            If grid.IsCurrentCellInEditMode AndAlso Not grid.EndEdit() Then Return
            ' Apply a pending search immediately, even if the debounce timer
            ' has not fired and the user never clicked inside the grid.
            ApplyFilter()
            Dim replacement As IReadOnlyList(Of DismInfCandidate) = Array.Empty(Of DismInfCandidate)()
            If onlyNew Then
                Try
                    replacement = DismDriverStagePolicy.NewInView(result, visibleCandidates)
                Catch ex As InvalidOperationException
                    status.Text = ex.Message & " Selection unchanged."
                    Return
                End Try
                If replacement.Count = 0 Then
                    status.Text = "No unambiguous, non-boot-critical new packages in this view. Selection unchanged."
                    Return
                End If
            End If
            chosen.Clear()
            chosen.UnionWith(replacement)
            ApplyFilter()
            grid.InvalidateColumn(7)
        End Sub

        Private Sub UpdateAddButton()
            addButton.Enabled = False
            If result Is Nothing OrElse target.Mode <> 0 OrElse cancellation IsNot Nothing OrElse chosen.Count = 0 Then Return
            Try
                DismDriverStagePolicy.ValidateSelection(result, chosen.ToArray())
                addButton.Enabled = True
            Catch ex As Exception
                ' Invalid selections remain visible for correction.
            End Try
        End Sub

        Private Sub UpdateSelectionStatus()
            If result Is Nothing Then Return
            UpdateAddButton()
            UpdateAuditButton()
            Dim canSelect = cancellation Is Nothing AndAlso target.Mode = 0 AndAlso (result.Architecture = 9UI OrElse result.Architecture = 12UI)
            selectNewButton.Enabled = canSelect AndAlso hasNewInView
            clearButton.Enabled = canSelect AndAlso chosen.Count > 0
            Dim hidden = chosen.Where(Function(item) Not visibleCandidates.Contains(item)).Count()
            status.Text = ArchitectureText(result.Architecture) & " | " & rows.Length & "/" & result.Candidates.Count & " INF shown | " & chosen.Count & " selected (" & hidden & " hidden by filters) | " & result.SkippedLinks & " links skipped."
            If target.Mode <> 0 Then
                status.Text &= " Read-only mount."
            ElseIf result.Architecture <> 9UI AndAlso result.Architecture <> 12UI Then
                status.Text &= " Staging unavailable on this architecture."
            ElseIf chosen.Count > 0 AndAlso Not addButton.Enabled AndAlso cancellation Is Nothing Then
                status.Text &= " Review duplicates or selection limit."
            End If
        End Sub

        Private Sub WriteCell(sender As Object, e As DataGridViewCellValueEventArgs)
            If e.ColumnIndex <> 7 OrElse e.RowIndex < 0 OrElse e.RowIndex >= rows.Length OrElse result Is Nothing OrElse cancellation IsNot Nothing OrElse target.Mode <> 0 Then Return
            Dim item = rows(e.RowIndex)
            If Not item.Decision.Eligible Then Return
            If TypeOf e.Value Is Boolean AndAlso CBool(e.Value) Then
                chosen.Add(item)
            Else
                chosen.Remove(item)
            End If
            ' Avoid changing the virtual row count inside CellValuePushed.
            If CStr(filterBox.SelectedItem) = "Selected" Then
                filterTimer.Stop()
                filterTimer.Start()
            End If
            UpdateSelectionStatus()
        End Sub

        Private Async Sub AddSelected(sender As Object, e As EventArgs)
            If cancellation IsNot Nothing OrElse result Is Nothing OrElse target.Mode <> 0 Then Return
            grid.EndEdit()
            Dim scan = result
            Dim selected = scan.Candidates.Where(Function(item) chosen.Contains(item)).ToArray()
            Try
                DismDriverStagePolicy.ValidateSelection(scan, selected)
            Catch ex As Exception
                MessageBox.Show(Me, ex.Message, "Driver selection", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                Return
            End Try
            Dim names = selected.Select(Function(item) Path.GetRelativePath(scan.Folder, item.InfPath) & " | " & item.Decision.Status & If(item.Details.Package.BootCritical, " | BOOT CRITICAL", "") & If(item.CopyInfGraph Is Nothing, "", Environment.NewLine & "  CopyINF: " & String.Join(", ", If(item.CopyInfGraph Is Nothing, Array.Empty(Of String)(), item.CopyInfGraph.Nodes.Select(Function(node) node.RelativeInf & If(node.Details.Package.BootCritical, " (BOOT CRITICAL)", "")).ToArray()))))
            Dim warning = "Stage " & selected.Length & " selected packages into this mounted image?" & Environment.NewLine & target.ImagePath & Environment.NewLine & "Index " & target.ImageIndex & " | " & target.MountPath & Environment.NewLine & Environment.NewLine & "Source file hashes and trust must match the scan. After each write, the published INF and required DriverStore INF/CAT/payload bytes must match the reviewed package. A failed verification stops the batch. Mixed OEM folders and CopyINF graphs use isolated copies containing only independently reviewed catalog members. Missing dependencies may cause DISM to fail. Device and OS compatibility are not established. Use only a trusted driver repository. Existing drivers will not be removed. Changes are NOT committed automatically. Stop takes effect between packages; earlier changes remain staged." & Environment.NewLine & Environment.NewLine & String.Join(Environment.NewLine, names)
            Using review As New Form() With {.Text = "Review driver integration", .StartPosition = FormStartPosition.CenterParent, .AutoScaleMode = AutoScaleMode.Dpi, .Size = New Size(800, 540), .MinimumSize = New Size(520, 340)}
                Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 2, .Padding = New Padding(12)}
                layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
                layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                Dim details As New TextBox() With {.Dock = DockStyle.Fill, .ReadOnly = True, .Multiline = True, .ScrollBars = ScrollBars.Both, .Text = warning}
                Dim actions As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .FlowDirection = FlowDirection.RightToLeft}
                Dim cancel As New Button() With {.Text = "Cancel", .AutoSize = True, .DialogResult = DialogResult.Cancel}
                Dim confirm As New Button() With {.Text = "Add drivers", .AutoSize = True, .DialogResult = DialogResult.OK}
                actions.Controls.Add(cancel)
                actions.Controls.Add(confirm)
                layout.Controls.Add(details, 0, 0)
                layout.Controls.Add(actions, 0, 1)
                review.Controls.Add(layout)
                review.CancelButton = cancel
                IndependentWindowLayout.Attach(review, New Size(520, 340))
                If review.ShowDialog(Me) <> DialogResult.OK Then Return
            End Using
            Dim tokenSource As New CancellationTokenSource()
            cancellation = tokenSource
            stageActive = True
            addButton.Enabled = False
            selectNewButton.Enabled = False
            clearButton.Enabled = False
            auditButton.Enabled = False
            chooseButton.Enabled = False
            refreshButton.Enabled = False
            cancelOperationButton.Enabled = True
            cancelOperationButton.Text = "Stop after package"
            grid.Enabled = False
            searchBox.Enabled = False
            filterBox.Enabled = False
            status.Text = "Revalidating selected drivers..."
            Dim progress As New ScanProgress(Sub(message)
                                                        If cancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = "Staging " & message
                                                    End Sub)
            Dim report As DismDriverStageResult = Nothing
            Dim failure As String = ""
            Try
                report = Await Task.Run(Function() DismNativeInventory.StageSelectedDrivers(target, scan, selected, tokenSource.Token, progress))
            Catch ex As OperationCanceledException
                failure = "Cancelled. Review mounted inventory before committing."
            Catch ex As Exception
                failure = ex.Message & Environment.NewLine & "Refresh mounted inventory before committing or retrying."
            Finally
                stageActive = False
                cancellation = Nothing
                tokenSource.Dispose()
                chosen.Clear()
                result = Nothing
                grid.RowCount = 0
                rows = Array.Empty(Of DismInfCandidate)()
                visibleCandidates.Clear()
                hasNewInView = False
                chooseButton.Enabled = True
                refreshButton.Enabled = Directory.Exists(folderBox.Text)
                cancelOperationButton.Enabled = False
                cancelOperationButton.Text = "Cancel scan"
                grid.Enabled = True
                searchBox.Enabled = True
                filterBox.Enabled = True
                status.Text = "Driver operation ended. Review report and refresh."
            End Try
            If report IsNot Nothing Then
                ShowStageReport(report)
            Else
                MessageBox.Show(Me, failure, "Driver integration", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            End If
            If closePending Then
                Close()
            Else
                Await ScanAsync()
            End If
        End Sub

        Private Sub ShowStageReport(report As DismDriverStageResult)
            Using dialog As New Form() With {.Text = "Driver integration report", .StartPosition = FormStartPosition.CenterParent, .AutoScaleMode = AutoScaleMode.Dpi, .Size = New Size(1000, 620), .MinimumSize = New Size(600, 400)}
                Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 3, .Padding = New Padding(12)}
                layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                Dim verified = report.Rows.Where(Function(item) item.State = "Staged").Count()
                Dim uncertain = report.Rows.Any(Function(item) item.State = "Not verified") OrElse Not String.IsNullOrEmpty(report.SessionWarning)
                Dim summary As New Label() With {.AutoSize = True, .Text = verified & "/" & report.Requested & " packages verified as staged (including DriverStore payloads). Changes are not committed. " & If(uncertain, "WARNING: Unverified changes may exist. Do not commit until reviewed; discard the mount if necessary. ", "") & report.SessionWarning}
                Dim table As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .RowHeadersVisible = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText}
                For Each header In New String() {"INF path", "Published INF", "State", "Detail"}
                    table.Columns.Add(header, header)
                Next
                For Each item In report.Rows
                    table.Rows.Add(item.InfPath, item.PublishedName, item.State, item.Detail)
                Next
                Dim closeButton As New Button() With {.Text = "Close", .AutoSize = True, .Anchor = AnchorStyles.Right, .DialogResult = DialogResult.OK}
                layout.Controls.Add(summary, 0, 0)
                layout.Controls.Add(table, 0, 1)
                layout.Controls.Add(closeButton, 0, 2)
                dialog.Controls.Add(layout)
                dialog.CancelButton = closeButton
                IndependentWindowLayout.Attach(dialog, New Size(600, 400))
                dialog.ShowDialog(Me)
            End Using
        End Sub

        Private Function HighlightedPackage() As DismInfCandidate
            If result Is Nothing OrElse grid.SelectedRows.Count <> 1 Then Return Nothing
            Dim index = grid.SelectedRows(0).Index
            If index < 0 OrElse index >= rows.Length Then Return Nothing
            Dim item = rows(index)
            Dim package = PackageOf(item)
            If package Is Nothing OrElse String.IsNullOrWhiteSpace(package.Catalog) Then Return Nothing
            Return item
        End Function

        Private Sub UpdateAuditButton()
            Dim item = HighlightedPackage()
            auditButton.Enabled = cancellation Is Nothing AndAlso item IsNot Nothing
            auditButton.Text = If(item IsNot Nothing AndAlso item.PackageAudit IsNot Nothing, "Package details", "Audit package")
        End Sub

        Private Async Sub AuditSelectedPackage(sender As Object, e As EventArgs)
            If cancellation IsNot Nothing Then Return
            Dim item = HighlightedPackage()
            If item Is Nothing Then Return
            If item.PackageAudit IsNot Nothing Then
                ShowPackageAudit(item, item.PackageAudit, True)
                Return
            End If
            Dim catalog = item.Details.Package.Catalog
            Dim tokenSource As New CancellationTokenSource()
            cancellation = tokenSource
            addButton.Enabled = False
            selectNewButton.Enabled = False
            clearButton.Enabled = False
            auditButton.Enabled = False
            chooseButton.Enabled = False
            refreshButton.Enabled = False
            cancelOperationButton.Enabled = True
            cancelOperationButton.Text = "Cancel audit"
            grid.Enabled = False
            searchBox.Enabled = False
            filterBox.Enabled = False
            status.Text = "Auditing the highlighted INF package..."
            Dim progress As New ScanProgress(Sub(message)
                                                        If cancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = "Auditing " & message
                                                    End Sub)
            Dim report As DismPackageAuditResult = Nothing
            Dim failure As String = ""
            Try
                report = Await Task.Run(Function() DismDriverPackageAudit.Audit(item.InfPath, catalog, tokenSource.Token, progress))
                tokenSource.Token.ThrowIfCancellationRequested()
            Catch ex As OperationCanceledException
                report = Nothing
                failure = "Package audit cancelled."
            Catch ex As Exception
                report = Nothing
                failure = "Package audit could not finish: " & ex.Message
            Finally
                cancellation = Nothing
                tokenSource.Dispose()
                chooseButton.Enabled = True
                refreshButton.Enabled = Directory.Exists(folderBox.Text)
                cancelOperationButton.Enabled = False
                cancelOperationButton.Text = "Cancel scan"
                grid.Enabled = True
                searchBox.Enabled = True
                filterBox.Enabled = True
                UpdateSelectionStatus()
            End Try
            If closePending Then
                Close()
                Return
            End If
            If report Is Nothing Then
                status.Text = failure
            Else
                ShowPackageAudit(item, report)
            End If
        End Sub

        Private Sub ShowPackageAudit(item As DismInfCandidate, report As DismPackageAuditResult, Optional scanSnapshot As Boolean = False)
            Using dialog As New Form() With {.Text = "Driver Studio - Package audit", .StartPosition = FormStartPosition.CenterParent, .AutoScaleMode = AutoScaleMode.Dpi, .Size = New Size(1120, 650), .MinimumSize = New Size(640, 420)}
                Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 4, .Padding = New Padding(12)}
                layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                Dim verified = report.Rows.Where(Function(entry) entry.Trusted).Count()
                Dim summary As New Label() With {.AutoSize = True, .Text = If(scanSnapshot, "Scan snapshot (Refresh to recheck). ", "Current package audit. ") & verified & "/" & report.Rows.Count & " present files verified against the selected CAT. " & If(report.UsesProjection, "Unverified members are excluded from this CAT's projection. ", "") & "Dependency completeness and target kernel policy are not guaranteed. No changes made."}
                Dim detailsText = item.InfPath & Environment.NewLine & "CAT SHA-256: " & report.CatalogSha256
                If scanSnapshot AndAlso item.CopyInfGraph IsNot Nothing Then detailsText &= Environment.NewLine & "CopyINF graph: " & String.Join(", ", item.CopyInfGraph.Nodes.Select(Function(node) node.RelativeInf))
                If scanSnapshot AndAlso item.DependencyAudit IsNot Nothing Then detailsText &= Environment.NewLine & "Target INF dependencies: " & String.Join(", ", item.DependencyAudit.TargetFiles.Keys)
                Dim info As New TextBox() With {.Dock = DockStyle.Fill, .ReadOnly = True, .Multiline = True, .WordWrap = False, .ScrollBars = ScrollBars.Both, .Height = If(scanSnapshot, 90, 62), .Text = detailsText}
                Dim table As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText}
                For Each header In New String() {"Relative file", "CAT membership / trust", "SHA-256", "Detail"}
                    table.Columns.Add(header, header)
                Next
                table.Columns(1).FillWeight = 65
                table.Columns(3).FillWeight = 180
                For Each entry In report.Rows
                    table.Rows.Add(entry.RelativePath, If(entry.Trusted, "Verified", "Not verified"), entry.Sha256, entry.Detail)
                Next
                Dim closeButton As New Button() With {.Text = "Close", .AutoSize = True, .Anchor = AnchorStyles.Right, .DialogResult = DialogResult.OK}
                layout.Controls.Add(summary, 0, 0)
                layout.Controls.Add(info, 0, 1)
                layout.Controls.Add(table, 0, 2)
                layout.Controls.Add(closeButton, 0, 3)
                dialog.Controls.Add(layout)
                dialog.CancelButton = closeButton
                IndependentWindowLayout.Attach(dialog, New Size(640, 420))
                dialog.ShowDialog(Me)
            End Using
        End Sub

        Private Sub ReadTooltip(sender As Object, e As DataGridViewCellToolTipTextNeededEventArgs)
            If e.RowIndex < 0 OrElse e.RowIndex >= rows.Length Then Return
            Dim item = rows(e.RowIndex)
            If e.ColumnIndex = 0 Then e.ToolTipText = item.InfPath
            If e.ColumnIndex = 5 OrElse e.ColumnIndex = 6 Then
                e.ToolTipText = item.Decision.Reason
                If item.CatalogAudit IsNot Nothing Then e.ToolTipText &= Environment.NewLine & item.CatalogAudit.Status & ": " & item.CatalogAudit.Detail
            End If
        End Sub
    End Class
End Namespace
