Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Security.Cryptography
Imports System.Text
Imports System.Threading
Imports System.Threading.Tasks

Namespace IndependentDismGui
    Friend NotInheritable Class WimHashRequest
        Public ReadOnly Property ImageIndex As Integer
        Public ReadOnly Property Entry As WimDirectoryEntry
        Public Sub New(index As Integer, entry As WimDirectoryEntry)
            ImageIndex = index
            Me.Entry = entry
        End Sub
    End Class

    Friend NotInheritable Class WimFileHash
        Private Shared Sub ValidateRequest(request As WimHashRequest, count As Integer)
            If request Is Nothing OrElse request.ImageIndex < 1 OrElse request.ImageIndex > count Then Throw New ArgumentOutOfRangeException("index")
            Dim entry = request.Entry
            If entry Is Nothing OrElse entry.IsDirectory OrElse entry.IsReparsePoint OrElse (entry.Attributes And &H4000) <> 0 Then Throw New ArgumentException("Select a regular, unencrypted file.")
            If Not entry.DefaultSize.HasValue OrElse entry.DefaultSize.Value < 0 OrElse String.IsNullOrEmpty(entry.StoredSha1) Then Throw New InvalidDataException("Read the file metadata with a supported wimlib DLL before hashing.")
            If String.IsNullOrEmpty(entry.FullPath) OrElse Not entry.FullPath.StartsWith("\", StringComparison.Ordinal) OrElse entry.FullPath.Length < 2 OrElse entry.FullPath.IndexOf(ChrW(0)) >= 0 Then Throw New InvalidDataException("Invalid absolute WIM path.")
        End Sub

        Public Shared Async Function ComputeAsync(image As String, index As Integer, entry As WimDirectoryEntry, cancellation As CancellationToken) As Task(Of String)
            Dim values = Await ComputeBatchAsync(image, New WimHashRequest() {New WimHashRequest(index, entry)}, cancellation).ConfigureAwait(False)
            Return values(0)
        End Function

        ' Group requests by image index to avoid switching native image metadata
        ' for each alternating comparison row. The public result order is stable.
        Friend Shared Function ReadOrder(requests As IReadOnlyList(Of WimHashRequest)) As Integer()
            Return Enumerable.Range(0, requests.Count).OrderBy(Function(position) requests(position).ImageIndex).ThenBy(Function(position) position).ToArray()
        End Function

        Public Shared Async Function ComputeBatchAsync(image As String, requests As IReadOnlyList(Of WimHashRequest), cancellation As CancellationToken, Optional onResource As Action(Of Integer) = Nothing) As Task(Of IReadOnlyList(Of String))
            cancellation.ThrowIfCancellationRequested()
            If requests Is Nothing OrElse requests.Count < 1 OrElse requests.Count > WimNativeStreamWorker.MaxRequests Then Throw New ArgumentException("Invalid hash request count.")
            Dim snapshot = requests.ToArray()
            Dim absoluteImage = Path.GetFullPath(image)
            Dim executable = Environment.ProcessPath
            If String.IsNullOrEmpty(executable) OrElse Not File.Exists(executable) OrElse String.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase) Then Throw New InvalidOperationException("Run the published application executable to use native streaming.")
            Using guard As New WimReadArchive(absoluteImage)
                Dim count = guard.ImageCount
                Dim utf8 As New UTF8Encoding(False, True)
                Dim manifest As New StringBuilder()
                For Each request In snapshot
                    ValidateRequest(request, count)
                Next
                Dim schedule = ReadOrder(snapshot)
                manifest.AppendLine(snapshot.Length.ToString(CultureInfo.InvariantCulture))
                For Each position In schedule
                    Dim request = snapshot(position)
                    Dim encoded = Convert.ToBase64String(utf8.GetBytes(request.Entry.FullPath))
                    If encoded.Length > 262000 Then Throw New InvalidDataException("WIM path exceeds worker protocol limit.")
                    manifest.Append(request.ImageIndex.ToString(CultureInfo.InvariantCulture)).Append(":"c).AppendLine(encoded)
                Next
                Dim start As New ProcessStartInfo() With {
                    .FileName = executable,
                    .WorkingDirectory = Path.GetDirectoryName(executable),
                    .UseShellExecute = False,
                    .CreateNoWindow = True,
                    .RedirectStandardInput = True,
                    .StandardInputEncoding = New UTF8Encoding(False),
                    .RedirectStandardOutput = True,
                    .RedirectStandardError = True
                }
                start.ArgumentList.Add(WimNativeStreamWorker.BatchArgument)
                start.ArgumentList.Add(absoluteImage)
                Using proc As New Process() With {.StartInfo = start}
                    If Not proc.Start() Then Throw New IOException("Could not start the native file reader.")
                    Dim errors = proc.StandardError.ReadToEndAsync()
                    Try
                        ' The worker reads the whole manifest before emitting any
                        ' stdout, preventing a bidirectional pipe deadlock.
                        Await proc.StandardInput.WriteAsync(manifest.ToString().AsMemory(), cancellation).ConfigureAwait(False)
                        Await proc.StandardInput.FlushAsync(cancellation).ConfigureAwait(False)
                        proc.StandardInput.Close()
                        Dim stream = proc.StandardOutput.BaseStream
                        Dim buffer(262143) As Byte
                        Dim values(snapshot.Length - 1) As String
                        Dim completed As Integer = 0
                        For Each position In schedule
                            cancellation.ThrowIfCancellationRequested()
                            Dim entry = snapshot(position).Entry
                            Dim remaining = entry.DefaultSize.Value
                            Using sha256Digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256), sha1Digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA1)
                                While remaining > 0
                                    Dim take = CInt(Math.Min(CLng(buffer.Length), remaining))
                                    Dim bytesRead = Await stream.ReadAsync(buffer.AsMemory(0, take), cancellation).ConfigureAwait(False)
                                    If bytesRead = 0 Then Throw New EndOfStreamException("Native worker ended before all requested file bytes were read.")
                                    sha256Digest.AppendData(buffer, 0, bytesRead)
                                    sha1Digest.AppendData(buffer, 0, bytesRead)
                                    remaining -= bytesRead
                                End While
                                Dim observed = Convert.ToHexString(sha1Digest.GetHashAndReset())
                                Dim expected = If(entry.StoredSha1 = "EMPTY" AndAlso entry.DefaultSize.Value = 0L, Convert.ToHexString(SHA1.HashData(Array.Empty(Of Byte)())), entry.StoredSha1)
                                If Not String.Equals(observed, expected, StringComparison.OrdinalIgnoreCase) Then Throw New InvalidDataException("Read SHA-1 differs from the stored resource hash: " & entry.FullPath)
                                values(position) = Convert.ToHexString(sha256Digest.GetHashAndReset())
                            End Using
                            completed += 1
                            If onResource IsNot Nothing Then onResource(completed)
                        Next
                        If Await stream.ReadAsync(buffer.AsMemory(0, 1), cancellation).ConfigureAwait(False) <> 0 Then Throw New InvalidDataException("Unexpected trailing bytes from native worker.")
                        Await proc.WaitForExitAsync(cancellation).ConfigureAwait(False)
                        Dim detail = Await errors.ConfigureAwait(False)
                        cancellation.ThrowIfCancellationRequested()
                        If proc.ExitCode <> 0 Then Throw New IOException("Native DLL streaming failed (" & proc.ExitCode & "): " & detail)
                        ' Never return partially verified results.
                        Return Array.AsReadOnly(values)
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
