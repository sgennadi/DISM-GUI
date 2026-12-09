Option Strict On
Imports System
Imports System.IO
Imports System.Text
Imports System.Collections.Generic
Imports System.Runtime.InteropServices

Namespace IndependentDismGui
    Friend NotInheritable Class WimLibBridge
        Private Const ReadOnlyInitFlags As Integer = 2
        Private Shared ReadOnly NativeGate As New Object()

        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function OpenWim(<MarshalAs(UnmanagedType.LPWStr)> path As String, flags As Integer, ByRef handle As IntPtr) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Sub FreeWim(handle As IntPtr)
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function GetImageProperty(handle As IntPtr, index As Integer, <MarshalAs(UnmanagedType.LPWStr)> key As String) As IntPtr
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function GlobalInit(flags As Integer) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Sub GlobalCleanup()
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function GetErrorString(code As Integer) As IntPtr

        Private Shared ReadOnly Fields As String(,) = {
            {"Name", "NAME"},
            {"Description", "DESCRIPTION"},
            {"Display name", "DISPLAYNAME"},
            {"Display description", "DISPLAYDESCRIPTION"},
            {"Flags", "FLAGS"},
            {"Architecture", "WINDOWS/ARCH"},
            {"Edition", "WINDOWS/EDITIONID"},
            {"Product name", "WINDOWS/PRODUCTNAME"},
            {"Installation type", "WINDOWS/INSTALLATIONTYPE"},
            {"Product type", "WINDOWS/PRODUCTTYPE"},
            {"System root", "WINDOWS/SYSTEMROOT"},
            {"Major", "WINDOWS/VERSION/MAJOR"},
            {"Minor", "WINDOWS/VERSION/MINOR"},
            {"Build", "WINDOWS/VERSION/BUILD"},
            {"Service pack build", "WINDOWS/VERSION/SPBUILD"},
            {"Service pack level", "WINDOWS/VERSION/SPLEVEL"},
            {"Default language", "WINDOWS/LANGUAGES/DEFAULT"},
            {"Total bytes", "TOTALBYTES"},
            {"Hard link bytes", "HARDLINKBYTES"},
            {"Files", "FILECOUNT"},
            {"Directories", "DIRCOUNT"}
        }

        Public Shared Function ReadMetadata(image As String) As String
            Dim inventory = ReadInventory(image)
            Dim result As New StringBuilder()
            result.AppendLine("Image count: " & inventory.Count)
            result.AppendLine("Values are image XML metadata, not mounted filesystem inventory.")
            For Each item In inventory
                result.AppendLine()
                result.AppendLine("Index: " & item.Index)
                For Each field In item.Values
                    result.AppendLine(field.Key & ": " & If(String.IsNullOrEmpty(field.Value), "(not recorded)", field.Value))
                Next
            Next
            Return result.ToString()
        End Function

        Public Shared Function ReadInventory(image As String) As IReadOnlyList(Of Wim360Index)
            SyncLock NativeGate
                Dim absolutePath = Path.GetFullPath(image)
                Using stream As New FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.Read)
                    Return ReadNative(absolutePath, ReadImageCount(stream))
                End Using
            End SyncLock
        End Function

        Friend Shared Function ReadImageCount(source As Stream) As Integer
            If source.Length < 48 Then Throw New InvalidDataException("Truncated WIM header.")
            source.Position = 0
            Using reader As New BinaryReader(source, Encoding.UTF8, True)
                If BitConverter.ToString(reader.ReadBytes(8)) <> "4D-53-57-49-4D-00-00-00" Then Throw New InvalidDataException("Unsupported WIM header.")
                Dim headerSize = reader.ReadUInt32()
                If headerSize < 48UI OrElse CLng(headerSize) > source.Length Then Throw New InvalidDataException("Invalid WIM header length.")
                source.Position = 40
                Dim part = reader.ReadUInt16()
                Dim parts = reader.ReadUInt16()
                If part <> 1US OrElse parts <> 1US Then Throw New InvalidDataException("Split WIM inspection is not implemented in this preview.")
                Dim count = reader.ReadUInt32()
                If count = 0UI OrElse count > 100000UI Then Throw New InvalidDataException("Unexpected WIM image count.")
                Return CInt(count)
            End Using
        End Function

        Private Shared Function ReadNative(image As String, count As Integer) As IReadOnlyList(Of Wim360Index)
            Dim dll = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "libwim-15.dll")
            If Not File.Exists(dll) Then Throw New FileNotFoundException("Architecture-specific wimlib DLL is not installed.", dll)
            Dim library = NativeLibrary.Load(dll)
            Try
                Dim init = Marshal.GetDelegateForFunctionPointer(Of GlobalInit)(NativeLibrary.GetExport(library, "wimlib_global_init"))
                Dim cleanup = Marshal.GetDelegateForFunctionPointer(Of GlobalCleanup)(NativeLibrary.GetExport(library, "wimlib_global_cleanup"))
                Dim openImage = Marshal.GetDelegateForFunctionPointer(Of OpenWim)(NativeLibrary.GetExport(library, "wimlib_open_wim"))
                Dim freeImage = Marshal.GetDelegateForFunctionPointer(Of FreeWim)(NativeLibrary.GetExport(library, "wimlib_free"))
                Dim getProperty = Marshal.GetDelegateForFunctionPointer(Of GetImageProperty)(NativeLibrary.GetExport(library, "wimlib_get_image_property"))
                Dim errorText = Marshal.GetDelegateForFunctionPointer(Of GetErrorString)(NativeLibrary.GetExport(library, "wimlib_get_error_string"))
                Dim rc = init(ReadOnlyInitFlags)
                If rc <> 0 Then Throw NativeFailure("initialization", rc, errorText)
                Try
                    Dim handle As IntPtr = IntPtr.Zero
                    rc = openImage(image, 0, handle)
                    If rc <> 0 Then Throw NativeFailure("open", rc, errorText)
                    If handle = IntPtr.Zero Then Throw New IOException("wimlib returned an empty handle.")
                    Try
                        Dim result As New List(Of Wim360Index)()
                        For index As Integer = 1 To count
                            Dim properties As New Dictionary(Of String, String)(StringComparer.Ordinal)
                            For field As Integer = 0 To Fields.GetLength(0) - 1
                                Dim value = ReadProperty(handle, index, Fields(field, 1), getProperty)
                                If Fields(field, 1) = "WINDOWS/ARCH" Then value = ArchitectureName(value)
                                properties.Add(Fields(field, 0), value)
                            Next
                            result.Add(New Wim360Index(index, properties))
                        Next
                        Return result.AsReadOnly()
                    Finally
                        freeImage(handle)
                    End Try
                Finally
                    cleanup()
                End Try
            Finally
                NativeLibrary.Free(library)
            End Try
        End Function

        Private Shared Function ReadProperty(handle As IntPtr, index As Integer, key As String, getter As GetImageProperty) As String
            Dim ptr = getter(handle, index, key)
            Return If(ptr = IntPtr.Zero, Nothing, Marshal.PtrToStringUni(ptr))
        End Function

        Private Shared Function NativeFailure(stage As String, code As Integer, getter As GetErrorString) As IOException
            Dim ptr = getter(code)
            Dim detail = If(ptr = IntPtr.Zero, "", Marshal.PtrToStringUni(ptr))
            Return New IOException("wimlib " & stage & " error " & code & ": " & detail)
        End Function

        Friend Shared Function ArchitectureName(value As String) As String
            Select Case value
                Case "0" : Return "x86"
                Case "5" : Return "ARM"
                Case "6" : Return "IA64"
                Case "9" : Return "x64"
                Case "12" : Return "ARM64"
                Case Else : Return value
            End Select
        End Function
    End Class
End Namespace
