Option Strict On
Imports System
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Reflection
Imports System.Runtime.InteropServices
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text
Imports System.Threading
Imports System.Windows.Forms
Imports IndependentDismGui

Namespace IndependentDismLauncher
    Friend Module Program
        Private Const KeyResource As String = "Independent.Publisher.spki"

        Private Sub WriteLine(stream As Stream, message As String)
            Using writer As New StreamWriter(stream, New UTF8Encoding(False), 1024, True)
                writer.WriteLine(message)
                writer.Flush()
            End Using
        End Sub

        Private Function LoadPinnedKey() As Byte()
            ' No command-line, registry, environment or downloaded key override.
            Using resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(KeyResource)
                If resource Is Nothing Then Throw New SecurityException("Publisher key is not configured in this launcher build.")
                If resource.Length < 1 OrElse resource.Length > 4096 Then Throw New SecurityException("Invalid embedded publisher key size.")
                Dim bytes(CInt(resource.Length) - 1) As Byte
                resource.ReadExactly(bytes)
                Using publisher = RSA.Create()
                    Dim consumed As Integer
                    publisher.ImportSubjectPublicKeyInfo(bytes, consumed)
                    If consumed <> bytes.Length OrElse publisher.KeySize < 3072 OrElse publisher.KeySize > 8192 Then Throw New SecurityException("Invalid embedded publisher public key.")
                End Using
                Return bytes
            End Using
        End Function

        Private Function InitialVersion() As Version
            Dim metadata = Assembly.GetExecutingAssembly().GetCustomAttributes(Of AssemblyMetadataAttribute)().SingleOrDefault(Function(item) item.Key = "IndependentInitialRelease")
            Dim parsed As Version = Nothing
            If metadata Is Nothing OrElse Not Version.TryParse(metadata.Value, parsed) OrElse parsed.Build < 0 OrElse parsed.Revision <> -1 OrElse Not String.Equals(parsed.ToString(3), metadata.Value, StringComparison.Ordinal) Then Throw New SecurityException("Initial release version is not configured in this launcher build.")
            Return parsed
        End Function

        Private Function UserInstallDirectory(architecture As String) As String
            If architecture <> "x86" AndAlso architecture <> "x64" AndAlso architecture <> "arm64" Then Throw New SecurityException("Unsupported installer architecture.")
            Dim parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)
            If String.IsNullOrWhiteSpace(parent) OrElse Not Path.IsPathFullyQualified(parent) Then Throw New SecurityException("Local application-data folder is unavailable.")
            Return Path.Combine(Path.GetFullPath(parent), "DISM GUI Independent-" & architecture)
        End Function

        ' The initially obtained launcher is the trust anchor. Copy only
        ' this running, already trusted distribution EXE into a new private
        ' per-identity folder. It is not a machine-wide privileged installer.
        Private Function SetupUserInstallation(folder As String, approved As IndependentUpdateManifest, key As Byte(), architecture As String, initial As Version, cancellation As CancellationToken) As Integer
            Dim target = UserInstallDirectory(architecture)
            Dim parent = Path.GetDirectoryName(target)
            IndependentUpdateAccess.RequireTrustedAncestors(parent)
            If File.Exists(target) OrElse Directory.Exists(target) Then Throw New SecurityException("User installation already exists; refusing to overwrite history.")
            Dim archive = Path.Combine(folder, approved.AssetName)
            If (File.GetAttributes(archive) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Initial archive is a reparse point.")
            Dim source = Environment.ProcessPath
            If String.IsNullOrWhiteSpace(source) OrElse Not Path.IsPathFullyQualified(source) Then Throw New SecurityException("Running launcher path is unavailable.")
            IndependentUpdatePayloadLease.CheckDirectory(New FileInfo(source).Directory)
            If (File.GetAttributes(source) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Launcher distribution is a reparse point.")
            Using packageInput As New FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read),
                  launcherInput As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                approved.VerifyArchive(packageInput, cancellation)
                If launcherInput.Length < 1 OrElse launcherInput.Length > IndependentUpdateManifest.MaxArchiveBytes Then Throw New SecurityException("Launcher distribution length outside limits.")
                IndependentUpdatePe.RequireNative(launcherInput, architecture, False, "Launcher distribution")
                Dim expectedHash = SHA256.HashData(launcherInput)
                launcherInput.Position = 0
                cancellation.ThrowIfCancellationRequested()
                IndependentUpdateAccess.CreatePrivateRoot(target)
                IndependentUpdateAccess.RequireTrustedAncestors(parent)
                Dim destination = Path.Combine(target, "DISM GUI Launcher.exe")
                Using output As New FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
                    launcherInput.CopyTo(output)
                    output.Flush(True)
                    output.Position = 0
                    If Not CryptographicOperations.FixedTimeEquals(SHA256.HashData(output), expectedHash) Then Throw New SecurityException("Copied launcher bytes do not match the running distribution.")
                End Using
                IndependentUpdateAccess.RequireFile(destination)
                Dim dpi = IndependentUpdateBootstrap.ProvisionNew(Path.Combine(target, "state"), approved, archive, initial, architecture, key, cancellation)
                IndependentUpdateAccess.RequireTrustedAncestors(parent)
                Using copied As New FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read)
                    If Not CryptographicOperations.FixedTimeEquals(SHA256.HashData(copied), expectedHash) Then Throw New SecurityException("Installed launcher bytes changed.")
                End Using
                Return dpi
            End Using
        End Function

        Private Function LauncherRoot() As String
            Dim base = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory))
            ' A separate trusted installer must provision this protected
            ' launcher directory and protect its parent chain. Never create
            ' or elevate a launcher from a caller-selected folder.
            IndependentUpdateAccess.RequireDirectory(base, True)
            Dim architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            If String.Equals(base, UserInstallDirectory(architecture), StringComparison.OrdinalIgnoreCase) Then IndependentUpdateAccess.RequireTrustedAncestors(Path.GetDirectoryName(base))
            Dim executable = Environment.ProcessPath
            If String.IsNullOrEmpty(executable) OrElse Not String.Equals(Path.GetDirectoryName(executable), base, StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("Unexpected launcher executable location.")
            IndependentUpdateAccess.RequireFile(executable)
            Return Path.Combine(base, "state")
        End Function

        Private Function PackageFolder(value As String) As String
            If String.IsNullOrWhiteSpace(value) OrElse Not Path.IsPathFullyQualified(value) OrElse value.StartsWith("\\", StringComparison.Ordinal) Then Throw New SecurityException("Use an absolute local signed-package folder.")
            Dim full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value))
            Dim volume As New DriveInfo(Path.GetPathRoot(full))
            If volume.DriveType <> DriveType.Fixed OrElse Not String.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("Signed package requires local NTFS.")
            IndependentUpdatePayloadLease.CheckDirectory(New DirectoryInfo(full))
            Return full
        End Function

        Private Function ReadMetadata(folder As String, name As String, minimum As Integer, maximum As Integer) As Byte()
            Dim full = Path.Combine(folder, name)
            If (File.GetAttributes(full) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Signed package metadata is a reparse point.")
            Using stream As New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read)
                If stream.Length < minimum OrElse stream.Length > maximum Then Throw New SecurityException("Invalid signed package metadata size.")
                Dim bytes(CInt(stream.Length) - 1) As Byte
                stream.ReadExactly(bytes)
                If stream.ReadByte() <> -1 Then Throw New SecurityException("Signed package metadata changed while reading.")
                Return bytes
            End Using
        End Function

        Private Function ReadPackage(folder As String, key As Byte(), expected As Version, architecture As String, initial As Boolean) As IndependentUpdateManifest
            Dim signed = ReadMetadata(folder, "release.json", 1, IndependentUpdateManifest.MaxManifestBytes)
            Dim signature = ReadMetadata(folder, "release.sig", 384, 1024)
            Return If(initial, IndependentUpdateManifest.VerifyConfirmed(signed, signature, key, expected, architecture), IndependentUpdateManifest.Verify(signed, signature, key, expected, architecture))
        End Function

        Private Function FeedBase() As Uri
            Dim metadata = Assembly.GetExecutingAssembly().GetCustomAttributes(Of AssemblyMetadataAttribute)().SingleOrDefault(Function(item) item.Key = "IndependentFeedBase")
            If metadata Is Nothing OrElse String.IsNullOrEmpty(metadata.Value) Then Return Nothing
            Return IndependentUpdateFeed.ValidateBase(metadata.Value)
        End Function

        Private Function AutoUpdateEnabled() As Boolean
            Dim metadata = Assembly.GetExecutingAssembly().GetCustomAttributes(Of AssemblyMetadataAttribute)().SingleOrDefault(Function(item) item.Key = "IndependentAutoUpdate")
            If metadata Is Nothing OrElse metadata.Value = "false" Then Return False
            If metadata.Value <> "true" Then Throw New SecurityException("Invalid automatic update build configuration.")
            Return True
        End Function

        Private Sub Report(progress As IProgress(Of UpdateProgress), caption As String, Optional percent As Integer = -1)
            If progress IsNot Nothing Then progress.Report(New UpdateProgress(caption, percent))
        End Sub

        Private Function RunOnline(root As String, architecture As String, key As Byte(), feed As Uri, installUpdate As Boolean, cancellation As CancellationToken, Optional progress As IProgress(Of UpdateProgress) = Nothing) As String
            If feed Is Nothing Then Throw New SecurityException("Online update feed is not configured in this launcher build.")
            Report(progress, "Authenticating installed release...")
            Dim current As Version
            Dim highWater As Version
            Using confirmed = IndependentConfirmedRelease.Open(root, key, cancellation)
                If confirmed.Architecture <> architecture Then Throw New SecurityException("Installed release architecture mismatch.")
                current = confirmed.ReleaseVersion
                highWater = confirmed.HighWater
            End Using
            Using client = IndependentUpdateFeed.CreateClient()
                Report(progress, "Checking signed update metadata...")
                Dim approved = IndependentUpdateFeed.Check(client, feed, architecture, current, highWater, key, cancellation)
                If approved Is Nothing Then Return "CURRENT|" & current.ToString(3)
                If Not installUpdate Then Return "AVAILABLE|" & approved.ReleaseVersion.ToString(3)
                Dim downloadCaption = "Downloading " & approved.ReleaseVersion.ToString(3) & "..."
                Report(progress, downloadCaption, 0)
                Dim archive = IndependentUpdateFeed.Download(client, feed, approved, root, cancellation, Sub(percent) Report(progress, downloadCaption, percent))
                Report(progress, "Verifying archive and preparing signed release...")
                ' Prepare rechecks the journal, pinned publisher, old slot
                ' and actual archive. A concurrent activation fails closed.
                Using trial = IndependentUpdateTrial.Prepare(root, approved, archive, current, key, cancellation)
                    Report(progress, "Testing new release and confirming activation...")
                    Dim dpi = trial.RunStartupHealthAndConfirm(cancellation)
                    Return "UPDATED|" & approved.ReleaseVersion.ToString(3) & "|" & dpi.ToString(CultureInfo.InvariantCulture)
                End Using
            End Using
        End Function

        Private Function Run(args As String()) As Integer
            Dim command = If(args.Length = 0, "--launch", args(0))
            Select Case command
                Case "--setup", "--install", "--update"
                    If args.Length <> 2 Then Throw New ArgumentException("Expected exactly one local signed-package directory.")
                Case "--launch", "--launch-auto", "--status", "--health", "--check-online", "--update-online"
                    If args.Length > 1 Then Throw New ArgumentException("Unexpected launcher arguments.")
                Case Else
                    Throw New ArgumentException("Unsupported launcher command.")
            End Select
            Dim key = LoadPinnedKey()
            Dim initial = InitialVersion()
            Dim architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            Dim cancellation = CancellationToken.None
            If command = "--setup" Then
                Dim folder = PackageFolder(args(1))
                Dim approved = ReadPackage(folder, key, initial, architecture, True)
                Dim dpi = SetupUserInstallation(folder, approved, key, architecture, initial, cancellation)
                WriteLine(Console.OpenStandardOutput(), "SETUP|" & initial.ToString(3) & "|" & dpi.ToString(CultureInfo.InvariantCulture))
                Return 0
            End If
            Dim root = LauncherRoot()
            If command = "--launch-auto" OrElse (args.Length = 0 AndAlso AutoUpdateEnabled()) Then
                Dim problem = AutoUpdateWindow.Run(Function(token, progress) RunOnline(root, architecture, key, FeedBase(), True, token, progress))
                If problem IsNot Nothing Then
                    ' The automatic path never activates an unverified
                    ' update. Only the independently authenticated existing
                    ' version can be opened after an update failure.
                    Try
                        WriteLine(Console.OpenStandardError(), "Automatic update skipped: " & problem.Message)
                    Catch ex As IOException
                    End Try
                End If
                command = "--launch"
            End If
            Select Case command
                Case "--install"
                    Dim folder = PackageFolder(args(1))
                    Dim approved = ReadPackage(folder, key, initial, architecture, True)
                    Dim dpi = IndependentUpdateBootstrap.ProvisionNew(root, approved, Path.Combine(folder, approved.AssetName), initial, architecture, key, cancellation)
                    WriteLine(Console.OpenStandardOutput(), "INSTALLED|" & approved.ReleaseVersion.ToString(3) & "|" & dpi.ToString(CultureInfo.InvariantCulture))
                Case "--check-online", "--update-online"
                    WriteLine(Console.OpenStandardOutput(), RunOnline(root, architecture, key, FeedBase(), command = "--update-online", cancellation))
                Case "--update"
                    Dim current As Version
                    Using confirmed = IndependentConfirmedRelease.Open(root, key, cancellation)
                        If confirmed.Architecture <> architecture Then Throw New SecurityException("Installed release architecture mismatch.")
                        current = confirmed.ReleaseVersion
                    End Using
                    Dim folder = PackageFolder(args(1))
                    Dim approved = ReadPackage(folder, key, current, architecture, False)
                    Using trial = IndependentUpdateTrial.Prepare(root, approved, Path.Combine(folder, approved.AssetName), current, key, cancellation)
                        Dim dpi = trial.RunStartupHealthAndConfirm(cancellation)
                        WriteLine(Console.OpenStandardOutput(), "UPDATED|" & approved.ReleaseVersion.ToString(3) & "|" & dpi.ToString(CultureInfo.InvariantCulture))
                    End Using
                Case Else
                    Using confirmed = IndependentConfirmedRelease.Open(root, key, cancellation)
                        If confirmed.Architecture <> architecture Then Throw New SecurityException("Installed release architecture mismatch.")
                        Select Case command
                            Case "--status"
                                WriteLine(Console.OpenStandardOutput(), "CONFIRMED|" & confirmed.Architecture & "|" & confirmed.ReleaseVersion.ToString(3))
                            Case "--health"
                                Dim dpi = confirmed.RunStartupHealth(cancellation)
                                WriteLine(Console.OpenStandardOutput(), "HEALTHY|" & confirmed.ReleaseVersion.ToString(3) & "|" & dpi.ToString(CultureInfo.InvariantCulture))
                            Case "--launch"
                                Return confirmed.RunGuiSession(cancellation, Sub(child, dpi)
                                                                                ' Report readiness to an observing parent even
                                                                                ' for the true no-argument launch path. A normal
                                                                                ' desktop invocation needs no console window.
                                                                                If args.Length > 0 OrElse Console.IsOutputRedirected Then
                                                                                    Try
                                                                                        WriteLine(Console.OpenStandardOutput(), "SESSION|" & child.Id.ToString(CultureInfo.InvariantCulture) & "|" & dpi.ToString(CultureInfo.InvariantCulture))
                                                                                    Catch ex As IOException When args.Length = 0
                                                                                        ' Losing an optional observer must not
                                                                                        ' interrupt an already usable GUI session.
                                                                                    End Try
                                                                                End If
                                                                            End Sub)
                        End Select
                    End Using
            End Select
            Return 0
        End Function

        <STAThread>
        Public Sub Main(args As String())
            Try
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
                Application.EnableVisualStyles()
                Application.SetCompatibleTextRenderingDefault(False)
                Environment.ExitCode = Run(args)
            Catch ex As Exception
                Environment.ExitCode = 1
                Dim message = "Launcher blocked: " & ex.Message
                WriteLine(Console.OpenStandardError(), message)
                If args.Length = 0 Then MessageBox.Show(message, "DISM GUI Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
        End Sub
    End Module
End Namespace
