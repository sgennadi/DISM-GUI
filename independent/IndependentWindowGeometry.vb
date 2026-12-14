Option Strict On
Imports System
Imports System.Drawing

Namespace IndependentDismGui
    ' Pure geometry shared by WinForms and native smoke tests. Production
    ' receives actual working area and DPI from Windows.
    Friend NotInheritable Class IndependentWindowGeometry
        Friend Shared Function ScaleMinimum(minimumAt96 As Size, dpi As Integer) As Size
            If dpi < 48 OrElse dpi > 768 OrElse minimumAt96.Width < 1 OrElse minimumAt96.Height < 1 Then Throw New ArgumentOutOfRangeException(NameOf(dpi))
            Return New Size(Math.Max(1, CInt(Math.Round(minimumAt96.Width * CDbl(dpi) / 96.0R))), Math.Max(1, CInt(Math.Round(minimumAt96.Height * CDbl(dpi) / 96.0R))))
        End Function

        Friend Shared Function Fit(bounds As Rectangle, minimumAt96 As Size, workingArea As Rectangle, dpi As Integer) As (Minimum As Size, Bounds As Rectangle)
            If workingArea.Width < 1 OrElse workingArea.Height < 1 OrElse bounds.Width < 1 OrElse bounds.Height < 1 Then Throw New ArgumentException("Window and working area must have positive dimensions.")
            Dim scaled = ScaleMinimum(minimumAt96, dpi)
            Dim minimum As New Size(Math.Min(scaled.Width, workingArea.Width), Math.Min(scaled.Height, workingArea.Height))
            Dim actual As New Size(Math.Clamp(bounds.Width, minimum.Width, workingArea.Width), Math.Clamp(bounds.Height, minimum.Height, workingArea.Height))
            Dim left = Math.Clamp(bounds.Left, workingArea.Left, workingArea.Right - actual.Width)
            Dim top = Math.Clamp(bounds.Top, workingArea.Top, workingArea.Bottom - actual.Height)
            Return (minimum, New Rectangle(New Point(left, top), actual))
        End Function
    End Class
End Namespace
