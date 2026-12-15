Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.IO.Compression
Imports System.Linq
Imports System.Security
Imports System.Security.Cryptography
Imports System.Threading

Namespace IndependentDismGui
    ' The caller must provision a protected NTFS installation root.
    ' This lease checks the actual extracted bytes and holds file handles.
    ' It checks the slot ACL, but does not establish the trust of an installer-selected parent chain or execute payloads.
    Friend NotInheritable Class IndependentUpdatePayloadLease
        Implements IDisposable

        Private ReadOnly root As String
        Private ReadOnly expected As Dictionary(Of String, Boolean)
        Private ReadOnly guards As List(Of FileStream)
        Private closed As Boolean

        Private Sub New(root As String, expected As Dictionary(Of String, Boolean), guards As List(Of FileStream))
            Me.root = root
            Me.expected = expected
            Me.guards = guards
        End Sub

        Friend Shared Sub CheckDirectory(folder As DirectoryInfo)
            While folder IsNot Nothing
                If (folder.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in release slot path.")
                folder = folder.Parent
            End While
        End Sub

        Private Shared Function ReadTree(root As String, cancellation As CancellationToken) As Dictionary(Of String, Boolean)
            IndependentUpdateAccess.RequireDirectory(root)
            Dim pending As New Stack(Of DirectoryInfo)()
            pending.Push(New DirectoryInfo(root))
            Dim found As New Dictionary(Of String, Boolean)(StringComparer.Ordinal)
            While pending.Count > 0
                cancellation.ThrowIfCancellationRequested()
                Dim folder = pending.Pop()
                IndependentUpdateAccess.RequireDirectory(folder.FullName)
                For Each entry In folder.EnumerateFileSystemInfos()
                    cancellation.ThrowIfCancellationRequested()
                    If (entry.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in release payload.")
                    Dim relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, "/"c)
                    Dim isDirectory = (entry.Attributes And FileAttributes.Directory) <> 0
                    If Not found.TryAdd(relative, isDirectory) OrElse found.Count > 16384 Then Throw New SecurityException("Release payload entry limit exceeded.")
                    If isDirectory Then
                        pending.Push(New DirectoryInfo(entry.FullName))
                    Else
                        IndependentUpdateAccess.RequireFile(entry.FullName)
                    End If
                Next
            End While
            Return found
        End Function

        Private Shared Function ZipTree(zip As ZipArchive, cancellation As CancellationToken) As Dictionary(Of String, Boolean)
            IndependentUpdateArchive.ValidateEntries(zip, cancellation)
            Dim result As New Dictionary(Of String, Boolean)(StringComparer.Ordinal)
            For Each entry In zip.Entries
                cancellation.ThrowIfCancellationRequested()
                Dim directory = entry.FullName.EndsWith("/", StringComparison.Ordinal)
                Dim parts = entry.FullName.TrimEnd("/"c).Split("/"c)
                Dim relative = ""
                For i As Integer = 0 To parts.Length - 1
                    relative = If(relative.Length = 0, parts(i), relative & "/" & parts(i))
                    result(relative) = directory OrElse i < parts.Length - 1
                Next
            Next
            Return result
        End Function

        Private Shared Sub RequireTree(root As String, expected As Dictionary(Of String, Boolean), cancellation As CancellationToken)
            Dim actual = ReadTree(root, cancellation)
            If actual.Count <> expected.Count Then Throw New SecurityException("Release payload file set changed.")
            For Each pair In expected
                Dim isDirectory As Boolean
                If Not actual.TryGetValue(pair.Key, isDirectory) OrElse isDirectory <> pair.Value Then Throw New SecurityException("Release payload entry changed: " & pair.Key)
            Next
        End Sub

        Private Shared Function Digest(stream As Stream, length As Long, cancellation As CancellationToken) As Byte()
            Dim buffer = System.Buffers.ArrayPool(Of Byte).Shared.Rent(1048576)
            Try
                Using hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    Dim remaining = length
                    While remaining > 0
                        cancellation.ThrowIfCancellationRequested()
                        Dim count = stream.Read(buffer, 0, CInt(Math.Min(remaining, 1048576L)))
                        If count = 0 Then Throw New SecurityException("Truncated release payload.")
                        hash.AppendData(buffer, 0, count)
                        remaining -= count
                    End While
                    cancellation.ThrowIfCancellationRequested()
                    If stream.ReadByte() <> -1 Then Throw New SecurityException("Release payload exceeds signed length.")
                    Return hash.GetHashAndReset()
                End Using
            Finally
                System.Buffers.ArrayPool(Of Byte).Shared.Return(buffer)
            End Try
        End Function

        Friend Shared Function Open(manifest As IndependentUpdateManifest, archivePath As String, releaseDirectory As String, cancellation As CancellationToken) As IndependentUpdatePayloadLease
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            If Not Path.IsPathFullyQualified(archivePath) OrElse Not Path.IsPathFullyQualified(releaseDirectory) Then Throw New SecurityException("Release verification requires absolute paths.")
            Dim root = Path.GetFullPath(releaseDirectory)
            Dim source = Path.GetFullPath(archivePath)
            If root.StartsWith("\\", StringComparison.Ordinal) OrElse source.StartsWith("\\", StringComparison.Ordinal) Then Throw New SecurityException("Release verification requires local paths.")
            For Each full In New String() {root, source}
                Dim volume As New DriveInfo(Path.GetPathRoot(full))
                If volume.DriveType <> DriveType.Fixed OrElse Not String.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("Release verification requires local NTFS.")
            Next
            If Not String.Equals(Path.GetFileName(source), manifest.AssetName, StringComparison.Ordinal) Then Throw New SecurityException("Signed release ZIP filename mismatch.")
            CheckDirectory(New FileInfo(source).Directory)
            If (File.GetAttributes(source) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Release ZIP is a reparse point.")
            Dim guards As New List(Of FileStream)()
            Dim transferred As Boolean = False
            Try
                Using archive As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                    manifest.VerifyArchive(archive, cancellation)
                    archive.Position = 0
                    Using zip As New ZipArchive(archive, ZipArchiveMode.Read, True)
                        Dim expected = ZipTree(zip, cancellation)
                        Dim nativePrefix = "native/" & manifest.Architecture & "/"
                        Dim wimlib = nativePrefix & "libwim-15.dll"
                        Dim directory As Boolean
                        If Not expected.TryGetValue(wimlib, directory) OrElse directory Then Throw New SecurityException("Release is missing the architecture-matched wimlib DLL.")
                        For Each pair In expected
                            If pair.Key.StartsWith("native/", StringComparison.OrdinalIgnoreCase) AndAlso Not String.Equals(pair.Key, "native/" & manifest.Architecture, StringComparison.Ordinal) AndAlso Not pair.Key.StartsWith(nativePrefix, StringComparison.Ordinal) Then Throw New SecurityException("Unexpected native architecture directory: " & pair.Key)
                        Next
                        RequireTree(root, expected, cancellation)
                        For Each entry In zip.Entries
                            cancellation.ThrowIfCancellationRequested()
                            If entry.FullName.EndsWith("/", StringComparison.Ordinal) Then Continue For
                            Dim full = Path.Combine(root, entry.FullName.Replace("/"c, Path.DirectorySeparatorChar))
                            CheckDirectory(New FileInfo(full).Directory)
                            If (File.GetAttributes(full) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Release member is a reparse point.")
                            Dim guard As New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read)
                            guards.Add(guard)
                            If guard.Length <> entry.Length Then Throw New SecurityException("Release payload length mismatch: " & entry.FullName)
                            Using input = entry.Open()
                                If Not CryptographicOperations.FixedTimeEquals(Digest(input, entry.Length, cancellation), Digest(guard, entry.Length, cancellation)) Then Throw New SecurityException("Release payload digest mismatch: " & entry.FullName)
                            End Using
                            ' The independent single-file package may contain native
                            ' companion DLLs, but must not include a different RID.
                            If entry.FullName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) Then
                                IndependentUpdatePe.RequireNative(guard, manifest.Architecture, False, entry.FullName)
                            ElseIf entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) Then
                                IndependentUpdatePe.RequireNative(guard, manifest.Architecture, True, entry.FullName)
                            End If
                        Next
                        RequireTree(root, expected, cancellation)
                        manifest.VerifyArchive(archive, cancellation)
                        Dim result As New IndependentUpdatePayloadLease(root, expected, guards)
                        transferred = True
                        Return result
                    End Using
                End Using
            Finally
                If Not transferred Then
                    For Each guard In guards
                        guard.Dispose()
                    Next
                End If
            End Try
        End Function

        Friend Sub CheckFileSet(cancellation As CancellationToken)
            If closed Then Throw New ObjectDisposedException(NameOf(IndependentUpdatePayloadLease))
            RequireTree(root, expected, cancellation)
        End Sub

        ' Internal retirement only: the caller holds the activation lock and
        ' has excluded the current and previous confirmed identities. Delete
        ' only the exact previously authenticated ZIP members, never recurse.
        Friend Sub RemoveVerifiedTree(cancellation As CancellationToken)
            CheckFileSet(cancellation)
            Dim files = expected.Where(Function(pair) Not pair.Value).Select(Function(pair) Path.Combine(root, pair.Key.Replace("/"c, Path.DirectorySeparatorChar))).ToArray()
            Dim folders = expected.Where(Function(pair) pair.Value).Select(Function(pair) Path.Combine(root, pair.Key.Replace("/"c, Path.DirectorySeparatorChar))).OrderByDescending(Function(full) full.Length).ToArray()
            cancellation.ThrowIfCancellationRequested()
            Dispose()
            RequireTree(root, expected, cancellation)
            ' Preflight exclusive access to every file before removing any.
            ' Existing foreign readers therefore defer retirement intact.
            Dim exclusive As New List(Of FileStream)()
            Try
                For Each full In files
                    cancellation.ThrowIfCancellationRequested()
                    IndependentUpdateAccess.RequireFile(full)
                    exclusive.Add(New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None))
                Next
            Finally
                For Each handle In exclusive
                    handle.Dispose()
                Next
            End Try
            RequireTree(root, expected, cancellation)
            cancellation.ThrowIfCancellationRequested()
            ' No cancellation mid-delete; an OS or process interruption
            ' still leaves only obsolete data, with its proof retained.
            For Each full In files
                IndependentUpdateAccess.RequireFile(full)
                File.Delete(full)
            Next
            For Each full In folders
                IndependentUpdateAccess.RequireDirectory(full)
                Directory.Delete(full, False)
            Next
            IndependentUpdateAccess.RequireDirectory(root)
            Directory.Delete(root, False)
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            For Each guard In guards
                guard.Dispose()
            Next
            guards.Clear()
        End Sub
    End Class

    ' Side-by-side trial coordination with an opt-in real startup handshake.
    ' Requires a protected installation root provisioned by a trusted installer.
    Friend NotInheritable Class IndependentUpdateTrial
        Implements IDisposable

        Private ReadOnly journal As IndependentUpdateJournal
        Private ReadOnly payload As IndependentUpdatePayloadLease
        Private ReadOnly previousPayload As IndependentUpdatePayloadLease
        Private ReadOnly trialVersion As Version
        Private resolved As Boolean
        Private closed As Boolean
        Public ReadOnly Property CandidateDirectory As String
        Public ReadOnly Property PreviousDirectory As String

        Private Sub New(journal As IndependentUpdateJournal, payload As IndependentUpdatePayloadLease, previousPayload As IndependentUpdatePayloadLease, trialVersion As Version, candidate As String, previous As String)
            Me.journal = journal
            Me.payload = payload
            Me.previousPayload = previousPayload
            Me.trialVersion = trialVersion
            CandidateDirectory = candidate
            PreviousDirectory = previous
        End Sub

        Friend Shared Function Prepare(protectedRoot As String, manifest As IndependentUpdateManifest, archivePath As String, runningVersion As Version, trustedPublisherSpki As Byte(), cancellation As CancellationToken) As IndependentUpdateTrial
            cancellation.ThrowIfCancellationRequested()
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            Dim journal = IndependentUpdateJournal.Open(protectedRoot)
            Dim payload As IndependentUpdatePayloadLease = Nothing
            Dim previousPayload As IndependentUpdatePayloadLease = Nothing
            Dim transferred As Boolean = False
            Try
                ' Reauthenticate both releases against the same independently
                ' pinned key. A manifest verified under another key cannot
                ' enter an existing installation's trial.
                If trustedPublisherSpki Is Nothing Then Throw New SecurityException("Missing pinned publisher key.")
                Dim key = CType(trustedPublisherSpki.Clone(), Byte())
                manifest = IndependentUpdateManifest.Verify(manifest.CopySignedManifest(), manifest.CopyDetachedSignature(), key, journal.State.Confirmed, journal.State.Architecture)
                Dim pending = journal.State.BeginTrial(manifest, runningVersion)
                previousPayload = IndependentUpdateProof.OpenPayload(Path.GetFullPath(protectedRoot), journal.State, key, cancellation)
                previousPayload.CheckFileSet(cancellation)
                ' Admission is under the exclusive activation lock and
                ' precedes any new staging or proof writes.
                IndependentReleaseStorage.RetireObsolete(Path.GetFullPath(protectedRoot), journal, key, cancellation)
                IndependentReleaseStorage.RequireCapacity(Path.GetFullPath(protectedRoot), journal.State, manifest, cancellation)
                Dim slots = Path.Combine(Path.GetFullPath(protectedRoot), "versions", pending.Architecture)
                If Not Directory.Exists(slots) Then Throw New DirectoryNotFoundException("Version storage has not been provisioned.")
                IndependentUpdateAccess.RequireDirectory(Path.GetDirectoryName(slots))
                IndependentUpdateAccess.RequireDirectory(slots)
                Dim previous = Path.Combine(slots, pending.Confirmed.ToString(3))
                Dim candidate = Path.Combine(slots, pending.Pending.ToString(3))
                If Not Directory.Exists(previous) Then Throw New IOException("Previous confirmed release slot is missing.")
                IndependentUpdateAccess.RequireDirectory(previous)
                Dim previousExe = Path.Combine(previous, IndependentUpdateArchive.ExecutableName)
                If Not File.Exists(previousExe) OrElse (File.GetAttributes(previousExe) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Previous release executable is unavailable.")
                IndependentUpdateAccess.RequireFile(previousExe)
                If Directory.Exists(candidate) OrElse File.Exists(candidate) Then Throw New SecurityException("Candidate slot already exists; refusing to reuse or overwrite it.")
                Using staging = IndependentUpdateArchive.Stage(manifest, archivePath, slots, cancellation)
                    cancellation.ThrowIfCancellationRequested()
                    Directory.Move(staging.StagingDirectory, candidate)
                End Using
                ' Preserve an orphan candidate for diagnosis rather than deleting
                ' or reusing it if verification or journal publication fails.
                payload = IndependentUpdatePayloadLease.Open(manifest, archivePath, candidate, cancellation)
                payload.CheckFileSet(cancellation)
                ' Publish the signed proof before the pending state becomes
                ' durable. A crash can leave an orphan, never a confirmed
                ' release without its authentication material.
                IndependentUpdateProof.Save(Path.GetFullPath(protectedRoot), manifest, archivePath, cancellation)
                payload.CheckFileSet(cancellation)
                previousPayload.CheckFileSet(cancellation)
                cancellation.ThrowIfCancellationRequested()
                journal.BeginTrial(manifest, runningVersion)
                Dim trial As New IndependentUpdateTrial(journal, payload, previousPayload, manifest.ReleaseVersion, candidate, previous)
                transferred = True
                Return trial
            Finally
                If Not transferred Then
                    Try
                        If payload IsNot Nothing Then payload.Dispose()
                    Finally
                        Try
                            If previousPayload IsNot Nothing Then previousPayload.Dispose()
                        Finally
                            journal.Dispose()
                        End Try
                    End Try
                End If
            End Try
        End Function

        ' Launcher entry point: confirm only a successful real child process.
        ' The parent retains the verified payload and journal locks throughout.
        Friend Function RunStartupHealthAndConfirm(cancellation As CancellationToken) As Integer
            If closed OrElse resolved Then Throw New InvalidOperationException("Update trial is no longer pending.")
            Try
                VerifyPendingPayload(cancellation)
                Dim dpi = IndependentUpdateHealth.Run(CandidateDirectory, journal.State.Architecture, trialVersion, cancellation)
                ConfirmAfterHealthCheck(cancellation)
                Return dpi
            Catch
                If Not resolved Then Rollback()
                Throw
            End Try
        End Function

        ' Diagnostic check only: never changes journal state or authorizes
        ' execution. There is no externally callable trial confirmation.
        Friend Sub VerifyPendingPayload(cancellation As CancellationToken)
            If closed OrElse resolved Then Throw New InvalidOperationException("Update trial is no longer pending.")
            payload.CheckFileSet(cancellation)
            previousPayload.CheckFileSet(cancellation)
            cancellation.ThrowIfCancellationRequested()
        End Sub

        Private Sub ConfirmAfterHealthCheck(cancellation As CancellationToken)
            VerifyPendingPayload(cancellation)
            journal.ConfirmTrial(trialVersion)
            resolved = True
        End Sub

        Friend Sub Rollback()
            If closed OrElse resolved Then Throw New InvalidOperationException("Update trial is no longer pending.")
            journal.RollbackTrial(trialVersion)
            resolved = True
        End Sub

        Friend Shared Function RecoverInterrupted(protectedRoot As String) As IndependentUpdateState
            Using journal = IndependentUpdateJournal.Open(protectedRoot)
                If journal.State.Pending IsNot Nothing Then journal.RollbackTrial(journal.State.Pending)
                Return journal.State
            End Using
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            Try
                If Not resolved Then Rollback()
            Finally
                closed = True
                Try
                    payload.Dispose()
                Finally
                    Try
                        previousPayload.Dispose()
                    Finally
                        journal.Dispose()
                    End Try
                End Try
            End Try
        End Sub
    End Class
End Namespace
