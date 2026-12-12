Option Strict On
Imports System
Imports System.Drawing
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend NotInheritable Class IndependentWindowLayout
        Friend Shared Sub Attach(window As Form)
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
            Dim area = Screen.FromControl(window).WorkingArea
            Dim minimum = window.MinimumSize
            window.MinimumSize = New Size(Math.Min(minimum.Width, area.Width), Math.Min(minimum.Height, area.Height))
            Dim actual As New Size(Math.Min(window.Width, area.Width), Math.Min(window.Height, area.Height))
            Dim left = Math.Max(area.Left, Math.Min(window.Left, area.Right - actual.Width))
            Dim top = Math.Max(area.Top, Math.Min(window.Top, area.Bottom - actual.Height))
            Dim bounds As New Rectangle(New Point(left, top), actual)
            If window.Bounds <> bounds Then window.Bounds = bounds
        End Sub
    End Class
End Namespace
