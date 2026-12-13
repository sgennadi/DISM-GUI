Imports System
Imports System.Windows.Forms

Namespace IndependentDismGui
    Friend Module Program
        <STAThread>
        Sub Main(args As String())
            If WimNativeStreamWorker.TryRun(args) Then Return
            If DismNativeInventory.TryRun(args) Then Return
            If IndependentStartupHealth.TryRun(args) Then Return
            If IndependentLayoutHealth.TryRun(args) Then Return
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
            Application.EnableVisualStyles()
            Application.SetCompatibleTextRenderingDefault(False)
            Application.Run(New MainWindow())
        End Sub
    End Module
End Namespace
