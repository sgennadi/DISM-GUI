Imports System
Imports System.IO
Imports System.Text
Imports System.Runtime.InteropServices

Namespace IndependentDismGui
    Friend NotInheritable Class WimLibBridge
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function OpenWim(<MarshalAs(UnmanagedType.LPWStr)> path As String, flags As Integer, ByRef handle As IntPtr) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Sub FreeWim(handle As IntPtr)
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function ImageName(handle As IntPtr, index As Integer) As IntPtr
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function ImageDescription(handle As IntPtr, index As Integer) As IntPtr
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function GlobalInit(flags As Integer) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Sub GlobalCleanup()

        Public Shared Function ReadMetadata(image As String) As String
            Dim dll = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "libwim-15.dll")
            If Not File.Exists(dll) Then Throw New FileNotFoundException("Architecture-specific wimlib DLL is not installed.", dll)
            Dim library = NativeLibrary.Load(dll)
            Try
                Dim init = Marshal.GetDelegateForFunctionPointer(Of GlobalInit)(NativeLibrary.GetExport(library, "wimlib_global_init"))
                Dim cleanup = Marshal.GetDelegateForFunctionPointer(Of GlobalCleanup)(NativeLibrary.GetExport(library, "wimlib_global_cleanup"))
                Dim open = Marshal.GetDelegateForFunctionPointer(Of OpenWim)(NativeLibrary.GetExport(library, "wimlib_open_wim"))
                Dim free = Marshal.GetDelegateForFunctionPointer(Of FreeWim)(NativeLibrary.GetExport(library, "wimlib_free"))
                Dim name = Marshal.GetDelegateForFunctionPointer(Of ImageName)(NativeLibrary.GetExport(library, "wimlib_get_image_name"))
                Dim initResult = init(0)
                If initResult <> 0 Then Throw New IOException("wimlib initialization error: " & initResult)
                Try
                Dim description = Marshal.GetDelegateForFunctionPointer(Of ImageDescription)(NativeLibrary.GetExport(library, "wimlib_get_image_description"))
                Dim handle As IntPtr = IntPtr.Zero
                Dim rc = open(image, 0, handle)
                If rc <> 0 Then Throw New IOException("wimlib open error: " & rc)
                Try
                    Dim count As UInteger
                    Using stream As New FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read)
                        Using reader As New BinaryReader(stream)
                            Dim magic = reader.ReadBytes(8)
                            If BitConverter.ToString(magic) <> "4D-53-57-49-4D-00-00-00" Then Throw New InvalidDataException("Unsupported WIM header.")
                            stream.Position = 44
                            count = reader.ReadUInt32()
                        End Using
                    End Using
                    If count = 0 OrElse count > 100000UI Then Throw New InvalidDataException("Unexpected WIM image count.")
                    Dim result As New StringBuilder()
                    For index As Integer = 1 To CInt(count)
                        Dim imageName = name(handle, index)
                        Dim imageDescription = description(handle, index)
                        result.AppendLine("Image " & index & ": " & If(imageName = IntPtr.Zero, "(unnamed)", Marshal.PtrToStringUni(imageName)))
                        result.AppendLine("Description: " & If(imageDescription = IntPtr.Zero, "", Marshal.PtrToStringUni(imageDescription)))
                    Next
                    Return result.ToString()
                Finally
                    free(handle)
                End Try
                Finally
                    cleanup()
                End Try
            Finally
                NativeLibrary.Free(library)
            End Try
        End Function
    End Class
End Namespace
