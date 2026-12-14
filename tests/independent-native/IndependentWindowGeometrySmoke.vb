Option Strict On
Imports System
Imports System.Drawing
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentWindowGeometrySmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Public Sub Run()
            Dim original As New Size(640, 400)
            Dim dpIs As Integer() = {96, 120, 144, 192, 240, 288}
            Dim expectedWidths As Integer() = {640, 800, 960, 1280, 1600, 1920}
            Dim expectedHeights As Integer() = {400, 500, 600, 800, 1000, 1200}
            Dim area4K As New Rectangle(0, 0, 3840, 2120)
            For i As Integer = 0 To dpIs.Length - 1
                Dim fit = IndependentWindowGeometry.Fit(New Rectangle(3600, 2000, 300, 200), original, area4K, dpIs(i))
                Require(fit.Minimum = New Size(expectedWidths(i), expectedHeights(i)) AndAlso fit.Bounds.Size = fit.Minimum AndAlso area4K.Contains(fit.Bounds), "geometry only: DPI " & dpIs(i) & " scales immutable design minimum and clamps to 4K working area")
            Next
            Dim small As New Rectangle(-1024, -100, 1024, 720)
            Dim clipped = IndependentWindowGeometry.Fit(New Rectangle(100, 100, 2000, 1200), original, small, 192)
            Require(clipped.Minimum = small.Size AndAlso clipped.Bounds = small, "geometry only: 200 percent small negative-origin monitor clamps minimum and bounds")
            Dim recovered = IndependentWindowGeometry.Fit(clipped.Bounds, original, area4K, 192)
            Require(recovered.Minimum = New Size(1280, 800) AndAlso area4K.Contains(recovered.Bounds), "geometry only: 200 percent move to larger monitor restores original design minimum")
            Dim returned = IndependentWindowGeometry.Fit(recovered.Bounds, original, New Rectangle(-1920, 0, 1920, 1040), 96)
            Require(returned.Minimum = original AndAlso returned.Bounds.Left < 0, "geometry only: mixed DPI return to 100 percent is not cumulatively scaled")
            Dim repeated = IndependentWindowGeometry.Fit(returned.Bounds, original, New Rectangle(-1920, 0, 1920, 1040), 96)
            Require(returned.Minimum = repeated.Minimum AndAlso returned.Bounds = repeated.Bounds, "geometry only: repeated layout does not drift")
        End Sub
    End Module
End Namespace
