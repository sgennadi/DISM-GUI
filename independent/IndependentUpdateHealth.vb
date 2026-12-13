Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text
Imports System.Threading
Imports System.Threading.Tasks

Namespace IndependentDismGui
    ' Invoked only with an authenticated, read-locked candidate inside a
    ' separately provisioned protected installation tree. No download,
    ' elevation, shell execution, or user-supplied command line.
    Friend NotInheritable Class IndependentUpdateHealth
        Private Const HealthArgument As String = "--internal-startup-health"
        Private Const OutputLimit As Integer = 4096

        Private Shared Async Function ReadBoundedAsync(reader As StreamReader, cancellation As CancellationToken) As Task(Of String)
            Dim buffer(511) As Char
            Dim result As New StringBuilder()
            Do
                Dim count = Await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(False)
                If count = 0 Then Return result.ToString()
                If count > OutputLimit - result.Length Then Throw New SecurityException("Candidate health output exceeds its limit.")
                result.Append(buffer, 0, count)
            Loop
        End Function

        Friend Shared Function ValidateReply(reply As String, challenge As String, architecture As String, expected As Version) As Integer
            ' Exactly one ASCII line, with the challenge from this invocation.
            If String.IsNullOrEmpty(reply) OrElse reply.Length > OutputLimit Then Throw New SecurityException("Missing or oversized candidate startup response.")
            Dim text = reply
            If text.EndsWith(vbCrLf, StringComparison.Ordinal) Then
                text = text.Substring(0, text.Length - 2)
            ElseIf text.EndsWith(vbLf, StringComparison.Ordinal) Then
                text = text.Substring(0, text.Length - 1)
            End If
            Dim fields = text.Split("|"c)
            Dim reported As Version = Nothing
            Dim dpi As Integer
            If fields.Length <> 5 OrElse Not String.Equals(fields(0), "READY", StringComparison.Ordinal) OrElse Not String.Equals(fields(1), challenge, StringComparison.Ordinal) OrElse Not String.Equals(fields(2), architecture, StringComparison.Ordinal) OrElse Not Version.TryParse(fields(3), reported) OrElse reported.Revision <> 0 OrElse Not IndependentUpdateState.Canonical(reported).Equals(IndependentUpdateState.Canonical(expected)) OrElse Not String.Equals(fields(3), reported.ToString(4), StringComparison.Ordinal) OrElse Not Integer.TryParse(fields(4), NumberStyles.None, CultureInfo.InvariantCulture, dpi) OrElse dpi < 48 OrElse dpi > 768 OrElse fields(4) <> dpi.ToString(CultureInfo.InvariantCulture) Then
                Throw New SecurityException("Candidate startup response did not match the signed release identity.")
            End If
            Return dpi
        End Function

        ' Explicit executable and working directory. Suppress common .NET
        ' startup-hook, profiler and diagnostic-injection overrides inherited
        ' from a caller environment. The installer remains responsible for
        ' OS/DLL-search trust and never elevates from user-controlled storage.
        Friend Shared Function CreateProcessInfo(candidateDirectory As String, argument As String, challenge As String, redirectError As Boolean) As ProcessStartInfo
            Dim executable = Path.Combine(candidateDirectory, IndependentUpdateArchive.ExecutableName)
            Dim info As New ProcessStartInfo(executable) With {
                .WorkingDirectory = candidateDirectory,
                .UseShellExecute = False,
                .CreateNoWindow = True,
                .RedirectStandardOutput = True,
                .RedirectStandardError = redirectError,
                .StandardOutputEncoding = New UTF8Encoding(False, True)
            }
            If redirectError Then info.StandardErrorEncoding = New UTF8Encoding(False, True)
            For Each name In New String() {"DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86", "DOTNET_ROOT_ARM64", "DOTNET_ROOT(x86)", "DOTNET_HOST_PATH", "DOTNET_BUNDLE_EXTRACT_BASE_DIR", "DOTNET_DiagnosticPorts", "DOTNET_DefaultDiagnosticPortSuspend", "DOTNET_EnableDiagnostics", "DOTNET_EnableDiagnostics_IPC", "DOTNET_EnableDiagnostics_Debugger", "DOTNET_EnableDiagnostics_Profiler", "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH", "CORECLR_PROFILER_PATH_32", "CORECLR_PROFILER_PATH_64", "CORECLR_PROFILER_PATH_ARM64", "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH", "COMPlus_EnableDiagnostics", "COMPlus_EnableDiagnostics_IPC", "COMPlus_EnableDiagnostics_Debugger", "COMPlus_EnableDiagnostics_Profiler"}
                info.Environment.Remove(name)
            Next
            info.Environment("DOTNET_EnableDiagnostics") = "0"
            info.Environment("COMPlus_EnableDiagnostics") = "0"
            info.ArgumentList.Add(argument)
            info.ArgumentList.Add(challenge)
            Return info
        End Function

        Friend Shared Function Run(candidateDirectory As String, architecture As String, expected As Version, cancellation As CancellationToken) As Integer
            cancellation.ThrowIfCancellationRequested()
            Dim challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
            Dim info = CreateProcessInfo(candidateDirectory, HealthArgument, challenge, True)
            Using deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation), child As New Process() With {.StartInfo = info}
                deadline.CancelAfter(TimeSpan.FromSeconds(120))
                Dim started As Boolean = False
                Try
                    If Not child.Start() Then Throw New IOException("Candidate startup process did not start.")
                    started = True
                    Dim stdout = ReadBoundedAsync(child.StandardOutput, deadline.Token)
                    Dim stderr = ReadBoundedAsync(child.StandardError, deadline.Token)
                    Dim exited = child.WaitForExitAsync(deadline.Token)
                    ' Observe each completion separately: a malformed or
                    ' oversized stream must fail immediately, even when the
                    ' process continues running instead of closing its pipes.
                    Dim pending As New List(Of Task) From {stdout, stderr, exited}
                    While pending.Count > 0
                        Dim completed = Task.WhenAny(pending).WaitAsync(deadline.Token).GetAwaiter().GetResult()
                        completed.GetAwaiter().GetResult()
                        pending.Remove(completed)
                    End While
                    cancellation.ThrowIfCancellationRequested()
                    If child.ExitCode <> 0 OrElse stderr.Result.Length <> 0 Then Throw New IOException("Candidate startup failed (exit " & child.ExitCode.ToString(CultureInfo.InvariantCulture) & "). " & stderr.Result)
                    Return ValidateReply(stdout.Result, challenge, architecture, expected)
                Catch ex As OperationCanceledException When Not cancellation.IsCancellationRequested
                    Throw New TimeoutException("Candidate startup did not complete within its deadline.", ex)
                Finally
                    deadline.Cancel()
                    If started AndAlso Not child.HasExited Then
                        child.Kill(True)
                        If Not child.WaitForExit(10000) Then Throw New IOException("Candidate startup process could not be terminated.")
                    End If
                End Try
            End Using
        End Function
    End Class
End Namespace
