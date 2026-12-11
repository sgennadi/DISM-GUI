Option Strict On
Imports System
Imports System.ComponentModel
Imports System.Globalization
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports Microsoft.Win32.SafeHandles

Namespace IndependentDismGui
    Friend NotInheritable Class DismCatalogResult
        Public ReadOnly Property Status As String
        Public ReadOnly Property Detail As String
        Public ReadOnly Property Trusted As Boolean
        Public ReadOnly Property CatalogSha256 As String

        Public Sub New(status As String, detail As String, trusted As Boolean, Optional catalogSha256 As String = "")
            Me.Status = status
            Me.Detail = detail
            Me.Trusted = trusted
            Me.CatalogSha256 = catalogSha256
        End Sub
    End Class

    ' Independent INF membership and host Authenticode trust audit.
    ' This is NOT a complete driver package or target OS kernel policy check.
    Friend NotInheritable Class DismCatalogTrust
        Private Shared ReadOnly DriverSubsystem As New Guid("F750E6C3-38EE-11D1-85E5-00C04FC295EE")
        Private Shared ReadOnly AuthenticodePolicy As New Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE")

        ' Native WinTrust structs use normal platform alignment, not DISM pack=1.
        <StructLayout(LayoutKind.Sequential)>
        Private Structure CatalogInfo
            Public Size As UInteger
            Public CatalogVersion As UInteger
            Public CatalogPath As IntPtr
            Public MemberTag As IntPtr
            Public MemberPath As IntPtr
            Public MemberFile As IntPtr
            Public Hash As IntPtr
            Public HashLength As UInteger
            Public CatalogContext As IntPtr
            Public AdminContext As IntPtr
        End Structure

        <StructLayout(LayoutKind.Sequential)>
        Private Structure TrustData
            Public Size As UInteger
            Public PolicyData As IntPtr
            Public SipData As IntPtr
            Public UIChoice As UInteger
            Public RevocationChecks As UInteger
            Public UnionChoice As UInteger
            Public CatalogPointer As IntPtr
            Public StateAction As UInteger
            Public StateData As IntPtr
            Public UrlReference As IntPtr
            Public ProviderFlags As UInteger
            Public UIContext As UInteger
            Public SignatureSettings As IntPtr
        End Structure

        <DllImport("wintrust.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function CryptCATAdminAcquireContext2(ByRef admin As IntPtr, ByRef subsystem As Guid, algorithm As String, strongPolicy As IntPtr, flags As UInteger) As Boolean
        End Function

        <DllImport("wintrust.dll", ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function CryptCATAdminCalcHashFromFileHandle2(admin As IntPtr, file As SafeFileHandle, ByRef length As UInteger, hash As IntPtr, flags As UInteger) As Boolean
        End Function

        <DllImport("wintrust.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function CryptCATAdminReleaseContext(admin As IntPtr, flags As UInteger) As Boolean
        End Function

        <DllImport("wintrust.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function WinVerifyTrust(window As IntPtr, ByRef policy As Guid, ByRef data As TrustData) As Integer
        End Function

        Friend Shared Function ResolveCatalog(inf As String, catalog As String) As String
            If String.IsNullOrWhiteSpace(inf) OrElse String.IsNullOrWhiteSpace(catalog) Then Throw New ArgumentException("No explicit catalog was reported by DISM.")
            Dim source = Path.GetFullPath(inf)
            Dim name = Path.GetFileName(catalog)
            If Not String.Equals(Path.GetExtension(name), ".cat", StringComparison.OrdinalIgnoreCase) OrElse name.IndexOf(":"c) >= 0 Then Throw New ArgumentException("Invalid catalog filename.")
            Dim sibling = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source), name))
            If Not String.Equals(catalog, name, StringComparison.OrdinalIgnoreCase) Then
                If Not Path.IsPathFullyQualified(catalog) OrElse Not String.Equals(Path.GetFullPath(catalog), sibling, StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("Catalog must be alongside the selected INF.")
            End If
            Return sibling
        End Function

        Friend Shared Sub RejectLinks(path As String)
            If (File.GetAttributes(path) And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Reparse points are not accepted during catalog verification.")
            Dim folder = New FileInfo(path).Directory
            While folder IsNot Nothing
                If (folder.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("Catalog or INF is under a reparse point.")
                folder = folder.Parent
            End While
        End Sub

        Public Shared Function AuditInf(inf As String, catalog As String) As DismCatalogResult
            Try
                Dim source = Path.GetFullPath(inf)
                If Not String.Equals(Path.GetExtension(source), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("Expected an INF file.")
                Dim catalogPath = ResolveCatalog(source, catalog)
                If Not File.Exists(catalogPath) Then Return New DismCatalogResult("CAT missing", "The catalog reported by DISM is not present alongside the INF.", False)
                RejectLinks(source)
                RejectLinks(catalogPath)
                Using member As New FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read),
                      catalogGuard As New FileStream(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read)
                    Dim audit = VerifyMember(member, source, catalogPath)
                    If Not audit.Trusted Then Return audit
                    catalogGuard.Position = 0
                    Return New DismCatalogResult("INF/CAT trusted", audit.Detail & " Remaining package files and target kernel policy were not verified.", True, Convert.ToHexString(SHA256.HashData(catalogGuard)))
                End Using
            Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is ArgumentException OrElse TypeOf ex Is UnauthorizedAccessException OrElse TypeOf ex Is Win32Exception OrElse TypeOf ex Is DllNotFoundException OrElse TypeOf ex Is EntryPointNotFoundException OrElse TypeOf ex Is BadImageFormatException OrElse TypeOf ex Is NotSupportedException
                Return New DismCatalogResult("CAT unverified", ex.Message, False)
            End Try
        End Function

        Friend Shared Function VerifyMember(member As FileStream, memberPath As String, catalogPath As String) As DismCatalogResult
            Dim admin As IntPtr
            Dim subsystem = DriverSubsystem
            If Not CryptCATAdminAcquireContext2(admin, subsystem, "SHA256", IntPtr.Zero, 0UI) Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Could not acquire SHA-256 catalog context.")
            Dim hashBuffer As IntPtr
            Dim catalogString As IntPtr
            Dim memberString As IntPtr
            Dim tagString As IntPtr
            Dim catalogPointer As IntPtr
            Try
                ' Allocate the exact SHA-256 length; refuse any unexpected algorithm.
                Dim hashLength As UInteger = 32UI
                hashBuffer = Marshal.AllocHGlobal(32)
                member.Position = 0
                If Not CryptCATAdminCalcHashFromFileHandle2(admin, member.SafeFileHandle, hashLength, hashBuffer, 0UI) Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Catalog member hash could not be calculated.")
                If hashLength <> 32UI Then Throw New IOException("Catalog member hash was not SHA-256.")
                Dim hashBytes(31) As Byte
                Marshal.Copy(hashBuffer, hashBytes, 0, 32)
                catalogString = Marshal.StringToHGlobalUni(catalogPath)
                memberString = Marshal.StringToHGlobalUni(memberPath)
                tagString = Marshal.StringToHGlobalUni(Convert.ToHexString(hashBytes))
                Dim info As New CatalogInfo With {
                    .Size = CUInt(Marshal.SizeOf(Of CatalogInfo)()),
                    .CatalogPath = catalogString,
                    .MemberPath = memberString,
                    .MemberTag = tagString,
                    .MemberFile = member.SafeFileHandle.DangerousGetHandle(),
                    .Hash = hashBuffer,
                    .HashLength = hashLength,
                    .AdminContext = admin
                }
                catalogPointer = Marshal.AllocHGlobal(Marshal.SizeOf(Of CatalogInfo)())
                Marshal.StructureToPtr(info, catalogPointer, False)
                Dim trust As New TrustData With {
                    .Size = CUInt(Marshal.SizeOf(Of TrustData)()),
                    .UIChoice = 2UI,
                    .RevocationChecks = 1UI,
                    .UnionChoice = 2UI,
                    .CatalogPointer = catalogPointer,
                    .StateAction = 1UI,
                    .ProviderFlags = &H3080UI ' Cached revocation; reject MD2/MD4.
                }
                Dim policy = AuthenticodePolicy
                Dim rc As Integer
                Dim closeResult As Integer
                Try
                    ' Explicit catalog, no registration in the host catalog database,
                    ' no UI and no online certificate/revocation retrieval.
                    member.Position = 0
                    rc = WinVerifyTrust(New IntPtr(-1), policy, trust)
                Finally
                    trust.StateAction = 2UI
                    closeResult = WinVerifyTrust(New IntPtr(-1), policy, trust)
                End Try
                GC.KeepAlive(member)
                If rc <> 0 Then Return New DismCatalogResult("CAT unverified", "SHA-256 member / host Authenticode trust not established (0x" & rc.ToString("X8", CultureInfo.InvariantCulture) & "). Offline revocation data may be unavailable.", False)
                If closeResult <> 0 Then Return New DismCatalogResult("CAT unverified", "WinVerifyTrust state cleanup failed: 0x" & closeResult.ToString("X8", CultureInfo.InvariantCulture), False)
                Return New DismCatalogResult("Member/CAT trusted", "SHA-256 catalog membership and host Authenticode trust verified using cached revocation information.", True)
            Finally
                If catalogPointer <> IntPtr.Zero Then Marshal.FreeHGlobal(catalogPointer)
                If tagString <> IntPtr.Zero Then Marshal.FreeHGlobal(tagString)
                If memberString <> IntPtr.Zero Then Marshal.FreeHGlobal(memberString)
                If catalogString <> IntPtr.Zero Then Marshal.FreeHGlobal(catalogString)
                If hashBuffer <> IntPtr.Zero Then Marshal.FreeHGlobal(hashBuffer)
                CryptCATAdminReleaseContext(admin, 0UI)
            End Try
        End Function
    End Class
End Namespace
