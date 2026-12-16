Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.IO
Imports System.Linq
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class WimTreeCompareWindow
        Inherits Form

        Private ReadOnly sourcePath As String
        Private ReadOnly leftIndex As Integer
        Private ReadOnly rightIndex As Integer
        Private ReadOnly scanButton As New Button() With {.Text = "Compare", .AutoSize = True}
        Private ReadOnly cancelOperationButton As New Button() With {.Text = "Cancel scan", .AutoSize = True, .Enabled = False}
        Private ReadOnly batchButton As New Button() With {.Text = "SHA-256 selected", .AutoSize = True, .Enabled = False}
        Private ReadOnly exportButton As New Button() With {.Text = "Export CSV", .AutoSize = True, .Enabled = False}
        Private ReadOnly recursiveBox As New CheckBox() With {.Text = "Include subfolders", .Checked = True, .AutoSize = True}
        Private ReadOnly filterBox As New ComboBox() With {.Dock = DockStyle.Fill, .DropDownStyle = ComboBoxStyle.DropDownList}
        Private ReadOnly searchBox As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Filter image paths"}
        Private ReadOnly status As New Label() With {.Dock = DockStyle.Fill, .AutoSize = True}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .VirtualMode = True, .RowHeadersVisible = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText}
        Private ReadOnly debounce As New System.Windows.Forms.Timer() With {.Interval = 250}
        Private scanCancellation As CancellationTokenSource
        Private scanResult As WimTreeComparisonResult
        Private visibleRows As New List(Of WimTreeRow)()
        Private scannedRecursive As Boolean

        Public Sub New(source As String, left As Integer, right As Integer)
            sourcePath = source
            leftIndex = left
            rightIndex = right
            Text = "WIM 360 - File tree comparison"
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            MinimumSize = New Size(760, 460)
            Size = New Size(1160, 730)

            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 5, .Padding = New Padding(12)}
            layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            Dim caption As New Label() With {.Text = "Index " & left & " vs " & right & " - read-only path and attribute comparison", .AutoSize = True}
            layout.Controls.Add(caption, 0, 0)
            Dim commands As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            commands.Controls.Add(recursiveBox)
            commands.Controls.Add(scanButton)
            commands.Controls.Add(cancelOperationButton)
            commands.Controls.Add(batchButton)
            commands.Controls.Add(exportButton)
            layout.Controls.Add(commands, 0, 1)
            Dim filters As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .ColumnCount = 2}
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 30))
            filters.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 70))
            filterBox.Items.AddRange(New Object() {"All", "Differences", "Left only", "Right only", "Metadata differs", "Size differs", "Stream count differs", "Stored SHA-1 differs", "Stored SHA-1 matches", "Both - unverified", "Unknown left", "Unknown right"})
            filterBox.SelectedIndex = 0
            filters.Controls.Add(filterBox, 0, 0)
            filters.Controls.Add(searchBox, 1, 0)
            layout.Controls.Add(filters, 0, 2)
            grid.Columns.Add("Path", "Image path")
            grid.Columns.Add("LeftKind", "Index " & left)
            grid.Columns.Add("RightKind", "Index " & right)
            grid.Columns.Add("LeftSize", "Left bytes")
            grid.Columns.Add("RightSize", "Right bytes")
            grid.Columns.Add("Result", "Result")
            grid.Columns(0).FillWeight = 240
            grid.Columns(5).FillWeight = 150
            For Each column As DataGridViewColumn In grid.Columns
                column.SortMode = DataGridViewColumnSortMode.NotSortable
            Next
            layout.Controls.Add(grid, 0, 3)
            layout.Controls.Add(status, 0, 4)
            Me.Controls.Add(layout)
            IndependentWindowLayout.Attach(Me, New Size(760, 460))
            status.Text = "Select Compare. File hashes and file data are not verified."
            AddHandler grid.CellValueNeeded, AddressOf ReadCell
            AddHandler scanButton.Click, AddressOf StartScan
            AddHandler cancelOperationButton.Click, Sub(sender, e) RequestCancellation()
            AddHandler exportButton.Click, AddressOf ExportCsv
            AddHandler batchButton.Click, AddressOf StartBatch
            AddHandler grid.SelectionChanged, Sub(sender, e) UpdateBatchButton()
            AddHandler filterBox.SelectedIndexChanged, Sub(sender, e) ApplyFilter()
            AddHandler searchBox.TextChanged, Sub(sender, e)
                                                  debounce.Stop()
                                                  debounce.Start()
                                              End Sub
            AddHandler debounce.Tick, Sub(sender, e)
                                          debounce.Stop()
                                          ApplyFilter()
                                      End Sub
            AddHandler FormClosing, AddressOf HandleClosing
        End Sub

        Private Async Sub StartScan(sender As Object, e As EventArgs)
            If scanCancellation IsNot Nothing Then Return
            Dim tokenSource As New CancellationTokenSource()
            scanCancellation = tokenSource
            Dim recursive = recursiveBox.Checked
            scanResult = Nothing
            batchButton.Enabled = False
            visibleRows.Clear()
            grid.RowCount = 0
            scanButton.Enabled = False
            recursiveBox.Enabled = False
            exportButton.Enabled = False
            cancelOperationButton.Enabled = True
            status.Text = "Reading both indexes..."
            Try
                Dim result = Await Task.Run(Function() WimLibBridge.CompareTrees(sourcePath, leftIndex, rightIndex, recursive, tokenSource.Token))
                If IsDisposed OrElse Disposing Then Return
                tokenSource.Token.ThrowIfCancellationRequested()
                scanResult = result
                scannedRecursive = recursive
                ApplyFilter()
            Catch ex As OperationCanceledException
                If Not IsDisposed AndAlso Not Disposing Then status.Text = "Cancelled. No incomplete comparison retained."
            Catch ex As Exception
                If Not IsDisposed AndAlso Not Disposing Then status.Text = "Comparison failed: " & ex.Message
            Finally
                scanCancellation = Nothing
                tokenSource.Dispose()
                If Not IsDisposed AndAlso Not Disposing Then
                    scanButton.Enabled = True
                    recursiveBox.Enabled = True
                    cancelOperationButton.Enabled = False
                    exportButton.Enabled = scanResult IsNot Nothing
                    UpdateBatchButton()
                End If
            End Try
        End Sub

        Private Sub RequestCancellation()
            If scanCancellation Is Nothing Then Return
            scanCancellation.Cancel()
            cancelOperationButton.Enabled = False
            status.Text = "Cancelling operation..."
        End Sub

        Private Sub HandleClosing(sender As Object, e As FormClosingEventArgs)
            If scanCancellation IsNot Nothing Then
                e.Cancel = True
                RequestCancellation()
            Else
                debounce.Stop()
                debounce.Dispose()
            End If
        End Sub

        Private Sub ApplyFilter()
            If scanResult Is Nothing Then Return
            Dim mode = CStr(filterBox.SelectedItem)
            Dim query = searchBox.Text.Trim()
            Dim rows As New List(Of WimTreeRow)()
            Dim confirmed As Integer = 0
            Dim unknown As Integer = 0
            For Each entry In scanResult.Rows
                Dim difference = entry.Status = "Left only" OrElse entry.Status = "Right only" OrElse entry.Status = "Metadata differs" OrElse entry.Status = "Size differs" OrElse entry.Status = "Stream count differs" OrElse entry.Status = "Stored SHA-1 differs"
                If difference Then confirmed += 1
                If entry.Status.StartsWith("Unknown", StringComparison.Ordinal) Then unknown += 1
                If mode = "Differences" Then
                    If Not difference Then Continue For
                ElseIf mode <> "All" AndAlso mode <> entry.Status Then
                    Continue For
                End If
                If query.Length > 0 AndAlso Not entry.Path.Contains(query, StringComparison.OrdinalIgnoreCase) Then Continue For
                rows.Add(entry)
            Next
            If Not rows.SequenceEqual(visibleRows) Then
                grid.RowCount = 0
                visibleRows = rows
                grid.RowCount = rows.Count
                grid.Invalidate()
            End If
            UpdateBatchButton()
            Dim isPartial = scanResult.LeftTruncated OrElse scanResult.RightTruncated
            status.Text = If(isPartial, "PARTIAL: entry limit reached. ", "") & If(scannedRecursive, "Tree: ", "Root only: ") & rows.Count & "/" & scanResult.Rows.Count & " shown; " & confirmed & " differences; " & unknown & " unknown. Stored SHA-1 is metadata only; file bytes have not been verified."
        End Sub

        Private Sub UpdateBatchButton()
            batchButton.Enabled = scanCancellation Is Nothing AndAlso scanResult IsNot Nothing AndAlso grid.SelectedRows.Count > 0 AndAlso grid.SelectedRows.Count <= WimBatchHash.MaxRows
        End Sub

        Private Async Sub StartBatch(sender As Object, e As EventArgs)
            If scanCancellation IsNot Nothing OrElse scanResult Is Nothing Then Return
            Dim selected As New List(Of WimTreeRow)()
            For Each row As DataGridViewRow In grid.SelectedRows
                If row.Index >= 0 AndAlso row.Index < visibleRows.Count Then selected.Add(visibleRows(row.Index))
            Next
            If selected.Count = 0 OrElse selected.Count > WimBatchHash.MaxRows Then Return
            selected.Sort(Function(a, b) StringComparer.Ordinal.Compare(a.Path, b.Path))
            Dim tokenSource As New CancellationTokenSource()
            scanCancellation = tokenSource
            scanButton.Enabled = False
            batchButton.Enabled = False
            recursiveBox.Enabled = False
            exportButton.Enabled = False
            cancelOperationButton.Enabled = True
            grid.Enabled = False
            searchBox.Enabled = False
            filterBox.Enabled = False
            debounce.Stop()
            status.Text = "Refreshing source mappings for selected files..."
            Dim result As WimBatchHashResult = Nothing
            Dim reportProgress As New Progress(Of Integer)(Sub(done)
                                                               If scanCancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = "SHA-256: " & done & "/" & selected.Count
                                                           End Sub)
            Dim resourceProgress As New Progress(Of String)(Sub(message)
                                                                  If scanCancellation Is tokenSource AndAlso Not tokenSource.IsCancellationRequested Then status.Text = message
                                                              End Sub)
            Try
                result = Await WimBatchHash.CompareAsync(sourcePath, leftIndex, rightIndex, selected, scannedRecursive, reportProgress, tokenSource.Token, resourceProgress)
                tokenSource.Token.ThrowIfCancellationRequested()
                status.Text = "SHA-256 batch finished. " & result.ResourcesRead & " resources read; " & result.CacheHits & " reused."
            Catch ex As OperationCanceledException
                result = Nothing
                status.Text = "SHA-256 cancelled. Incomplete batch discarded."
            Catch ex As Exception
                result = Nothing
                status.Text = "SHA-256 batch failed: " & ex.Message
            Finally
                scanCancellation = Nothing
                tokenSource.Dispose()
                scanButton.Enabled = True
                recursiveBox.Enabled = True
                exportButton.Enabled = scanResult IsNot Nothing
                cancelOperationButton.Enabled = False
                grid.Enabled = True
                searchBox.Enabled = True
                filterBox.Enabled = True
                UpdateBatchButton()
            End Try
            If result IsNot Nothing Then ShowBatchReport(result)
        End Sub

        Private Sub ShowBatchReport(result As WimBatchHashResult)
            Using dialog As New Form() With {.Text = "WIM 360 - Selected SHA-256 results", .StartPosition = FormStartPosition.CenterParent, .AutoScaleMode = AutoScaleMode.Dpi, .Size = New Size(1200, 620), .MinimumSize = New Size(700, 400)}
                Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 3, .Padding = New Padding(12)}
                layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
                layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
                Dim caption As New Label() With {.AutoSize = True, .Text = result.Rows.Count & " selected paths; " & result.ResourcesRead & " resources read; " & result.CacheHits & " cache hits. Default data streams only. Select cells to copy."}
                Dim report As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText}
                report.Columns.Add("Path", "Image path")
                report.Columns.Add("LeftHash", "Index " & leftIndex & " SHA-256")
                report.Columns.Add("RightHash", "Index " & rightIndex & " SHA-256")
                report.Columns.Add("Result", "Default stream result")
                For Each item In result.Rows
                    report.Rows.Add(item.Path, item.LeftHash, item.RightHash, item.Result)
                Next
                Dim closeButton As New Button() With {.Text = "Close", .AutoSize = True, .Anchor = AnchorStyles.Right, .DialogResult = DialogResult.OK}
                layout.Controls.Add(caption, 0, 0)
                layout.Controls.Add(report, 0, 1)
                layout.Controls.Add(closeButton, 0, 2)
                dialog.Controls.Add(layout)
                dialog.AcceptButton = closeButton
                dialog.CancelButton = closeButton
                IndependentWindowLayout.Attach(dialog, New Size(700, 400))
                dialog.ShowDialog(Me)
            End Using
        End Sub

        Private Sub ReadCell(sender As Object, e As DataGridViewCellValueEventArgs)
            If e.RowIndex < 0 OrElse e.RowIndex >= visibleRows.Count Then Return
            Dim row = visibleRows(e.RowIndex)
            Select Case e.ColumnIndex
                Case 0 : e.Value = row.Path
                Case 1 : e.Value = If(row.LeftEntry Is Nothing, "", row.LeftEntry.Kind)
                Case 2 : e.Value = If(row.RightEntry Is Nothing, "", row.RightEntry.Kind)
                Case 3 : e.Value = If(row.LeftEntry Is Nothing, "", row.LeftEntry.SizeText)
                Case 4 : e.Value = If(row.RightEntry Is Nothing, "", row.RightEntry.SizeText)
                Case 5 : e.Value = row.Status
            End Select
        End Sub

        Private Sub ExportCsv(sender As Object, e As EventArgs)
            If scanResult Is Nothing OrElse scanCancellation IsNot Nothing Then Return
            Using dialog As New SaveFileDialog() With {.Filter = "CSV report|*.csv", .FileName = "wim360-tree-compare.csv", .OverwritePrompt = True, .AddExtension = True, .DefaultExt = "csv"}
                If dialog.ShowDialog(Me) <> DialogResult.OK Then Return
                Try
                    If String.Equals(Path.GetFullPath(dialog.FileName), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase) OrElse Not String.Equals(Path.GetExtension(dialog.FileName), ".csv", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Choose a CSV destination distinct from the source image.")
                    Using stream As New FileStream(dialog.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        Using writer As New StreamWriter(stream, New System.Text.UTF8Encoding(True))
                            writer.WriteLine("Left index,Right index,Scope,Left partial,Right partial,Path,Left type,Right type,Left bytes,Right bytes,Left stored SHA1,Right stored SHA1,Result")
                            For Each row In visibleRows
                                writer.WriteLine(String.Join(",", New String() {leftIndex.ToString(), rightIndex.ToString(), If(scannedRecursive, "Tree", "Root"), scanResult.LeftTruncated.ToString(), scanResult.RightTruncated.ToString(), Csv(row.Path), Csv(If(row.LeftEntry Is Nothing, "", row.LeftEntry.Kind)), Csv(If(row.RightEntry Is Nothing, "", row.RightEntry.Kind)), Csv(If(row.LeftEntry Is Nothing, "", row.LeftEntry.SizeText)), Csv(If(row.RightEntry Is Nothing, "", row.RightEntry.SizeText)), Csv(If(row.LeftEntry Is Nothing, "", If(row.LeftEntry.StoredSha1, ""))), Csv(If(row.RightEntry Is Nothing, "", If(row.RightEntry.StoredSha1, ""))), Csv(row.Status)}))
                            Next
                        End Using
                    End Using
                    MessageBox.Show(Me, "Exported " & visibleRows.Count & " displayed rows.", "WIM 360", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Catch ex As Exception
                    MessageBox.Show(Me, "Export failed: " & ex.Message & Environment.NewLine & "Use a new CSV filename.", "WIM 360", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                End Try
            End Using
        End Sub

        Private Shared Function Csv(value As String) As String
            Dim quote = ChrW(34).ToString()
            If value.Length > 0 AndAlso "=+-@".Contains(value(0)) Then value = "'" & value
            Return quote & value.Replace(quote, quote & quote) & quote
        End Function
    End Class
End Namespace
