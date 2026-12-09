Imports System
Imports System.IO
Imports System.Runtime.InteropServices

Namespace IndependentDismGui
    Friend NotInheritable Class WimLibBridge
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function OpenWim(<MarshalAs(UnmanagedType.LPWStr)> path As String, flags As Integer, ByRef handle As IntPtr) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Sub FreeWim(handle As IntPtr)
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function GetXml(handle As IntPtr, ByRef buffer As IntPtr, ByRef size As UIntPtr) As Integer

        Public Shared Function ReadMetadata(image As String) As String
            Dim dll = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "libwim-15.dll")
            If Not File.Exists(dll) Then Throw New FileNotFoundException("Architecture-specific wimlib DLL is not installed.", dll)
            Dim library = NativeLibrary.Load(dll)
            Try
                Dim open = Marshal.GetDelegateForFunctionPointer(Of OpenWim)(NativeLibrary.GetExport(library, "wimlib_open_wim"))
                Dim free = Marshal.GetDelegateForFunctionPointer(Of FreeWim)(NativeLibrary.GetExport(library, "wimlib_free"))
                Dim xml = Marshal.GetDelegateForFunctionPointer(Of GetXml)(NativeLibrary.GetExport(library, "wimlib_get_xml_data"))
                Dim handle As IntPtr = IntPtr.Zero
                Dim rc = open(image, 0, handle)
                If rc <> 0 Then Throw New IOException("wimlib open error: " & rc)
                Try
                    Dim buffer As IntPtr = IntPtr.Zero
                    Dim size As UIntPtr
                    rc = xml(handle, buffer, size)
                    If rc <> 0 Then Throw New IOException("wimlib XML error: " & rc)
                    If size.ToUInt64() > 67108864UL OrElse size.ToUInt64() Mod 2UL <> 0UL Then Throw New IOException("Unexpected XML size.")
                    If buffer = IntPtr.Zero Then Throw New IOException("Missing XML buffer.")
                    Return Marshal.PtrToStringUni(buffer, CInt(size.ToUInt64() \ 2UL)).Trim(ChrW(&HFEFF), ChrW(0))
                Finally
                    free(handle)
                End Try
            Finally
                NativeLibrary.Free(library)
            End Try
        End Function
    End Class
End Namespace
