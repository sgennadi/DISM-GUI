Option Strict On
Imports System
Imports System.Globalization
Imports System.IO
Imports System.Security
Imports System.Text
Imports System.Threading

Namespace IndependentDismGui
    ' Durable activation journal only. The trusted launcher must independently
    ' verify its version directories before activation. This class never
    ' executes, deletes, or replaces any application executable.
    Friend NotInheritable Class IndependentUpdateState
        Public ReadOnly Property Architecture As String
        Public ReadOnly Property Confirmed As Version
        Public ReadOnly Property Pending As Version
        Public ReadOnly Property HighWater As Version
        ' Nothing is also the conservative migration value for a v1 journal.
        ' Do not guess the former confirmed version from directory names.
        Public ReadOnly Property PreviousConfirmed As Version

        Private Sub New(architecture As String, confirmed As Version, pending As Version, highWater As Version, previousConfirmed As Version)
            If architecture <> "x86" AndAlso architecture <> "x64" AndAlso architecture <> "arm64" Then Throw New SecurityException("Invalid update architecture.")
            If confirmed Is Nothing OrElse highWater Is Nothing OrElse highWater.CompareTo(confirmed) < 0 OrElse (pending IsNot Nothing AndAlso (pending.CompareTo(confirmed) <= 0 OrElse pending.CompareTo(highWater) <> 0)) Then Throw New SecurityException("Inconsistent update journal.")
            If previousConfirmed IsNot Nothing AndAlso previousConfirmed.CompareTo(confirmed) >= 0 Then Throw New SecurityException("Inconsistent previous confirmed release.")
            Me.Architecture = architecture
            Me.Confirmed = confirmed
            Me.Pending = pending
            Me.HighWater = highWater
            Me.PreviousConfirmed = previousConfirmed
        End Sub

        Friend Shared Function Canonical(value As Version) As Version
            If value Is Nothing OrElse value.Build < 0 Then Throw New SecurityException("Invalid update version.")
            Return New Version(value.Major, value.Minor, value.Build)
        End Function

        Friend Shared Function Initial(architecture As String, version As Version) As IndependentUpdateState
            Dim normalized = Canonical(version)
            Return New IndependentUpdateState(architecture, normalized, Nothing, normalized, Nothing)
        End Function

        Private Shared Function ParseVersion(value As String) As Version
            Dim parts = value.Split("."c)
            If parts.Length <> 3 Then Throw New SecurityException("Invalid journal version.")
            Dim numbers(2) As Integer
            For i As Integer = 0 To 2
                If Not Integer.TryParse(parts(i), NumberStyles.None, CultureInfo.InvariantCulture, numbers(i)) OrElse numbers(i) < 0 OrElse parts(i) <> numbers(i).ToString(CultureInfo.InvariantCulture) Then Throw New SecurityException("Invalid journal version component.")
            Next
            Return New Version(numbers(0), numbers(1), numbers(2))
        End Function

        Friend Function Serialize() As Byte()
            Dim text = String.Join(vbLf, New String() {"DISM-GUI-Independent:2", Architecture, Confirmed.ToString(3), If(Pending Is Nothing, "-", Pending.ToString(3)), HighWater.ToString(3), If(PreviousConfirmed Is Nothing, "-", PreviousConfirmed.ToString(3)), ""})
            Return Encoding.ASCII.GetBytes(text)
        End Function

        Friend Shared Function Parse(bytes As Byte()) As IndependentUpdateState
            If bytes Is Nothing OrElse bytes.Length = 0 OrElse bytes.Length > 512 Then Throw New SecurityException("Invalid update journal size.")
            For Each value In bytes
                If value <> 10 AndAlso (value < 32 OrElse value > 126) Then Throw New SecurityException("Invalid update journal encoding.")
            Next
            Dim fields = Encoding.ASCII.GetString(bytes).Split(ChrW(10))
            Dim legacy = fields.Length = 6 AndAlso fields(0) = "DISM-GUI-Independent:1" AndAlso fields(5) = ""
            Dim modern = fields.Length = 7 AndAlso fields(0) = "DISM-GUI-Independent:2" AndAlso fields(6) = ""
            If Not legacy AndAlso Not modern Then Throw New SecurityException("Invalid update journal schema.")
            Dim previous As Version = Nothing
            If modern AndAlso fields(5) <> "-" Then previous = ParseVersion(fields(5))
            Return New IndependentUpdateState(fields(1), ParseVersion(fields(2)), If(fields(3) = "-", Nothing, ParseVersion(fields(3))), ParseVersion(fields(4)), previous)
        End Function

        Friend Function BeginTrial(manifest As IndependentUpdateManifest, runningVersion As Version) As IndependentUpdateState
            If manifest Is Nothing OrElse Pending IsNot Nothing OrElse Not Confirmed.Equals(Canonical(runningVersion)) OrElse manifest.Architecture <> Architecture OrElse manifest.ReleaseVersion.CompareTo(HighWater) <= 0 Then Throw New SecurityException("Stale, concurrent or replayed update transaction.")
            Return New IndependentUpdateState(Architecture, Confirmed, manifest.ReleaseVersion, manifest.ReleaseVersion, PreviousConfirmed)
        End Function

        Friend Function ConfirmTrial(expected As Version) As IndependentUpdateState
            If Pending Is Nothing OrElse Not Pending.Equals(Canonical(expected)) Then Throw New SecurityException("Trial version does not match pending activation.")
            Return New IndependentUpdateState(Architecture, Pending, Nothing, HighWater, Confirmed)
        End Function

        Friend Function RollbackTrial(expected As Version) As IndependentUpdateState
            If Pending Is Nothing OrElse Not Pending.Equals(Canonical(expected)) Then Throw New SecurityException("Trial version does not match pending activation.")
            Return New IndependentUpdateState(Architecture, Confirmed, Nothing, HighWater, PreviousConfirmed)
        End Function
    End Class

    ' Requires a separately provisioned, ACL-protected installation state
    ' directory on local NTFS. No user-writable directory may be supplied by
    ' an elevated launcher. No automatic initialization after state loss.
    Friend NotInheritable Class IndependentUpdateJournal
        Implements IDisposable

        Private ReadOnly root As String
        Private ReadOnly statePath As String
        Private ReadOnly guard As FileStream
        Private closed As Boolean
        Private current As IndependentUpdateState

        Private Shared Sub RejectAncestors(folder As DirectoryInfo)
            While folder IsNot Nothing
                If (folder.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in update state directory.")
                folder = folder.Parent
            End While
        End Sub

        Private Shared Sub RejectExistingLink(fileName As String)
            If File.Exists(fileName) AndAlso (File.GetAttributes(fileName) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in update journal.")
        End Sub

        Private Sub New(protectedDirectory As String)
            If String.IsNullOrWhiteSpace(protectedDirectory) OrElse Not Path.IsPathFullyQualified(protectedDirectory) OrElse protectedDirectory.StartsWith("\\", StringComparison.Ordinal) Then Throw New SecurityException("Update journal requires a protected local directory.")
            root = Path.GetFullPath(protectedDirectory)
            If Not Directory.Exists(root) Then Throw New DirectoryNotFoundException(root)
            Dim volume As New DriveInfo(Path.GetPathRoot(root))
            If volume.DriveType <> DriveType.Fixed OrElse Not String.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("Update journal requires local NTFS.")
            RejectAncestors(New DirectoryInfo(root))
            IndependentUpdateAccess.RequireDirectory(root, True)
            statePath = Path.Combine(root, "activation.state")
            Dim lockPath = Path.Combine(root, "activation.lock")
            RejectExistingLink(lockPath)
            If File.Exists(lockPath) Then IndependentUpdateAccess.RequireFile(lockPath)
            guard = New FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        End Sub

        Friend Shared Function Open(protectedDirectory As String) As IndependentUpdateJournal
            Dim result As New IndependentUpdateJournal(protectedDirectory)
            Try
                RejectExistingLink(result.statePath)
                IndependentUpdateAccess.RequireFile(result.statePath)
                Using stream As New FileStream(result.statePath, FileMode.Open, FileAccess.Read, FileShare.Read)
                    If stream.Length < 1 OrElse stream.Length > 512 Then Throw New SecurityException("Invalid persisted update journal size.")
                    Dim bytes(CInt(stream.Length) - 1) As Byte
                    stream.ReadExactly(bytes)
                    If stream.ReadByte() <> -1 Then Throw New SecurityException("Update journal changed while reading.")
                    result.current = IndependentUpdateState.Parse(bytes)
                End Using
                Return result
            Catch
                result.Dispose()
                Throw
            End Try
        End Function

        Friend Shared Function Provision(protectedDirectory As String, architecture As String, installedVersion As Version) As IndependentUpdateJournal
            Dim result As New IndependentUpdateJournal(protectedDirectory)
            Try
                If File.Exists(result.statePath) OrElse Directory.Exists(result.statePath) Then Throw New SecurityException("Update journal already exists. Refusing to reset activation history.")
                result.Persist(IndependentUpdateState.Initial(architecture, installedVersion), True)
                Return result
            Catch
                result.Dispose()
                Throw
            End Try
        End Function

        Friend ReadOnly Property State As IndependentUpdateState
            Get
                If closed Then Throw New ObjectDisposedException(NameOf(IndependentUpdateJournal))
                Return current
            End Get
        End Property

        Private Sub Persist(nextState As IndependentUpdateState, initial As Boolean)
            If closed Then Throw New ObjectDisposedException(NameOf(IndependentUpdateJournal))
            RejectAncestors(New DirectoryInfo(root))
            IndependentUpdateAccess.RequireDirectory(root, True)
            RejectExistingLink(statePath)
            If Not initial Then IndependentUpdateAccess.RequireFile(statePath)
            Dim temp = Path.Combine(root, "activation-" & Guid.NewGuid().ToString("N") & ".tmp")
            Dim owned As Boolean = False
            Try
                Using stream As New FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                    owned = True
                    Dim bytes = nextState.Serialize()
                    stream.Write(bytes, 0, bytes.Length)
                    stream.Flush(True)
                End Using
                IndependentUpdateAccess.RequireFile(temp)
                If initial Then
                    File.Move(temp, statePath, False)
                Else
                    File.Replace(temp, statePath, Nothing)
                End If
                owned = False
                current = nextState
            Finally
                If owned Then File.Delete(temp)
            End Try
        End Sub

        Friend Sub BeginTrial(manifest As IndependentUpdateManifest, runningVersion As Version)
            Persist(State.BeginTrial(manifest, runningVersion), False)
        End Sub

        Friend Sub ConfirmTrial(expected As Version)
            Persist(State.ConfirmTrial(expected), False)
        End Sub

        Friend Sub RollbackTrial(expected As Version)
            Persist(State.RollbackTrial(expected), False)
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            closed = True
            guard.Dispose()
        End Sub
    End Class
End Namespace
