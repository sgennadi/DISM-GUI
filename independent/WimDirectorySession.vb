Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Tasks

Namespace IndependentDismGui
    Friend NotInheritable Class WimDirectoryProtocol
        Private Shared ReadOnly Utf8 As New UTF8Encoding(False, True)

        Public Shared Function EncodePath(path As String) As String
            If String.IsNullOrEmpty(path) OrElse Not path.StartsWith("\", StringComparison.Ordinal) OrElse path.IndexOf(ChrW(0)) >= 0 Then Throw New ArgumentException("Invalid WIM directory path.")
            Dim encoded = Convert.ToBase64String(Utf8.GetBytes(path))
            If encoded.Length > 262144 Then Throw New ArgumentException("WIM directory path is too long.")
            Return encoded
        End Function

        Public Shared Function DecodePath(encoded As String) As String
            If String.IsNullOrEmpty(encoded) OrElse encoded.Length > 262144 Then Throw New InvalidDataException("Invalid directory request.")
            Dim path = Utf8.GetString(Convert.FromBase64String(encoded))
            EncodePath(path)
            Return path
        End Function
    End Class

    Friend NotInheritable Class WimDirectoryRecord
        Public Property Name As String
        Public Property FullPath As String
        Public Property Attributes As Integer
        Public Property ReparseTag As Integer
        Public Property DefaultSize As Long?
        Public Property StoredSha1 As String
        Public Property NamedStreams As Integer?

        Public Shared Function FromEntry(entry As WimDirectoryEntry) As WimDirectoryRecord
            Return New WimDirectoryRecord() With {.Name = entry.Name, .FullPath = entry.FullPath, .Attributes = entry.Attributes, .ReparseTag = entry.ReparseTag, .DefaultSize = entry.DefaultSize, .StoredSha1 = entry.StoredSha1, .NamedStreams = entry.NamedStreams}
        End Function

        Public Function ToEntry() As WimDirectoryEntry
            If String.IsNullOrEmpty(Name) OrElse String.IsNullOrEmpty(FullPath) OrElse Not FullPath.StartsWith("\", StringComparison.Ordinal) Then Throw New InvalidDataException("Invalid directory response entry.")
            Return New WimDirectoryEntry(Name, FullPath, (Attributes And &H10) <> 0, (Attributes And &H400) <> 0, Attributes, ReparseTag, DefaultSize, StoredSha1, NamedStreams)
        End Function
    End Class

    Friend NotInheritable Class WimDirectoryReply
        Public Property ErrorMessage As String
        Public Property Truncated As Boolean
        Public Property Entries As List(Of WimDirectoryRecord)

        Public Shared Function FromListing(listing As WimDirectoryListing) As WimDirectoryReply
            Dim result As New WimDirectoryReply() With {.Truncated = listing.Truncated, .Entries = New List(Of WimDirectoryRecord)(listing.Entries.Count)}
            For Each entry In listing.Entries
                result.Entries.Add(WimDirectoryRecord.FromEntry(entry))
            Next
            Return result
        End Function

        Public Function ToListing() As WimDirectoryListing
            If Entries Is Nothing OrElse Entries.Count > 10000 Then Throw New InvalidDataException("Invalid directory response.")
            Dim result As New List(Of WimDirectoryEntry)(Entries.Count)
            For Each record In Entries
                If record Is Nothing Then Throw New InvalidDataException("Empty directory response entry.")
                result.Add(record.ToEntry())
            Next
            Return New WimDirectoryListing(result.AsReadOnly(), Truncated)
        End Function
    End Class

    ' The worker owns one read-only WIM handle and an archive read lock for
    ' the lifetime of the browser. No other process-wide native gate is held
    ' by the GUI. The protocol is serialized and the worker is never reused
    ' after a cancelled or incomplete response.
    Friend NotInheritable Class WimDirectorySession
        Implements IDisposable

        Private ReadOnly child As Process
        Private ReadOnly diagnostics As Task(Of String)
        Private active As Integer
        Private closed As Integer

        Public Sub New(image As String, index As Integer)
            If index < 1 Then Throw New ArgumentOutOfRangeException(NameOf(index))
            Dim executable = Environment.ProcessPath
            If String.IsNullOrEmpty(executable) OrElse Not File.Exists(executable) OrElse String.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase) Then Throw New InvalidOperationException("Run the published application executable to browse WIM files.")
            Dim info As New ProcessStartInfo() With {
                .FileName = executable,
                .WorkingDirectory = Path.GetDirectoryName(executable),
                .UseShellExecute = False,
                .CreateNoWindow = True,
                .RedirectStandardInput = True,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .StandardInputEncoding = New UTF8Encoding(False),
                .StandardOutputEncoding = New UTF8Encoding(False, True)
            }
            info.ArgumentList.Add(WimNativeStreamWorker.DirectoryArgument)
            info.ArgumentList.Add(Path.GetFullPath(image))
            info.ArgumentList.Add(index.ToString(CultureInfo.InvariantCulture))
            child = New Process() With {.StartInfo = info}
            Try
                If Not child.Start() Then Throw New IOException("Cannot start native directory worker.")
                diagnostics = child.StandardError.ReadToEndAsync()
            Catch
                Try
                    If Not child.HasExited Then child.Kill(True)
                Catch ex As InvalidOperationException
                End Try
                child.Dispose()
                Throw
            End Try
        End Sub

        Public ReadOnly Property IsClosed As Boolean
            Get
                Return Volatile.Read(closed) <> 0
            End Get
        End Property

        Public ReadOnly Property WorkerId As Integer
            Get
                Return child.Id
            End Get
        End Property

        Public Async Function ListAsync(path As String, cancellation As CancellationToken) As Task(Of WimDirectoryListing)
            cancellation.ThrowIfCancellationRequested()
            Dim encoded = WimDirectoryProtocol.EncodePath(path)
            If IsClosed Then Throw New ObjectDisposedException(NameOf(WimDirectorySession))
            If Interlocked.Exchange(active, 1) <> 0 Then Throw New InvalidOperationException("A directory request is already running.")
            Dim reply As WimDirectoryReply = Nothing
            Dim listing As WimDirectoryListing = Nothing
            Try
                Await child.StandardInput.WriteLineAsync(encoded.AsMemory(), cancellation).ConfigureAwait(False)
                Await child.StandardInput.FlushAsync(cancellation).ConfigureAwait(False)
                Dim line = Await child.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(False)
                If line Is Nothing Then
                    Await child.WaitForExitAsync(cancellation).ConfigureAwait(False)
                    Dim detail = Await diagnostics.ConfigureAwait(False)
                    Throw New IOException("Native directory worker exited (" & child.ExitCode & "): " & detail)
                End If
                cancellation.ThrowIfCancellationRequested()
                reply = JsonSerializer.Deserialize(Of WimDirectoryReply)(line)
                If reply Is Nothing Then Throw New InvalidDataException("Empty directory worker response.")
                If String.IsNullOrEmpty(reply.ErrorMessage) Then listing = reply.ToListing()
            Catch
                CloseWorker(False)
                Throw
            Finally
                Interlocked.Exchange(active, 0)
            End Try
            If Not String.IsNullOrEmpty(reply.ErrorMessage) Then Throw New IOException(reply.ErrorMessage)
            Return listing
        End Function

        Private Sub CloseWorker(graceful As Boolean)
            If Interlocked.Exchange(closed, 1) <> 0 Then Return
            Try
                If graceful AndAlso Volatile.Read(active) = 0 AndAlso Not child.HasExited Then
                    Try
                        child.StandardInput.Close()
                    Catch ex As IOException
                    End Try
                    child.WaitForExit(1000)
                End If
                If Not child.HasExited Then
                    Try
                        child.Kill(True)
                    Catch ex As InvalidOperationException
                    End Try
                    child.WaitForExit()
                End If
            Finally
                child.Dispose()
            End Try
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            CloseWorker(True)
        End Sub
    End Class
End Namespace
