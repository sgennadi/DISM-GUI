Option Strict On
Imports System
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
