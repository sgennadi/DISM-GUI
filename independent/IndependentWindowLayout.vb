Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.Runtime.CompilerServices
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class IndependentWindowLayout
        Private NotInheritable Class LogicalMinimum
            Public ReadOnly Value As Size
            Public Sub New(value As Size)
                Me.Value = value
            End Sub
        End Class

        Private Shared ReadOnly minimums As New ConditionalWeakTable(Of Form, LogicalMinimum)()

        ' Preserve the original 96-DPI design minimum across monitor moves.
        ' Do not infer it from a Form already scaled or clamped by WinForms.
        Friend Shared Sub Attach(window As Form, minimumAt96 As Size)
            If minimumAt96.Width < 1 OrElse minimumAt96.Height < 1 Then Throw New ArgumentOutOfRangeException(NameOf(minimumAt96))
            minimums.Add(window, New LogicalMinimum(minimumAt96))
            PrepareGridHeaders(window)
            window.AutoScaleDimensions = New SizeF(96.0F, 96.0F)
            window.AutoScaleMode = AutoScaleMode.Dpi
            AddHandler window.Shown, Sub(sender, e) FitWorkingArea(window)
            AddHandler window.DpiChanged, Sub(sender, e)
                                              If Not window.IsDisposed AndAlso window.IsHandleCreated Then
                                                  window.BeginInvoke(New Action(Sub()
                                                                                   If Not window.IsDisposed Then FitWorkingArea(window)
                                                                               End Sub))
                                              End If
                                          End Sub
        End Sub

        ' Measure column headers only. Sampling rows here would defeat virtual
        ' mode for large DriverStore inventories. Keep the design minimum for
        ' each column so a trip to a higher DPI and back does not cause drift.
        Private Shared Sub PrepareGridHeaders(parent As Control)
            For Each child As Control In parent.Controls
                Dim grid = TryCast(child, DataGridView)
                If grid Is Nothing Then
                    If child.HasChildren Then PrepareGridHeaders(child)
                ElseIf grid.ColumnHeadersVisible Then
                    grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False
                    grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
                    RegisterHeaders(grid)
                End If
            Next
        End Sub

        Private Shared Sub RegisterHeaders(grid As DataGridView)
            Dim minimumAt96 As New Dictionary(Of DataGridViewColumn, Integer)()
            For Each column As DataGridViewColumn In grid.Columns
                minimumAt96.Add(column, column.MinimumWidth)
            Next
            Dim measure As Action = Sub()
                                        If grid.IsDisposed OrElse Not grid.IsHandleCreated Then Return
                                        For Each pair In minimumAt96
                                            Dim column = pair.Key
                                            If column.DataGridView IsNot grid OrElse Not column.Visible Then Continue For
                                            Dim scaled = grid.LogicalToDeviceUnits(pair.Value)
                                            Dim header = column.GetPreferredWidth(DataGridViewAutoSizeColumnMode.ColumnHeader, True)
                                            Dim required = Math.Max(scaled, header + grid.LogicalToDeviceUnits(2))
                                            If column.MinimumWidth <> required Then column.MinimumWidth = required
                                        Next
                                    End Sub
            AddHandler grid.HandleCreated, Sub(sender, e) measure()
            AddHandler grid.DpiChangedAfterParent, Sub(sender, e) measure()
            AddHandler grid.FontChanged, Sub(sender, e) measure()
            AddHandler grid.CellValueChanged, Sub(sender, e)
                                                  If e.RowIndex = -1 Then measure()
                                              End Sub
            measure()
        End Sub

        Friend Shared Sub FitWorkingArea(window As Form)
            If window.WindowState <> FormWindowState.Normal Then Return
            Dim original As LogicalMinimum = Nothing
            If Not minimums.TryGetValue(window, original) Then Throw New InvalidOperationException("Window layout was not attached.")
            Dim area = Screen.FromControl(window).WorkingArea
            If area.Width < 1 OrElse area.Height < 1 Then Return
            Dim fit = IndependentWindowGeometry.Fit(window.Bounds, original.Value, area, window.DeviceDpi)
            If window.MinimumSize <> fit.Minimum Then window.MinimumSize = fit.Minimum
            If window.Bounds <> fit.Bounds Then window.Bounds = fit.Bounds
        End Sub
    End Class
End Namespace
