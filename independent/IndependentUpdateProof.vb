Option Strict On
Imports System
Imports System.IO
Imports System.Linq
Imports System.Security
Imports System.Threading

Namespace IndependentDismGui
    ' The journal identifies a release; it is NOT proof of the release bytes.
    ' Keep the original signed metadata and ZIP outside the executable tree.
    ' The caller must supply its independently pinned publisher key.
    Friend NotInheritable Class IndependentUpdateProof
        Private Const ManifestFile As String = "release.json"
        Private Const SignatureFile As String = "release.sig"

        Private Shared Function ProofParent(root As String, architecture As String) As String
            If architecture <> "x86" AndAlso architecture <> "x64" AndAlso architecture <> "arm64" Then Throw New SecurityException("Invalid proof architecture.")
            IndependentUpdateAccess.RequireDirectory(root, True)
            Return Path.Combine(root, "proofs", architecture)
        End Function

        Friend Shared Function ProofDirectory(root As String, architecture As String, version As Version) As String
            Return Path.Combine(ProofParent(root, architecture), IndependentUpdateState.Canonical(version).ToString(3))
        End Function

        Private Shared Sub EnsureDirectory(full As String)
            If Not Directory.Exists(full) Then IndependentUpdateAccess.CreatePrivateRoot(full)
            IndependentUpdateAccess.RequireDirectory(full)
        End Sub

        Private Shared Sub WriteNew(full As String, bytes As Byte())
            Using output As New FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                output.Write(bytes, 0, bytes.Length)
                output.Flush(True)
            End Using
            IndependentUpdateAccess.RequireFile(full)
        End Sub

        ' Caller holds the journal lock, and has already checked the actual
        ' candidate payload against this signed manifest. No existing proof
        ' directory is overwritten, including for a previously failed trial.
        Friend Shared Sub Save(root As String, manifest As IndependentUpdateManifest, archivePath As String, cancellation As CancellationToken)
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            cancellation.ThrowIfCancellationRequested()
            Dim parent = ProofParent(root, manifest.Architecture)
            EnsureDirectory(Path.GetDirectoryName(parent))
            EnsureDirectory(parent)
            Dim target = ProofDirectory(root, manifest.Architecture, manifest.ReleaseVersion)
            If Directory.Exists(target) OrElse File.Exists(target) Then Throw New SecurityException("Signed release proof already exists.")
            Dim staging = Path.Combine(parent, "proof-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(staging)
            ' Preserve an incomplete private proof on failure for diagnosis.
            ' It cannot be found by a canonical version lookup and never
            ' changes the activation journal.
            Dim destination = Path.Combine(staging, manifest.AssetName)
            If Not Path.IsPathFullyQualified(archivePath) OrElse Not String.Equals(Path.GetFileName(archivePath), manifest.AssetName, StringComparison.Ordinal) Then Throw New SecurityException("Invalid signed archive path.")
            IndependentUpdatePayloadLease.CheckDirectory(New FileInfo(archivePath).Directory)
            If (File.GetAttributes(archivePath) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Signed archive is a reparse point.")
            Using input As New FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read)
                If input.Length <> manifest.ArchiveLength Then Throw New SecurityException("Signed archive size changed.")
                Using output As New FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
                    Dim buffer = System.Buffers.ArrayPool(Of Byte).Shared.Rent(1048576)
                    Try
                        Dim remaining = manifest.ArchiveLength
                        While remaining > 0
                            cancellation.ThrowIfCancellationRequested()
                            Dim count = input.Read(buffer, 0, CInt(Math.Min(remaining, 1048576L)))
                            If count = 0 Then Throw New SecurityException("Truncated release proof archive.")
                            output.Write(buffer, 0, count)
                            remaining -= count
                        End While
                        If input.ReadByte() <> -1 Then Throw New SecurityException("Oversized release proof archive.")
                        output.Flush(True)
                        manifest.VerifyArchive(output, cancellation)
                    Finally
                        System.Buffers.ArrayPool(Of Byte).Shared.Return(buffer)
                    End Try
                End Using
            End Using
            IndependentUpdateAccess.RequireFile(destination)
            WriteNew(Path.Combine(staging, ManifestFile), manifest.CopySignedManifest())
            WriteNew(Path.Combine(staging, SignatureFile), manifest.CopyDetachedSignature())
            IndependentUpdateAccess.RequireDirectory(staging, True)
            cancellation.ThrowIfCancellationRequested()
            Directory.Move(staging, target)
        End Sub

        Private Shared Function ReadBounded(full As String, minimum As Integer, maximum As Integer) As Byte()
            IndependentUpdateAccess.RequireFile(full)
            Using stream As New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read)
                If stream.Length < minimum OrElse stream.Length > maximum Then Throw New SecurityException("Signed release proof metadata length outside limits.")
                Dim bytes(CInt(stream.Length) - 1) As Byte
                stream.ReadExactly(bytes)
                If stream.ReadByte() <> -1 Then Throw New SecurityException("Signed release proof metadata changed.")
                Return bytes
            End Using
        End Function

        Friend Shared Function OpenPayload(root As String, state As IndependentUpdateState, trustedPublisherSpki As Byte(), cancellation As CancellationToken) As IndependentUpdatePayloadLease
            If state Is Nothing OrElse state.Pending IsNot Nothing Then Throw New SecurityException("Resolve the pending trial before opening a confirmed release.")
            cancellation.ThrowIfCancellationRequested()
            Dim directory = ProofDirectory(root, state.Architecture, state.Confirmed)
            IndependentUpdateAccess.RequireDirectory(Path.GetDirectoryName(Path.GetDirectoryName(directory)))
            IndependentUpdateAccess.RequireDirectory(Path.GetDirectoryName(directory))
            IndependentUpdateAccess.RequireDirectory(directory)
            Dim signed = ReadBounded(Path.Combine(directory, ManifestFile), 1, IndependentUpdateManifest.MaxManifestBytes)
            Dim signature = ReadBounded(Path.Combine(directory, SignatureFile), 384, 1024)
            Dim manifest = IndependentUpdateManifest.VerifyConfirmed(signed, signature, trustedPublisherSpki, state.Confirmed, state.Architecture)
            Dim expected = New String() {ManifestFile, SignatureFile, manifest.AssetName}.OrderBy(Function(name) name, StringComparer.Ordinal).ToArray()
            Dim actual = New DirectoryInfo(directory).EnumerateFileSystemInfos().Take(4).Select(Function(entry) entry.Name).OrderBy(Function(name) name, StringComparer.Ordinal).ToArray()
            If Not actual.SequenceEqual(expected, StringComparer.Ordinal) Then Throw New SecurityException("Unexpected confirmed release proof entries.")
            Dim archive = Path.Combine(directory, manifest.AssetName)
            IndependentUpdateAccess.RequireFile(archive)
            Dim versions = Path.Combine(root, "versions")
            Dim slots = Path.Combine(versions, state.Architecture)
            Dim confirmed = Path.Combine(slots, state.Confirmed.ToString(3))
            IndependentUpdateAccess.RequireDirectory(versions)
            IndependentUpdateAccess.RequireDirectory(slots)
            Return IndependentUpdatePayloadLease.Open(manifest, archive, confirmed, cancellation)
        End Function
    End Class

    ' Keep both the state lock and the verified executable-tree lease until
    ' the trusted launcher has completed its action. No execution or elevation
    ' is performed by this component.
    Friend NotInheritable Class IndependentConfirmedRelease
        Implements IDisposable
        Private ReadOnly journal As IndependentUpdateJournal
        Private ReadOnly payload As IndependentUpdatePayloadLease
        Private closed As Boolean
        Public ReadOnly Property ReleaseDirectory As String
        Public ReadOnly Property ReleaseVersion As Version
        Public ReadOnly Property Architecture As String
        Public ReadOnly Property HighWater As Version
        Public ReadOnly Property PreviousConfirmed As Version

        Private Sub New(root As String, journal As IndependentUpdateJournal, payload As IndependentUpdatePayloadLease)
            Me.journal = journal
            Me.payload = payload
            ReleaseVersion = journal.State.Confirmed
            Architecture = journal.State.Architecture
            HighWater = journal.State.HighWater
            PreviousConfirmed = journal.State.PreviousConfirmed
            ReleaseDirectory = Path.Combine(root, "versions", Architecture, ReleaseVersion.ToString(3))
        End Sub

        Friend Shared Function Open(root As String, trustedPublisherSpki As Byte(), cancellation As CancellationToken) As IndependentConfirmedRelease
            cancellation.ThrowIfCancellationRequested()
            Dim journal = IndependentUpdateJournal.Open(root)
            Dim payload As IndependentUpdatePayloadLease = Nothing
            Dim transferred As Boolean = False
            Try
                ' Recovery does not execute or trust the old slot. First
                ' clear the interrupted trial, retaining its high-water mark.
                If journal.State.Pending IsNot Nothing Then journal.RollbackTrial(journal.State.Pending)
                payload = IndependentUpdateProof.OpenPayload(root, journal.State, trustedPublisherSpki, cancellation)
                payload.CheckFileSet(cancellation)
                Dim result As New IndependentConfirmedRelease(Path.GetFullPath(root), journal, payload)
                transferred = True
                Return result
            Finally
                If Not transferred Then
                    If payload IsNot Nothing Then payload.Dispose()
                    journal.Dispose()
                End If
            End Try
        End Function

        Friend Sub CheckPayload(cancellation As CancellationToken)
            If closed Then Throw New ObjectDisposedException(NameOf(IndependentConfirmedRelease))
            payload.CheckFileSet(cancellation)
        End Sub

        ' The installer/launcher can explicitly test the initial or restored
        ' signed version without changing activation history.
        Friend Function RunStartupHealth(cancellation As CancellationToken) As Integer
            CheckPayload(cancellation)
            Dim dpi = IndependentUpdateHealth.Run(ReleaseDirectory, Architecture, ReleaseVersion, cancellation)
            CheckPayload(cancellation)
            Return dpi
        End Function

        ' Open the confirmed normal GUI and retain this lease throughout
        ' its lifetime. Do not invoke concurrently or dispose from another
        ' thread. The optional callback is internal test instrumentation.
        Friend Function RunGuiSession(cancellation As CancellationToken, Optional onReady As Action(Of System.Diagnostics.Process, Integer) = Nothing) As Integer
            CheckPayload(cancellation)
            Dim exitCode = IndependentGuiLaunch.Run(ReleaseDirectory, Architecture, ReleaseVersion, cancellation, onReady)
            CheckPayload(CancellationToken.None)
            Return exitCode
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            Try
                payload.Dispose()
            Finally
                journal.Dispose()
            End Try
        End Sub
    End Class
End Namespace
