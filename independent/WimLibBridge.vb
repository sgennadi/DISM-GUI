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
                    Dim firstName = name(handle, 1)
                    Dim firstDescription = description(handle, 1)
                    Return "Image 1: " & If(firstName = IntPtr.Zero, "(unnamed or absent)", Marshal.PtrToStringUni(firstName)) & Environment.NewLine & "Description: " & If(firstDescription = IntPtr.Zero, "", Marshal.PtrToStringUni(firstDescription))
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
