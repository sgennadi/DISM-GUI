Option Strict On
Imports System
Imports System.ComponentModel
Imports System.Globalization
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.RegularExpressions
Imports Microsoft.Win32.SafeHandles

Namespace IndependentDismGui
    Partial Friend NotInheritable Class DismNativeInventory
        Private Const WimMountTag As UInteger = &H80000008UI
        Private Const FileAttributeTagInfo As Integer = 9
        Private Const MaxPublishedInfBytes As Long = 16777216L

        <StructLayout(LayoutKind.Sequential)>
        Private Structure AttributeTag
            Public Attributes As UInteger
            Public ReparseTag As UInteger
        End Structure

        <DllImport("kernel32.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function CreateFileW(name As String, access As UInteger, share As UInteger, security As IntPtr, creation As UInteger, flags As UInteger, template As IntPtr) As SafeFileHandle
        End Function
        <DllImport("kernel32.dll", ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function GetFileInformationByHandleEx(handle As SafeFileHandle, kind As Integer, ByRef data As AttributeTag, size As UInteger) As <MarshalAs(UnmanagedType.Bool)> Boolean
        End Function
        <DllImport("kernel32.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function GetFinalPathNameByHandleW(handle As SafeFileHandle, path As StringBuilder, length As UInteger, flags As UInteger) As UInteger
        End Function

        ' A published OEM name is a single filename, never a relative path.
        Friend Shared Function IsPublishedOemInfName(name As String) As Boolean
            Return name IsNot Nothing AndAlso Regex.IsMatch(name, "\Aoem[0-9]{1,10}\.inf\z", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
        End Function

        Private Shared Function ReadTag(handle As SafeFileHandle) As UInteger
            Dim info As AttributeTag
            If Not GetFileInformationByHandleEx(handle, FileAttributeTagInfo, info, CUInt(Marshal.SizeOf(Of AttributeTag)())) Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot read mounted INF reparse tag.")
            If (info.Attributes And CUInt(FileAttributes.Directory)) <> 0UI Then Throw New IOException("Published INF is a directory.")
            If (info.Attributes And CUInt(FileAttributes.ReparsePoint)) = 0UI Then Return 0UI
            Return info.ReparseTag
        End Function

        ' IO_REPARSE_TAG_WIM is a Microsoft WIM Mount backing-file tag,
        ' not a pathname surrogate. Never permit symlinks, junctions, WOF,
        ' cloud placeholders or unknown tags as substitutes.
        Friend Shared Function IsMountedInfTagAllowed(tag As UInteger) As Boolean
            Return tag = 0UI OrElse tag = WimMountTag
        End Function

        Private Shared Function CheckPublishedLeaf(full As String) As UInteger
            ' OPEN_REPARSE_POINT: inspect the leaf without following its tag.
            Using handle = CreateFileW(full, 0UI, 7UI, IntPtr.Zero, 3UI, &H200000UI, IntPtr.Zero)
                If handle Is Nothing OrElse handle.IsInvalid Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect mounted INF leaf.")
                Dim tag = ReadTag(handle)
                If Not IsMountedInfTagAllowed(tag) Then Throw New IOException("Unsupported mounted INF reparse tag 0x" & tag.ToString("X8", CultureInfo.InvariantCulture))
                Return tag
            End Using
        End Function

        Private Shared Sub RequireSameFinalPath(handle As SafeFileHandle, expected As String)
            Dim buffer As New StringBuilder(32768)
            Dim length = GetFinalPathNameByHandleW(handle, buffer, CUInt(buffer.Capacity), 0UI)
            If length = 0UI Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot resolve mounted INF handle.")
            If length >= CUInt(buffer.Capacity) Then Throw New IOException("Resolved mounted INF path exceeds limit.")
            Dim finalPath = buffer.ToString()
            If Not finalPath.StartsWith("\\?\", StringComparison.Ordinal) Then Throw New IOException("Unexpected mounted INF handle path.")
            If Not String.Equals(finalPath.Substring(4), expected, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Mounted INF resolved outside the reviewed file.")
        End Sub

        ' Internal callers are inside a validated DISM mount lifecycle.
        ' This exception to source-file RejectLinks is limited to the leaf
        ' in the registered mount's Windows\INF directory. No source/CAT or
        ' directory link policy changes. Hash only through the read handle.
        Private Shared Function HashPublishedInf(targetInfFolder As String, publishedName As String, ByRef tag As UInteger) As String
            If Not IsPublishedOemInfName(publishedName) Then Throw New IOException("Invalid published OEM INF name.")
            Dim folder = LocalPath(targetInfFolder)
            Dim directory As New DirectoryInfo(folder)
            If Not String.Equals(directory.Name, "INF", StringComparison.OrdinalIgnoreCase) OrElse directory.Parent Is Nothing OrElse Not String.Equals(directory.Parent.Name, "Windows", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Expected mounted Windows\INF directory.")
            RejectReparseAncestors(directory)
            Dim full = Path.Combine(folder, publishedName)
            tag = CheckPublishedLeaf(full)
            Using guard As New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read)
                RequireSameFinalPath(guard.SafeFileHandle, full)
                Dim openedTag = ReadTag(guard.SafeFileHandle)
                If Not IsMountedInfTagAllowed(openedTag) Then Throw New IOException("Opened INF has unsupported reparse tag 0x" & openedTag.ToString("X8", CultureInfo.InvariantCulture))
                If guard.Length < 1 OrElse guard.Length > MaxPublishedInfBytes Then Throw New IOException("Published INF length outside verification limit.")
                Dim fingerprint = Convert.ToHexString(SHA256.HashData(guard))
                RequireSameFinalPath(guard.SafeFileHandle, full)
                RejectReparseAncestors(directory)
                ' A WIM-backed file can be materialized by the filter. Allow
                ' the tag to become ordinary, but never a different type.
                CheckPublishedLeaf(full)
                Return fingerprint
            End Using
        End Function

        Friend Shared Function FingerprintMountedPublishedInf(expected As DismMountRecord, publishedName As String) As (Sha256 As String, ReparseTag As UInteger)
            RequireAdministrator()
            Return WithLifecycle(Function()
                                     Dim current = MatchMount(LoadMountRecords(), expected)
                                     If current.Status <> 0 OrElse (current.Mode <> 0 AndAlso current.Mode <> 1) Then Throw New IOException("Select a healthy mounted image.")
                                     Dim tag As UInteger
                                     Dim digest = HashPublishedInf(Path.Combine(LocalPath(current.MountPath), "Windows", "INF"), publishedName, tag)
                                     MatchMount(LoadMountRecords(), current)
                                     Return (digest, tag)
                                 End Function)
        End Function
    End Class
End Namespace
