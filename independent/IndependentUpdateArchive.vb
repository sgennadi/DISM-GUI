Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.IO.Compression
Imports System.Security
Imports System.Security.AccessControl
Imports System.Security.Principal
Imports System.Threading

Namespace IndependentDismGui
    ' Staging only. Never installs or starts an extracted executable.
    Friend NotInheritable Class IndependentUpdateArchive
        Implements IDisposable

        Friend Const ExecutableName As String = "DISM GUI Independent.exe"
        Private ReadOnly root As String
        Private closed As Boolean
        Public ReadOnly Property StagingDirectory As String
            Get
                If closed Then Throw New ObjectDisposedException(NameOf(IndependentUpdateArchive))
                Return root
            End Get
        End Property

        Private Sub New(root As String)
            Me.root = root
        End Sub

        Private NotInheritable Class PathNode
            Public ReadOnly Name As String
            Public ReadOnly Directory As Boolean
            Public Property ExplicitEntry As Boolean
            Public Sub New(name As String, directory As Boolean, explicitEntry As Boolean)
                Me.Name = name
                Me.Directory = directory
                Me.ExplicitEntry = explicitEntry
            End Sub
        End Class

        Private Shared Sub CheckSegment(segment As String)
            If segment.Length = 0 OrElse segment.Length > 100 OrElse segment = "." OrElse segment = ".." OrElse segment.StartsWith(" ", StringComparison.Ordinal) OrElse segment.EndsWith(" ", StringComparison.Ordinal) OrElse segment.EndsWith(".", StringComparison.Ordinal) Then Throw New SecurityException("Unsafe ZIP path segment.")
            For Each ch In segment
                Dim n = AscW(ch)
                If Not ((n >= 65 AndAlso n <= 90) OrElse (n >= 97 AndAlso n <= 122) OrElse (n >= 48 AndAlso n <= 57) OrElse ch = "-"c OrElse ch = "_"c OrElse ch = "."c OrElse ch = " "c) Then Throw New SecurityException("Unsupported ZIP path character.")
            Next
            Dim stem = segment.Split("."c)(0).TrimEnd(" "c).ToUpperInvariant()
            If stem = "CON" OrElse stem = "PRN" OrElse stem = "AUX" OrElse stem = "NUL" OrElse (stem.Length = 4 AndAlso (stem.StartsWith("COM", StringComparison.Ordinal) OrElse stem.StartsWith("LPT", StringComparison.Ordinal)) AndAlso Char.IsAsciiDigit(stem(3))) Then Throw New SecurityException("Reserved Windows device name.")
        End Sub

        Friend Shared Sub ValidateEntries(zip As ZipArchive, cancellation As CancellationToken)
            If zip.Entries.Count = 0 OrElse zip.Entries.Count > 4096 Then Throw New SecurityException("ZIP entry limit exceeded.")
            Dim nodes As New Dictionary(Of String, PathNode)(StringComparer.OrdinalIgnoreCase)
            Dim total As Long = 0
            Dim executableFound As Boolean = False
            For Each entry In zip.Entries
                cancellation.ThrowIfCancellationRequested()
                Dim name = entry.FullName
                Dim directory = name.EndsWith("/", StringComparison.Ordinal)
                If directory Then name = name.Substring(0, name.Length - 1)
                If name.Length = 0 OrElse name.Length > 220 Then Throw New SecurityException("Unsafe ZIP path length.")
                Dim segments = name.Split("/"c)
                If segments.Length > 12 Then Throw New SecurityException("ZIP depth limit exceeded.")
                Dim current = ""
                For i As Integer = 0 To segments.Length - 1
                    CheckSegment(segments(i))
                    current = If(current.Length = 0, segments(i), current & "/" & segments(i))
                    Dim last = i = segments.Length - 1
                    Dim isDirectory = Not last OrElse directory
                    Dim prior As PathNode = Nothing
                    If nodes.TryGetValue(current, prior) Then
                        If prior.Name <> current OrElse prior.Directory <> isDirectory OrElse (last AndAlso prior.ExplicitEntry) Then Throw New SecurityException("ZIP duplicate, alias or conflicting path.")
                        If last Then prior.ExplicitEntry = True
                    Else
                        nodes.Add(current, New PathNode(current, isDirectory, last))
                        If nodes.Count > 16384 Then Throw New SecurityException("ZIP path limit exceeded.")
                    End If
                Next
                Dim mode = (entry.ExternalAttributes >> 16) And &HF000
                If mode <> 0 AndAlso mode <> If(directory, &H4000, &H8000) Then Throw New SecurityException("Nonregular ZIP entry.")
                If (entry.ExternalAttributes And &H400) <> 0 OrElse (Not directory AndAlso (entry.ExternalAttributes And &H10) <> 0) Then Throw New SecurityException("Unsafe ZIP attributes.")
                If directory Then
                    If entry.Length <> 0 Then Throw New SecurityException("ZIP directory contains data.")
                Else
                    If entry.Length < 0 OrElse entry.Length > 1073741824L OrElse entry.Length > 2147483648L - total Then Throw New SecurityException("ZIP expanded size limit exceeded.")
                    total += entry.Length
                    If String.Equals(name, ExecutableName, StringComparison.Ordinal) Then executableFound = entry.Length > 0
                End If
            Next
            If Not executableFound Then Throw New SecurityException("Expected independent executable missing or empty.")
        End Sub

        Private Shared Sub CheckAncestors(folder As DirectoryInfo)
            While folder IsNot Nothing
                If (folder.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in staging workspace.")
                folder = folder.Parent
            End While
        End Sub

        Friend Shared Function Stage(manifest As IndependentUpdateManifest, archivePath As String, workRoot As String, cancellation As CancellationToken) As IndependentUpdateArchive
            If manifest Is Nothing Then Throw New ArgumentNullException(NameOf(manifest))
            cancellation.ThrowIfCancellationRequested()
            If Not Path.IsPathFullyQualified(archivePath) OrElse Not Path.IsPathFullyQualified(workRoot) OrElse archivePath.StartsWith("\\", StringComparison.Ordinal) OrElse workRoot.StartsWith("\\", StringComparison.Ordinal) Then Throw New SecurityException("Use absolute local paths.")
            Dim parent = Path.GetFullPath(workRoot)
            Dim source = Path.GetFullPath(archivePath)
            If Not Directory.Exists(parent) Then Throw New DirectoryNotFoundException(parent)
            For Each full In New String() {parent, source}
                Dim drive As New DriveInfo(Path.GetPathRoot(full))
                If drive.DriveType <> DriveType.Fixed OrElse drive.DriveFormat <> "NTFS" Then Throw New SecurityException("Fixed NTFS workspace required.")
            Next
            If Not String.Equals(Path.GetFileName(source), manifest.AssetName, StringComparison.Ordinal) Then Throw New SecurityException("Archive filename mismatch.")
            CheckAncestors(New DirectoryInfo(parent))
            CheckAncestors(New FileInfo(source).Directory)
            If (File.GetAttributes(source) And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Archive is a reparse point.")
            Using archive As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                manifest.VerifyArchive(archive, cancellation)
                archive.Position = 0
                Using zip As New ZipArchive(archive, ZipArchiveMode.Read, True)
                    ValidateEntries(zip, cancellation)
                    Dim destination = Path.Combine(parent, "independent-update-" & Guid.NewGuid().ToString("N"))
                    If Directory.Exists(destination) OrElse File.Exists(destination) Then Throw New SecurityException("Staging path already exists.")
                    Dim security As New DirectorySecurity()
                    security.SetAccessRuleProtection(True, False)
                    Using identity = WindowsIdentity.GetCurrent()
                        For Each sid In New SecurityIdentifier() {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
                            security.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
                        Next
                    End Using
                    FileSystemAclExtensions.CreateDirectory(security, destination)
                    Dim transferred As Boolean = False
                    Try
                        CheckAncestors(New DirectoryInfo(destination))
                        Dim buffer(1048575) As Byte
                        For Each entry In zip.Entries
                            cancellation.ThrowIfCancellationRequested()
                            Dim outputPath = Path.GetFullPath(Path.Combine(destination, entry.FullName.Replace("/"c, Path.DirectorySeparatorChar)))
                            If Not outputPath.StartsWith(destination & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("ZIP path escaped staging directory.")
                            If entry.FullName.EndsWith("/", StringComparison.Ordinal) Then
                                CheckAncestors(Directory.CreateDirectory(outputPath))
                            Else
                                CheckAncestors(Directory.CreateDirectory(Path.GetDirectoryName(outputPath)))
                                Using input = entry.Open(), output As New FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                                    Dim remaining = entry.Length
                                    While remaining > 0
                                        cancellation.ThrowIfCancellationRequested()
                                        Dim count = input.Read(buffer, 0, CInt(Math.Min(remaining, CLng(buffer.Length))))
                                        If count = 0 Then Throw New SecurityException("Truncated ZIP entry.")
                                        output.Write(buffer, 0, count)
                                        remaining -= count
                                    End While
                                    If input.ReadByte() <> -1 Then Throw New SecurityException("ZIP entry exceeds declared length.")
                                End Using
                            End If
                        Next
                        manifest.VerifyArchive(archive, cancellation)
                        Dim result As New IndependentUpdateArchive(destination)
                        transferred = True
                        Return result
                    Finally
                        If Not transferred Then RemoveDirectory(destination)
                    End Try
                End Using
            End Using
        End Function

        Private Shared Sub RemoveDirectory(destination As String)
            If Not Directory.Exists(destination) Then Return
            CheckAncestors(New DirectoryInfo(destination))
            Directory.Delete(destination, True)
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If closed Then Return
            RemoveDirectory(root)
            closed = True
        End Sub
    End Class
End Namespace
