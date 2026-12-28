Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Drawing
Imports System.Globalization
Imports System.IO
Imports System.Reflection
Imports System.Runtime.InteropServices
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms
Imports IndependentDismGui

Namespace IndependentSingleExe
    Friend Module Program
        Private Const ProductVersion As String = "5.0.0"
        Private Const CandidateCommit As String = "040551bd6a4b320bc8b1b7fc82d70a87effd2e75"
        Private Const PublisherPin As String = "1D7AD28D01977C6A94382B464A4C1EB4BE830AF06749A7D9D320EB42FF173442"
        Private Const LauncherName As String = "DISM GUI Launcher.exe"

        Private NotInheritable Class SignedFile
            Public ReadOnly Name As String
            Public ReadOnly Length As Long
            Public ReadOnly Digest As Byte()
            Public Sub New(pathValue As String, bytes As Long, hash As Byte())
                Name = pathValue
                Length = bytes
                Digest = hash
            End Sub
        End Class

        Private NotInheritable Class VerifiedPackage
            Public ReadOnly Architecture As String
            Public ReadOnly ArchiveName As String
            Public ReadOnly Files As Dictionary(Of String, SignedFile)
            Public Sub New(arch As String, assetName As String, entries As Dictionary(Of String, SignedFile))
                Architecture = arch
                ArchiveName = assetName
                Files = entries
            End Sub
        End Class

        Private Function Resource(name As String) As Stream
            Dim stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Payload." & name)
            If stream Is Nothing Then Throw New SecurityException("Missing embedded release file: " & name)
            Return stream
        End Function

        Private Function ReadSmall(name As String, minLength As Integer, maxLength As Integer) As Byte()
            Using stream = Resource(name)
                If stream.Length < minLength OrElse stream.Length > maxLength Then Throw New SecurityException("Invalid embedded metadata size: " & name)
                Dim bytes(CInt(stream.Length) - 1) As Byte
                stream.ReadExactly(bytes)
                If stream.ReadByte() <> -1 Then Throw New SecurityException("Embedded metadata length changed.")
                Return bytes
            End Using
        End Function

        Private Sub CheckBytes(stream As Stream, expected As SignedFile)
            If Not stream.CanSeek OrElse stream.Length <> expected.Length Then Throw New SecurityException("Signed release length mismatch: " & expected.Name)
            stream.Position = 0
            If Not CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), expected.Digest) Then Throw New SecurityException("Signed release SHA-256 mismatch: " & expected.Name)
            stream.Position = 0
        End Sub

        Private Function VerifyEmbedded() As VerifiedPackage
            Dim arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            If arch <> "x86" AndAlso arch <> "x64" AndAlso arch <> "arm64" Then Throw New SecurityException("Unsupported Windows architecture.")
            Dim assetName = "DISM-GUI-Independent-" & ProductVersion & "-win-" & arch & ".zip"
            Dim key = ReadSmall("publisher.spki", 1, 4096)
            If Not String.Equals(Convert.ToHexString(SHA256.HashData(key)), PublisherPin, StringComparison.Ordinal) Then Throw New SecurityException("Unexpected embedded publisher identity.")
            Dim manifest = ReadSmall("bundle.json", 1, 1048576)
            Dim signature = ReadSmall("bundle.sig", 384, 1024)
            Using publisher = RSA.Create()
                Dim consumed As Integer
                publisher.ImportSubjectPublicKeyInfo(key, consumed)
                If consumed <> key.Length OrElse publisher.KeySize <> 3072 OrElse Not publisher.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss) Then Throw New SecurityException("Production bundle signature is invalid.")
            End Using
            Dim mapping As New Dictionary(Of String, String)(StringComparer.Ordinal) From {
                {"launchers/" & arch & "/" & LauncherName, "launcher.exe"},
                {"feed/" & arch & "/release.json", "release.json"},
                {"feed/" & arch & "/release.sig", "release.sig"},
                {"feed/" & arch & "/" & assetName, "package.zip"}
            }
            Dim entries As New Dictionary(Of String, SignedFile)(StringComparer.Ordinal)
            Using document = JsonDocument.Parse(New ReadOnlyMemory(Of Byte)(manifest))
                Dim root = document.RootElement
                If root.GetProperty("schema").GetInt32() <> 1 OrElse root.GetProperty("product").GetString() <> IndependentUpdateManifest.ProductId OrElse root.GetProperty("commit").GetString() <> CandidateCommit OrElse root.GetProperty("version").GetString() <> ProductVersion OrElse root.GetProperty("publisherSha256").GetString() <> PublisherPin OrElse root.GetProperty("feedBase").GetString() <> "https://sgennadi.github.io/DISM-GUI/independent/stable/" Then Throw New SecurityException("Unexpected production bundle identity.")
                For Each item In root.GetProperty("files").EnumerateArray()
                    Dim pathValue = item.GetProperty("path").GetString()
                    Dim resourceName As String = Nothing
                    If pathValue Is Nothing OrElse Not mapping.TryGetValue(pathValue, resourceName) Then Continue For
                    Dim bytes = item.GetProperty("bytes").GetInt64()
                    Dim hashText = item.GetProperty("sha256").GetString()
                    If bytes < 1 OrElse bytes > IndependentUpdateManifest.MaxArchiveBytes OrElse hashText Is Nothing OrElse hashText.Length <> 64 Then Throw New SecurityException("Unexpected signed file metadata.")
                    Dim hash = Convert.FromHexString(hashText)
                    If Not entries.TryAdd(resourceName, New SignedFile(pathValue, bytes, hash)) Then Throw New SecurityException("Duplicate signed file entry.")
                Next
            End Using
            If entries.Count <> mapping.Count Then Throw New SecurityException("Signed manifest does not cover the complete embedded setup.")
            For Each item In entries
                Using stream = Resource(item.Key)
                    CheckBytes(stream, item.Value)
                    If item.Key = "launcher.exe" Then IndependentUpdatePe.RequireNative(stream, arch, False, "Embedded production launcher")
                End Using
            Next
            Dim approved = IndependentUpdateManifest.VerifyConfirmed(ReadSmall("release.json", 1, IndependentUpdateManifest.MaxManifestBytes), ReadSmall("release.sig", 384, 1024), key, New Version(ProductVersion), arch)
            If approved.AssetName <> assetName Then Throw New SecurityException("Unexpected initial release filename.")
            Using archive = Resource("package.zip")
                approved.VerifyArchive(archive, CancellationToken.None)
            End Using
            Return New VerifiedPackage(arch, assetName, entries)
        End Function

        Private Function VerifyInstalled(package As VerifiedPackage, target As String) As FileStream
            IndependentUpdateAccess.RequireTrustedAncestors(Path.GetDirectoryName(target))
            IndependentUpdateAccess.RequireDirectory(target, True)
            IndependentUpdateAccess.RequireDirectory(Path.Combine(target, "state"), True)
            Dim installed = Path.Combine(target, LauncherName)
            IndependentUpdateAccess.RequireFile(installed)
            Dim stream As New FileStream(installed, FileMode.Open, FileAccess.Read, FileShare.Read)
            Try
                CheckBytes(stream, package.Files("launcher.exe"))
                IndependentUpdatePe.RequireNative(stream, package.Architecture, False, "Installed production launcher")
                Return stream
            Catch
                stream.Dispose()
                Throw
            End Try
        End Function

        Private Sub ExtractOne(stage As String, resourceName As String, filename As String, package As VerifiedPackage)
            IndependentUpdateAccess.RequireDirectory(stage, True)
            Dim pathValue = Path.Combine(stage, filename)
            Using stream = Resource(resourceName), destination As New FileStream(pathValue, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
                stream.CopyTo(destination)
                destination.Flush(True)
                CheckBytes(destination, package.Files(resourceName))
            End Using
            IndependentUpdateAccess.RequireFile(pathValue)
        End Sub

        Private Sub InstallInitial(package As VerifiedPackage, parent As String)
            Dim stage = Path.Combine(parent, "DISM-GUI-setup-" & Guid.NewGuid().ToString("N"))
            IndependentUpdateAccess.CreatePrivateRoot(stage)
            Dim files As String() = {LauncherName, "release.json", "release.sig", package.ArchiveName}
            Try
                ExtractOne(stage, "launcher.exe", files(0), package)
                ExtractOne(stage, "release.json", files(1), package)
                ExtractOne(stage, "release.sig", files(2), package)
                ExtractOne(stage, "package.zip", files(3), package)
                Dim launcher = Path.Combine(stage, LauncherName)
                Using lease As New FileStream(launcher, FileMode.Open, FileAccess.Read, FileShare.Read)
                    CheckBytes(lease, package.Files("launcher.exe"))
                    Dim start As New ProcessStartInfo(launcher) With {
                        .UseShellExecute = False, .CreateNoWindow = True, .WorkingDirectory = stage,
                        .RedirectStandardOutput = True, .RedirectStandardError = True
                    }
                    start.ArgumentList.Add("--setup")
                    start.ArgumentList.Add(stage)
                    Using child = Process.Start(start)
                        If child Is Nothing Then Throw New IOException("Could not start the verified production launcher.")
                        Dim output = child.StandardOutput.ReadToEndAsync()
                        Dim errors = child.StandardError.ReadToEndAsync()
                        If Not child.WaitForExit(300000) Then
                            child.Kill(True)
                            child.WaitForExit()
                            Throw New IOException("Initial setup timed out. Existing state has not been overwritten.")
                        End If
                        Dim result = output.GetAwaiter().GetResult()
                        Dim diagnostic = errors.GetAwaiter().GetResult()
                        If child.ExitCode <> 0 OrElse Not result.Contains("SETUP|" & ProductVersion & "|", StringComparison.Ordinal) Then Throw New IOException("Initial setup was blocked: " & diagnostic.Trim())
                    End Using
                End Using
            Finally
                ' Only remove exact files in the protected staging directory
                ' that this process created. Never recursively delete a path.
                Try
                    IndependentUpdateAccess.RequireTrustedAncestors(parent)
                    IndependentUpdateAccess.RequireDirectory(stage, True)
                    For Each filename In files
                        Dim pathValue = Path.Combine(stage, filename)
                        If File.Exists(pathValue) Then
                            IndependentUpdateAccess.RequireFile(pathValue)
                            File.Delete(pathValue)
                        End If
                    Next
                    Directory.Delete(stage, False)
                Catch ex As Exception
                    WriteDiagnostic("Setup staging cleanup retained " & stage & ": " & ex.Message, True)
                End Try
            End Try
        End Sub

        Private Sub WriteDiagnostic(message As String, Optional isError As Boolean = False)
            Try
                Using stream = If(isError, Console.OpenStandardError(), Console.OpenStandardOutput()), writer As New StreamWriter(stream, New UTF8Encoding(False), 1024, True)
                    writer.WriteLine(message)
                    writer.Flush()
                End Using
            Catch ex As IOException
                ' GUI invocations do not require a console.
            End Try
        End Sub

        Private Sub Execute(installOnly As Boolean, status As IProgress(Of String))
            status?.Report("Verifying signed files...")
            Dim package = VerifyEmbedded()
            Dim parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)
            If String.IsNullOrWhiteSpace(parent) OrElse Not Path.IsPathFullyQualified(parent) Then Throw New SecurityException("Local application-data folder is unavailable.")
            parent = Path.GetFullPath(parent)
            IndependentUpdateAccess.RequireTrustedAncestors(parent)
            Dim target = Path.Combine(parent, "DISM GUI Independent-" & package.Architecture)
            If Not Directory.Exists(target) AndAlso Not File.Exists(target) Then
                status?.Report("Preparing DISM GUI for first use...")
                InstallInitial(package, parent)
            End If
            status?.Report("Opening DISM GUI...")
            Using lease = VerifyInstalled(package, target)
                ' The launcher is independently authenticated against the
                ' signed production bundle, not just trusted by filename.
                If installOnly Then
                    WriteDiagnostic("SETUP|" & package.Architecture & "|" & ProductVersion)
                    Return
                End If
                Dim start As New ProcessStartInfo(Path.Combine(target, LauncherName)) With {
                    .UseShellExecute = False, .WorkingDirectory = target
                }
                Using child = Process.Start(start)
                    If child Is Nothing Then Throw New IOException("Could not start the installed production launcher.")
                End Using
            End Using
        End Sub

        Private Sub RunWindow()
            Using window As New Form With {
                .Text = "DISM GUI Independent " & ProductVersion,
                .ClientSize = New Size(420, 104), .StartPosition = FormStartPosition.CenterScreen,
                .FormBorderStyle = FormBorderStyle.FixedDialog, .MaximizeBox = False,
                .MinimizeBox = False, .ControlBox = False, .AutoScaleMode = AutoScaleMode.Dpi
            }
                Dim caption As New Label With {.AutoSize = False, .Dock = DockStyle.Top, .Height = 38, .TextAlign = ContentAlignment.MiddleLeft, .Text = "Verifying signed files..."}
                Dim progressBar As New ProgressBar With {.Dock = DockStyle.Top, .Height = 18, .Style = ProgressBarStyle.Marquee, .MarqueeAnimationSpeed = 30}
                Dim panel As New Panel With {.Dock = DockStyle.Fill, .Padding = New Padding(18)}
                panel.Controls.Add(progressBar)
                panel.Controls.Add(caption)
                window.Controls.Add(panel)
                Dim finished = False
                AddHandler window.FormClosing, Sub(sender, e)
                                                   If Not finished Then e.Cancel = True
                                               End Sub
                AddHandler window.Shown, Async Sub(sender, e)
                                             Dim report As IProgress(Of String) = New Progress(Of String)(Sub(value) caption.Text = value)
                                             Try
                                                 Await Task.Run(Sub() Execute(False, report))
                                                 Environment.ExitCode = 0
                                             Catch ex As Exception
                                                 Environment.ExitCode = 1
                                                 WriteDiagnostic(ex.Message, True)
                                                 MessageBox.Show(window, ex.Message, "DISM GUI blocked", MessageBoxButtons.OK, MessageBoxIcon.Error)
                                             Finally
                                                 finished = True
                                                 window.Close()
                                             End Try
                                         End Sub
                Application.Run(window)
            End Using
        End Sub

        <STAThread>
        Public Sub Main(args As String())
            Try
                If args.Length = 1 AndAlso args(0) = "--verify" Then
                    Dim package = VerifyEmbedded()
                    WriteDiagnostic("VERIFIED|" & package.Architecture & "|" & ProductVersion)
                ElseIf args.Length = 1 AndAlso args(0) = "--install-only" Then
                    Execute(True, Nothing)
                ElseIf args.Length = 0 Then
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
                    Application.EnableVisualStyles()
                    Application.SetCompatibleTextRenderingDefault(False)
                    RunWindow()
                Else
                    Throw New ArgumentException("Unsupported arguments.")
                End If
            Catch ex As Exception
                Environment.ExitCode = 1
                WriteDiagnostic(ex.Message, True)
            End Try
        End Sub
    End Module
End Namespace
