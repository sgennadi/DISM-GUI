Option Strict On
Imports System
Imports System.IO
Imports System.Security
Imports System.Threading

Namespace IndependentDismGui
    ' Installer-only primitive. The installer must choose a genuinely new
    ' installation directory beneath its own trusted parent and obtain the
    ' pinned key independently of the package. Never use it to recover
    ' lost state or an existing installation; no elevation is performed.
    Friend NotInheritable Class IndependentUpdateBootstrap
        Friend Shared Function ProvisionNew(root As String, manifest As IndependentUpdateManifest, archivePath As String, expectedVersion As Version, architecture As String, trustedPublisherSpki As Byte(), cancellation As CancellationToken, Optional structuralFixtureOnly As Boolean = False) As Integer
            cancellation.ThrowIfCancellationRequested()
            Dim dpi As Integer = 0
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            If Not Path.IsPathFullyQualified(root) OrElse Not Path.IsPathFullyQualified(archivePath) OrElse root.StartsWith("\\", StringComparison.Ordinal) OrElse archivePath.StartsWith("\\", StringComparison.Ordinal) Then Throw New SecurityException("Initial installation requires absolute local paths.")
            Dim full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
            If Directory.Exists(full) OrElse File.Exists(full) Then Throw New SecurityException("Initial installation root already exists; refusing to reset history.")
            Dim approved = IndependentUpdateManifest.VerifyConfirmed(manifest.CopySignedManifest(), manifest.CopyDetachedSignature(), trustedPublisherSpki, expectedVersion, architecture)
            Dim source = Path.GetFullPath(archivePath)
            If Not String.Equals(Path.GetFileName(source), approved.AssetName, StringComparison.Ordinal) Then Throw New SecurityException("Initial archive name mismatch.")
            Dim volume As New DriveInfo(Path.GetPathRoot(source))
            If volume.DriveType <> DriveType.Fixed OrElse Not String.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("Initial archive must be on local NTFS.")
            IndependentUpdatePayloadLease.CheckDirectory(New FileInfo(source).Directory)
            If (File.GetAttributes(source) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Initial archive is a reparse point.")
            ' Authenticate the input before creating any installation state.
            Using input As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                approved.VerifyArchive(input, cancellation)
                cancellation.ThrowIfCancellationRequested()
                IndependentUpdateAccess.CreatePrivateRoot(full)
                ' If any later operation fails, preserve the unfinished root;
                ' retry requires an explicit installer recovery procedure.
                Dim versions = Path.Combine(full, "versions")
                IndependentUpdateAccess.CreatePrivateRoot(versions)
                Dim slots = Path.Combine(versions, architecture)
                IndependentUpdateAccess.CreatePrivateRoot(slots)
                Dim candidate = Path.Combine(slots, approved.ReleaseVersion.ToString(3))
                Using staged = IndependentUpdateArchive.Stage(approved, source, slots, cancellation)
                    cancellation.ThrowIfCancellationRequested()
                    Directory.Move(staged.StagingDirectory, candidate)
                End Using
                Using payload = IndependentUpdatePayloadLease.Open(approved, source, candidate, cancellation)
                    IndependentUpdateProof.Save(full, approved, source, cancellation)
                    payload.CheckFileSet(cancellation)
                    ' Re-read the persisted proof, not just the original
                    ' source, before publishing the initial journal.
                    Dim state = IndependentUpdateState.Initial(architecture, approved.ReleaseVersion)
                    Using persisted = IndependentUpdateProof.OpenPayload(full, state, trustedPublisherSpki, cancellation)
                        persisted.CheckFileSet(cancellation)
                        ' Initial publication must obey the same real startup
                        ' health requirement as every later update. Only the
                        ' isolated structural CI fixture may skip execution.
                        If Not structuralFixtureOnly Then dpi = IndependentUpdateHealth.Run(candidate, architecture, approved.ReleaseVersion, cancellation)
                        persisted.CheckFileSet(cancellation)
                        payload.CheckFileSet(cancellation)
                        cancellation.ThrowIfCancellationRequested()
                        Using journal = IndependentUpdateJournal.Provision(full, architecture, approved.ReleaseVersion)
                        End Using
                    End Using
                End Using
            End Using
            Return dpi
        End Function
    End Class
End Namespace
