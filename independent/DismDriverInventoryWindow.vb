Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.Linq
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class DismDriverInventoryWindow
        Inherits Form

        Private ReadOnly mount As DismMountRecord
        Private ReadOnly searchBox As New TextBox() With {.Dock = DockStyle.Fill, .PlaceholderText = "Search INF, provider, class, version..."}
        Private ReadOnly inboxBox As New CheckBox() With {.Text = "Include Windows inbox drivers", .AutoSize = True}
        Private ReadOnly compareButton As New Button() With {.Text = "Compare INF folder", .AutoSize = True}
        Private lastFolder As String = ""
        Private ReadOnly refreshButton As New Button() With {.Text = "Refresh", .AutoSize = True}
        Private ReadOnly status As New Label() With {.AutoSize = True, .Dock = DockStyle.Fill}
        Private ReadOnly grid As New DataGridView() With {.Dock = DockStyle.Fill, .ReadOnly = True, .VirtualMode = True, .AllowUserToAddRows = False, .AllowUserToDeleteRows = False, .RowHeadersVisible = False, .SelectionMode = DataGridViewSelectionMode.FullRowSelect, .ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}
        Private records As IReadOnlyList(Of DismDriverRecord) = Array.Empty(Of DismDriverRecord)()
        Private visibleRecords As DismDriverRecord() = Array.Empty(Of DismDriverRecord)()
        Private busy As Boolean
        Private ReadOnly filterTimer As New System.Windows.Forms.Timer() With {.Interval = 180}
        Private thirdPartyCount As Integer
        Private criticalCount As Integer

        Public Sub New(selected As DismMountRecord, Optional autoLoad As Boolean = True)
            If selected Is Nothing Then Throw New ArgumentNullException(NameOf(selected))
            mount = selected
            Text = "Driver Studio - Mounted image inventory"
            StartPosition = FormStartPosition.CenterParent
            AutoScaleMode = AutoScaleMode.Dpi
            Size = New Size(1200, 700)
            MinimumSize = New Size(640, 400)
            Dim layout As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 5, .Padding = New Padding(8)}
            layout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            layout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            layout.Controls.Add(New TextBox() With {.Text = selected.MountPath & " | Index " & selected.ImageIndex & " | Read-only inventory", .Dock = DockStyle.Fill, .ReadOnly = True, .TabStop = False}, 0, 0)
            layout.Controls.Add(searchBox, 0, 1)
            Dim filters As New FlowLayoutPanel() With {.Dock = DockStyle.Fill, .AutoSize = True, .AutoSizeMode = AutoSizeMode.GrowAndShrink, .WrapContents = True}
            filters.Controls.Add(inboxBox)
            filters.Controls.Add(refreshButton)
            filters.Controls.Add(compareButton)
            layout.Controls.Add(filters, 0, 2)
            For Each header In New String() {"Published INF", "Original INF path", "Provider", "Class", "Version", "Date", "Inbox", "Boot critical", "Signature code", "Catalog"}
                grid.Columns.Add(New DataGridViewTextBoxColumn() With {.HeaderText = header, .Name = header, .SortMode = DataGridViewColumnSortMode.NotSortable})
            Next
            grid.Columns(1).FillWeight = 220
            grid.Columns(9).FillWeight = 140
            grid.Columns(6).FillWeight = 48
            grid.Columns(7).FillWeight = 65
            layout.Controls.Add(grid, 0, 3)
            layout.Controls.Add(status, 0, 4)
            Me.Controls.Add(layout)
            AddHandler grid.CellValueNeeded, AddressOf ReadCell
            AddHandler compareButton.Click, AddressOf OpenComparison
            AddHandler searchBox.TextChanged, Sub(sender, e)
                                                  filterTimer.Stop()
                                                  If Not busy Then filterTimer.Start()
                                              End Sub
            AddHandler filterTimer.Tick, Sub(sender, e)
                                             filterTimer.Stop()
                                             If Not busy Then ApplyFilter()
                                         End Sub
            AddHandler inboxBox.CheckedChanged, Sub(sender, e) ApplyFilter()
            AddHandler FormClosed, Sub(sender, e) filterTimer.Dispose()
            IndependentWindowLayout.Attach(Me, New Size(640, 400))
            AddHandler refreshButton.Click, Async Sub(sender, e)
                                                Await RefreshAsync()
                                            End Sub
            If autoLoad Then
                AddHandler Shown, Async Sub(sender, e)
                                      Await RefreshAsync()
                                  End Sub
            End If
            AddHandler FormClosing, Sub(sender, e)
                                        If busy Then e.Cancel = True
                                    End Sub
        End Sub

        Private Async Sub OpenComparison(sender As Object, e As EventArgs)
            If busy Then Return
            Using dialog As New DismInfScanWindow(mount, lastFolder)
                dialog.ShowDialog(Me)
                lastFolder = dialog.SourceFolder
            End Using
            Await RefreshAsync()
        End Sub

        Private Async Function RefreshAsync() As Task
            If busy Then Return
            busy = True
            filterTimer.Stop()
            refreshButton.Enabled = False
            compareButton.Enabled = False
            searchBox.Enabled = False
            inboxBox.Enabled = False
            records = Array.Empty(Of DismDriverRecord)()
            visibleRecords = Array.Empty(Of DismDriverRecord)()
            grid.RowCount = 0
            status.Text = "Reading mounted image through Microsoft DISM API..."
            Try
                records = Await Task.Run(Function() DismNativeInventory.ReadMountedDrivers(mount).OrderBy(Function(item) item.PublishedName, StringComparer.OrdinalIgnoreCase).ToArray())
                thirdPartyCount = records.Where(Function(item) Not item.InBox).Count()
                criticalCount = records.Where(Function(item) item.BootCritical).Count()
                ApplyFilter()
            Catch ex As Exception
                status.Text = "Driver inventory failed: " & ex.Message
            Finally
                busy = False
                refreshButton.Enabled = True
                compareButton.Enabled = True
                searchBox.Enabled = True
                inboxBox.Enabled = True
            End Try
        End Function

        Private Sub ApplyFilter()
            filterTimer.Stop()
            Dim nextRecords = records.Where(Function(item) item.Matches(searchBox.Text, inboxBox.Checked)).ToArray()
            If Not nextRecords.SequenceEqual(visibleRecords) Then
                grid.RowCount = 0
                visibleRecords = nextRecords
                grid.RowCount = visibleRecords.Length
                grid.Invalidate()
            End If
            status.Text = visibleRecords.Length & "/" & records.Count & " shown. " & thirdPartyCount & " third-party packages. " & criticalCount & " boot-critical. Inventory is read-only."
        End Sub

        Private Sub ReadCell(sender As Object, e As DataGridViewCellValueEventArgs)
            If e.RowIndex < 0 OrElse e.RowIndex >= visibleRecords.Length Then Return
            Dim item = visibleRecords(e.RowIndex)
            Select Case e.ColumnIndex
                Case 0 : e.Value = item.PublishedName
                Case 1 : e.Value = item.OriginalFile
                Case 2 : e.Value = item.Provider
                Case 3 : e.Value = item.ClassName
                Case 4 : e.Value = item.Version
                Case 5 : e.Value = item.DriverDate
                Case 6 : e.Value = If(item.InBox, "Yes", "No")
                Case 7 : e.Value = If(item.BootCritical, "Yes", "No")
                Case 8 : e.Value = item.SignatureCode
                Case 9 : e.Value = item.Catalog
            End Select
        End Sub
    End Class
End Namespace
