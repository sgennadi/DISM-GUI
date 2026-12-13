Option Strict On
Imports System
Imports System.Drawing
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms

Namespace IndependentDismLauncher
    Friend NotInheritable Class UpdateProgress
        Public ReadOnly Property Caption As String
        Public ReadOnly Property Percent As Integer
        Public Sub New(caption As String, Optional percent As Integer = -1)
            Me.Caption = caption
            Me.Percent = percent
        End Sub
    End Class

    ' UI only, used before launching the main application. Closing or Skip
    ' requests cooperative cancellation; the window stays alive until the
    ' updater completes verification/rollback and releases its leases.
    Friend NotInheritable Class AutoUpdateWindow
        Inherits Form
        Private ReadOnly stopSource As New CancellationTokenSource()
        Private ReadOnly captionLabel As New Label()
        Private ReadOnly bar As New ProgressBar()
        Private ReadOnly skipButton As New Button()
        Private ReadOnly operation As Func(Of CancellationToken, IProgress(Of UpdateProgress), String)
        Private started As Boolean
        Private finished As Boolean
        Public ReadOnly Property Failure As Exception
            Get
                Return problem
            End Get
        End Property
        Private problem As Exception

        Private Sub New(operation As Func(Of CancellationToken, IProgress(Of UpdateProgress), String))
            Me.operation = operation
            Text = "DISM GUI - Update"
            AutoScaleDimensions = New SizeF(96, 96)
            AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi
            StartPosition = FormStartPosition.CenterScreen
            FormBorderStyle = FormBorderStyle.FixedDialog
            MaximizeBox = False
            MinimizeBox = False
            ShowInTaskbar = True
            ClientSize = New Size(460, 142)
            Dim panel As New TableLayoutPanel() With {.Dock = DockStyle.Fill, .Padding = New Padding(12), .ColumnCount = 1, .RowCount = 3}
            panel.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
            panel.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            panel.RowStyles.Add(New RowStyle(SizeType.AutoSize))
            captionLabel.Text = "Checking for signed updates..."
            captionLabel.Dock = DockStyle.Fill
            captionLabel.AutoEllipsis = True
            captionLabel.TextAlign = ContentAlignment.MiddleLeft
            bar.Dock = DockStyle.Top
            bar.Height = 18
            bar.Style = ProgressBarStyle.Marquee
            bar.MarqueeAnimationSpeed = 30
            skipButton.Text = "Skip update"
            skipButton.AutoSize = True
            skipButton.Anchor = AnchorStyles.Right
            AddHandler skipButton.Click, Sub(sender, e) RequestSkip()
            panel.Controls.Add(captionLabel, 0, 0)
            panel.Controls.Add(bar, 0, 1)
            panel.Controls.Add(skipButton, 0, 2)
            Controls.Add(panel)
        End Sub

        Private Sub RequestSkip()
            If finished OrElse stopSource.IsCancellationRequested Then Return
            skipButton.Enabled = False
            captionLabel.Text = "Stopping update safely..."
            bar.Style = ProgressBarStyle.Marquee
            stopSource.Cancel()
        End Sub

        Protected Overrides Sub OnFormClosing(e As FormClosingEventArgs)
            If Not finished Then
                e.Cancel = True
                RequestSkip()
            End If
            MyBase.OnFormClosing(e)
        End Sub

        Protected Overrides Async Sub OnShown(e As EventArgs)
            MyBase.OnShown(e)
            If started Then Return
            started = True
            Dim progress As IProgress(Of UpdateProgress) = New System.Progress(Of UpdateProgress)(Sub(update)
                                                                                              If finished OrElse IsDisposed OrElse stopSource.IsCancellationRequested Then Return
                                                                                              captionLabel.Text = update.Caption
                                                                                              If update.Percent < 0 Then
                                                                                                  bar.Style = ProgressBarStyle.Marquee
                                                                                              Else
                                                                                                  bar.Style = ProgressBarStyle.Continuous
                                                                                                  bar.Value = Math.Clamp(update.Percent, 0, 100)
                                                                                              End If
                                                                                          End Sub)
            Try
                Await Task.Run(Function() operation(stopSource.Token, progress))
            Catch ex As Exception
                problem = ex
                skipButton.Enabled = False
                captionLabel.Text = If(stopSource.IsCancellationRequested, "Update skipped. Opening verified installed version.", "Update unavailable. Opening verified installed version.")
                bar.Style = ProgressBarStyle.Continuous
                bar.Value = 0
            End Try
            ' VB does not allow Await inside Catch/Finally.
            If problem IsNot Nothing Then Await Task.Delay(900)
            finished = True
            Close()
        End Sub

        Friend Shared Function Run(operation As Func(Of CancellationToken, IProgress(Of UpdateProgress), String)) As Exception
            Using window As New AutoUpdateWindow(operation)
                Application.Run(window)
                Return window.Failure
            End Using
        End Function

        Protected Overrides Sub Dispose(disposing As Boolean)
            If disposing Then stopSource.Dispose()
            MyBase.Dispose(disposing)
        End Sub
    End Class
End Namespace
