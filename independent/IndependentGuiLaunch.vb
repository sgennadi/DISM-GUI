Option Strict On
Imports System
Imports System.Diagnostics
Imports System.IO
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text
Imports System.Threading
Imports System.Threading.Tasks

Namespace IndependentDismGui
    ' Internal launcher session. The caller owns the confirmed-release
    ' journal and file leases until this method returns. No shell, elevation,
    ' command forwarding or caller-selected executable is permitted.
    Friend NotInheritable Class IndependentGuiLaunch
        Private Const SessionArgument As String = "--internal-launch-session"
        Private Const ReadyLimit As Integer = 4096

        Private Shared Async Function ReadReadyAsync(reader As StreamReader, cancellation As CancellationToken) As Task(Of String)
            Dim one(0) As Char
            Dim result As New StringBuilder()
            While result.Length < ReadyLimit
                Dim count = Await reader.ReadAsync(one.AsMemory(), cancellation).ConfigureAwait(False)
                If count = 0 Then Throw New IOException("Application exited before its readiness response.")
                result.Append(one(0))
                If one(0) = ChrW(10) Then Return result.ToString()
            End While
            Throw New SecurityException("Application readiness response exceeds its limit.")
        End Function

        Friend Shared Function Run(directory As String, architecture As String, version As Version, cancellation As CancellationToken, Optional onReady As Action(Of Process, Integer) = Nothing) As Integer
            cancellation.ThrowIfCancellationRequested()
            Dim challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
            Dim info = IndependentUpdateHealth.CreateProcessInfo(directory, SessionArgument, challenge, False)
            Using deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation), child As New Process() With {.StartInfo = info}
                deadline.CancelAfter(TimeSpan.FromSeconds(120))
                Dim started As Boolean = False
                Dim ready As Boolean = False
                Try
                    If Not child.Start() Then Throw New IOException("Confirmed application process did not start.")
                    started = True
                    Dim reply = ReadReadyAsync(child.StandardOutput, deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult()
                    cancellation.ThrowIfCancellationRequested()
                    Dim dpi = IndependentUpdateHealth.ValidateReply(reply, challenge, architecture, version)
                    If child.HasExited Then Throw New IOException("Confirmed application exited during startup.")
                    ready = True
                    ' Readiness is the end of cancellable startup, not the
                    ' end of the GUI session. Never kill an active servicing
                    ' window on cancellation or a launcher timeout.
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan)
                    If onReady IsNot Nothing Then onReady(child, dpi)
                    child.WaitForExit()
                    Return child.ExitCode
                Catch ex As OperationCanceledException When Not ready AndAlso Not cancellation.IsCancellationRequested
                    Throw New TimeoutException("Confirmed application startup exceeded its deadline.", ex)
                Finally
                    If started AndAlso Not child.HasExited Then
                        If ready Then
                            ' Even a caller callback failure cannot release
                            ' the leases while a ready GUI is still running.
                            child.WaitForExit()
                        Else
                            child.Kill(True)
                            If Not child.WaitForExit(10000) Then Throw New IOException("Unready application could not be terminated.")
                        End If
                    End If
                End Try
            End Using
        End Function
    End Class
End Namespace
