Option Strict On
Imports System
Imports System.IO
Imports System.IO.Compression
Imports System.Security
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module IndependentUpdateArchiveSmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub

        Private Sub Build(stream As Stream, names As String(), Optional mode As Integer = 0)
            Using zip As New ZipArchive(stream, ZipArchiveMode.Create, True)
                For i As Integer = 0 To names.Length - 1
                    Dim entry = zip.CreateEntry(names(i))
                    If i = names.Length - 1 AndAlso mode <> 0 Then entry.ExternalAttributes = mode
                    If Not names(i).EndsWith("/", StringComparison.Ordinal) Then
                        Using output = entry.Open()
                            output.WriteByte(CByte(i + 1))
                        End Using
                    End If
                Next
            End Using
        End Sub

        Private Sub Reject(names As String(), caption As String, Optional mode As Integer = 0)
            Using stream As New MemoryStream()
                Build(stream, names, mode)
                stream.Position = 0
                Using zip As New ZipArchive(stream, ZipArchiveMode.Read, True)
                    Dim blocked As Boolean = False
                    Try
                        IndependentUpdateArchive.ValidateEntries(zip, CancellationToken.None)
                    Catch ex As SecurityException
                        blocked = True
                    End Try
                    Require(blocked, caption)
                End Using
            End Using
        End Sub

        Public Sub Run()
            Dim exe = IndependentUpdateArchive.ExecutableName
            For Each name In New String() {"../escape.dll", "/absolute.dll", "C:/outside.dll", "native\outside.dll", "file.dll:stream", "NUL.txt", "COM1.dll", "native//file.dll", "file.dll.", "file.dll ", "PROGRA~1/file.dll"}
                Reject(New String() {exe, name}, "unsafe ZIP path rejected: " & name)
            Next
            Reject(New String() {exe, exe.ToUpperInvariant()}, "case alias rejected")
            Reject(New String() {exe, "native", "native/file.dll"}, "file directory collision rejected")
            Reject(New String() {exe, "native/a.dll", "Native/b.dll"}, "directory spelling collision rejected")
            Reject(New String() {exe, "link.dll"}, "symlink rejected", -1610612736)
            Reject(New String() {exe, "link.dll"}, "reparse entry rejected", &H400)
            Reject(New String() {"README.txt"}, "missing executable rejected")
            Dim root = Path.Combine(Path.GetTempPath(), "independent-zip-test-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Try
                Dim asset = "DISM-GUI-Independent-1.2.3-win-x64.zip"
                Dim archive = Path.Combine(root, asset)
                Using stream As New FileStream(archive, FileMode.CreateNew)
                    Build(stream, New String() {exe, "native/", "native/x64/libwim-15.dll"})
                End Using
                Dim bytes = File.ReadAllBytes(archive)
                Using publisher = RSA.Create(3072)
                    Dim manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(New With {.schema = 1, .product = IndependentUpdateManifest.ProductId, .channel = "stable", .architecture = "x64", .version = "1.2.3", .asset = asset, .bytes = bytes.Length, .sha256 = Convert.ToHexString(SHA256.HashData(bytes))}))
                    Dim signed = publisher.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)
                    Dim approved = IndependentUpdateManifest.Verify(manifest, signed, publisher.ExportSubjectPublicKeyInfo(), New Version(1, 2, 2), "x64")
                    Dim stagedPath As String
                    Using staged = IndependentUpdateArchive.Stage(approved, archive, root, CancellationToken.None)
                        stagedPath = staged.StagingDirectory
                        Require(File.ReadAllBytes(Path.Combine(stagedPath, exe))(0) = 1 AndAlso File.ReadAllBytes(Path.Combine(stagedPath, "native", "x64", "libwim-15.dll"))(0) = 3, "signed ZIP extracted exactly")
                    End Using
                    Require(Not Directory.Exists(stagedPath), "staging removed on disposal")
                    bytes(0) = CByte(bytes(0) Xor 1)
                    File.WriteAllBytes(archive, bytes)
                    Dim blocked As Boolean = False
                    Try
                        Using staged = IndependentUpdateArchive.Stage(approved, archive, root, CancellationToken.None)
                        End Using
                    Catch ex As SecurityException
                        blocked = True
                    End Try
                    Require(blocked AndAlso Directory.GetDirectories(root).Length = 0, "tampered archive rejected before extraction")
                End Using
            Finally
                Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
