Option Strict On
Imports System
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Threading
Imports System.Threading.Tasks

Namespace IndependentDismGui
    Friend NotInheritable Class WimFileHash
        Public Shared Async Function ComputeAsync(image As String, index As Integer, entry As WimDirectoryEntry, cancellation As CancellationToken) As Task(Of String)
            cancellation.ThrowIfCancellationRequested()
            If entry Is Nothing OrElse entry.IsDirectory OrElse entry.IsReparsePoint OrElse (entry.Attributes And &H4000) <> 0 Then
                Throw New ArgumentException("Select a regular, unencrypted file.")
            End If
            If Not entry.DefaultSize.HasValue OrElse entry.DefaultSize.Value < 0 OrElse String.IsNullOrEmpty(entry.StoredSha1) Then
                Throw New InvalidDataException("Read the file metadata with a supported wimlib DLL before hashing.")
            End If
            If Not entry.FullPath.StartsWith("\", StringComparison.Ordinal) OrElse entry.FullPath.Length < 2 OrElse entry.FullPath.IndexOf(ChrW(0)) >= 0 Then
                Throw New InvalidDataException("Invalid absolute WIM path.")
            End If
            Dim absoluteImage = Path.GetFullPath(image)
            Dim executable = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "wimlib-imagex.exe")
            If Not File.Exists(executable) Then Throw New FileNotFoundException("Install the trusted architecture-matched wimlib-imagex.exe beside the wimlib DLL.", executable)
            Using guard As New FileStream(absoluteImage, FileMode.Open, FileAccess.Read, FileShare.Read)
                Dim count = WimLibBridge.ReadImageCount(guard)
                If index < 1 OrElse index > count Then Throw New ArgumentOutOfRangeException(NameOf(index))
                Dim start As New ProcessStartInfo() With {
                    .FileName = executable,
                    .WorkingDirectory = Path.GetDirectoryName(executable),
                    .UseShellExecute = False,
                    .CreateNoWindow = True,
                    .RedirectStandardOutput = True,
                    .RedirectStandardError = True
                }
                start.Environment("WIMLIB_IMAGEX_IGNORE_CASE") = "0"
                For Each arg In New String() {"extract", absoluteImage, index.ToString(CultureInfo.InvariantCulture), entry.FullPath, "--to-stdout", "--no-globs"}
                    start.ArgumentList.Add(arg)
                Next
                Using proc As New Process() With {.StartInfo = start}
                    If Not proc.Start() Then Throw New IOException("Could not start the native file reader.")
                    Dim errors = proc.StandardError.ReadToEndAsync()
                    Try
                        Using sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256), sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1)
                            Dim buffer(262143) As Byte
                            Dim total As Long = 0
                            Do
                                Dim bytesRead = Await proc.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(False)
                                If bytesRead = 0 Then Exit Do
                                If bytesRead > entry.DefaultSize.Value - total Then Throw New InvalidDataException("Read exceeded the recorded file length.")
                                sha256.AppendData(buffer, 0, bytesRead)
                                sha1.AppendData(buffer, 0, bytesRead)
                                total += bytesRead
                            Loop
                            Await proc.WaitForExitAsync(cancellation).ConfigureAwait(False)
                            Dim detail = Await errors.ConfigureAwait(False)
                            cancellation.ThrowIfCancellationRequested()
                            If proc.ExitCode <> 0 Then Throw New IOException("wimlib extraction failed (" & proc.ExitCode & "): " & detail)
                            If total <> entry.DefaultSize.Value Then Throw New InvalidDataException("Read length differs from the recorded file length.")
                            Dim observedSha1 = Convert.ToHexString(sha1.GetHashAndReset())
                            Dim expectedSha1 = If(entry.StoredSha1 = "EMPTY" AndAlso total = 0, Convert.ToHexString(SHA1.HashData(Array.Empty(Of Byte)())), entry.StoredSha1)
                            If Not String.Equals(observedSha1, expectedSha1, StringComparison.OrdinalIgnoreCase) Then
                                Throw New InvalidDataException("Read SHA-1 differs from the stored resource hash; refresh metadata or verify the archive.")
                            End If
                            Return Convert.ToHexString(sha256.GetHashAndReset())
                        End Using
                    Finally
                        If Not proc.HasExited Then
                            Try
                                proc.Kill(True)
                            Catch ex As InvalidOperationException
                                ' Process exited before cancellation.
                            End Try
                            proc.WaitForExit()
                        End If
                    End Try
                End Using
            End Using
        End Function
    End Class
End Namespace
