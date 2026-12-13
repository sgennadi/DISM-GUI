Option Strict On
Imports System
Imports System.ComponentModel
Imports System.Collections.Generic
Imports System.Linq
Imports System.Threading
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
            Return HashMountedLeaf(Path.Combine(folder, publishedName), MaxPublishedInfBytes, tag)
        End Function

        Private Shared Function HashMountedLeaf(full As String, maxBytes As Long, ByRef tag As UInteger) As String
            Dim directory As New DirectoryInfo(Path.GetDirectoryName(full))
            RejectReparseAncestors(directory)
            tag = CheckPublishedLeaf(full)
            Using guard As New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read)
                RequireSameFinalPath(guard.SafeFileHandle, full)
                Dim openedTag = ReadTag(guard.SafeFileHandle)
                If Not IsMountedInfTagAllowed(openedTag) Then Throw New IOException("Opened INF has unsupported reparse tag 0x" & openedTag.ToString("X8", CultureInfo.InvariantCulture))
                If guard.Length < 0 OrElse guard.Length > maxBytes OrElse (maxBytes = MaxPublishedInfBytes AndAlso guard.Length = 0) Then Throw New IOException("Mounted package member length outside verification limit: " & Path.GetFileName(full))
                Dim fingerprint = Convert.ToHexString(SHA256.HashData(guard))
                RequireSameFinalPath(guard.SafeFileHandle, full)
                RejectReparseAncestors(directory)
                ' A WIM-backed file can be materialized by the filter. Allow
                ' the tag to become ordinary, but never a different type.
                CheckPublishedLeaf(full)
                Return fingerprint
            End Using
        End Function

        ' Used by the real-image acceptance test, not as a substitute for
        ' the ordinary preflight CAT audit or hardware-installation test.
        Friend Shared Function SafeStoreRelativePath(relative As String) As String
            If String.IsNullOrWhiteSpace(relative) OrElse relative.Length > 512 OrElse Path.IsPathRooted(relative) OrElse relative.Contains(":"c) Then Throw New IOException("Invalid DriverStore member path.")
            Dim parts = relative.Replace("/"c, "\"c).Split("\"c)
            If parts.Length > 16 OrElse parts.Any(Function(part) part.Length = 0 OrElse part = "." OrElse part = ".." OrElse part.EndsWith("."c) OrElse part.EndsWith(" "c) OrElse part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) Then Throw New IOException("Unsafe DriverStore member path.")
            Return String.Join(Path.DirectorySeparatorChar, parts)
        End Function

        Friend Shared Function FingerprintMountedStorePackage(expected As DismMountRecord, details As DismInfDetails, audit As DismPackageAuditResult, dependencies As DismInfDependencyResult, infSha As String, cancellation As CancellationToken) As IReadOnlyDictionary(Of String, String)
            RequireAdministrator()
            If details Is Nothing OrElse details.Package Is Nothing OrElse audit Is Nothing OrElse dependencies Is Nothing Then Throw New IOException("Package verification snapshot missing.")
            Dim infName = SafeStoreRelativePath(Path.GetFileName(details.Package.OriginalFile))
            Dim catName = SafeStoreRelativePath(Path.GetFileName(details.Package.Catalog))
            If Not String.Equals(Path.GetExtension(infName), ".inf", StringComparison.OrdinalIgnoreCase) OrElse Not String.Equals(Path.GetExtension(catName), ".cat", StringComparison.OrdinalIgnoreCase) OrElse Not audit.MatchesIdentity(infName, infSha, audit.CatalogSha256) Then Throw New IOException("Invalid reviewed package identity.")
            Dim wanted As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {{infName, infSha}, {catName, audit.CatalogSha256}}
            For Each relative In dependencies.RequiredFiles
                cancellation.ThrowIfCancellationRequested()
                Dim normalized = SafeStoreRelativePath(relative)
                Dim row = audit.Rows.SingleOrDefault(Function(item) String.Equals(item.RelativePath, normalized, StringComparison.OrdinalIgnoreCase))
                If row Is Nothing OrElse Not row.Trusted Then Throw New IOException("Missing reviewed source member: " & normalized)
                Dim existing As String = Nothing
                If wanted.TryGetValue(normalized, existing) AndAlso Not String.Equals(existing, row.Sha256, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Conflicting reviewed package fingerprint: " & normalized)
                wanted(normalized) = row.Sha256
            Next
            If wanted.Count > 2048 Then Throw New IOException("DriverStore verification file limit exceeded.")
            Return WithLifecycle(Function()
                                     Dim current = MatchMount(LoadMountRecords(), expected)
                                     If current.Status <> 0 OrElse current.Mode <> 1 Then Throw New IOException("DriverStore persistence audit requires a healthy read-only mount.")
                                     Dim repository = Path.Combine(LocalPath(current.MountPath), "Windows", "System32", "DriverStore", "FileRepository")
                                     RejectReparseAncestors(New DirectoryInfo(repository))
                                     Dim matches As New List(Of Dictionary(Of String, String))()
                                     Dim examined = 0
                                     For Each candidate In Directory.EnumerateDirectories(repository)
                                         cancellation.ThrowIfCancellationRequested()
                                         If Not Path.GetFileName(candidate).StartsWith(infName & "_", StringComparison.OrdinalIgnoreCase) Then Continue For
                                         examined += 1
                                         If examined > 128 Then Throw New IOException("DriverStore package identity search limit exceeded.")
                                         RejectReparseAncestors(New DirectoryInfo(candidate))
                                         Dim tag As UInteger
                                         Dim infFile = Path.Combine(candidate, infName)
                                         Dim catFile = Path.Combine(candidate, catName)
                                         If Not File.Exists(infFile) OrElse Not File.Exists(catFile) Then Continue For
                                         Dim actualInf = HashMountedLeaf(infFile, MaxPublishedInfBytes, tag)
                                         If Not String.Equals(actualInf, infSha, StringComparison.OrdinalIgnoreCase) Then Continue For
                                         Dim actualCat = HashMountedLeaf(catFile, 536870912L, tag)
                                         If Not String.Equals(actualCat, audit.CatalogSha256, StringComparison.OrdinalIgnoreCase) Then Continue For
                                         Dim actual As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {{infName, actualInf}, {catName, actualCat}}
                                         Dim complete As Boolean = True
                                         For Each pair In wanted
                                             cancellation.ThrowIfCancellationRequested()
                                             If actual.ContainsKey(pair.Key) Then Continue For
                                             Dim full = Path.GetFullPath(Path.Combine(candidate, pair.Key))
                                             If Not full.StartsWith(candidate & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("DriverStore member escaped its package.")
                                             If Not File.Exists(full) Then
                                                 complete = False
                                                 Exit For
                                             End If
                                             Dim hash = HashMountedLeaf(full, 536870912L, tag)
                                             If Not String.Equals(hash, pair.Value, StringComparison.OrdinalIgnoreCase) Then
                                                 complete = False
                                                 Exit For
                                             End If
                                             actual.Add(pair.Key, hash)
                                         Next
                                         If complete Then matches.Add(actual)
                                     Next
                                     MatchMount(LoadMountRecords(), current)
                                     If matches.Count <> 1 Then Throw New IOException("Expected one complete persisted DriverStore package for " & infName & "; found " & matches.Count & " matching INF/CAT/declared-payload sets.")
                                     Return CType(New System.Collections.ObjectModel.ReadOnlyDictionary(Of String, String)(matches(0)), IReadOnlyDictionary(Of String, String))
                                 End Function)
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
