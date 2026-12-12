Option Strict On
Imports System
Imports System.IO
Imports System.Text
Imports System.Threading
Imports System.Collections.Generic
Imports System.Runtime.InteropServices

Namespace IndependentDismGui
    Friend NotInheritable Class WimLibBridge
        Private Const ReadOnlyInitFlags As Integer = &H12 ' No privileges; case-sensitive image paths.
        Private Shared ReadOnly NativeGate As New Object()
        Private Const ChildrenOnly As Integer = 2
        Private Const MaxDirectoryEntries As Integer = 10000
        Private Const MaxTreeEntries As Integer = 150000
        Private Const RecursiveChildren As Integer = 3
        Private Const PathDoesNotExist As Integer = 49

        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function DirectoryCallback(entry As IntPtr, context As IntPtr) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function IterateDirectory(handle As IntPtr, index As Integer, <MarshalAs(UnmanagedType.LPWStr)> directory As String, flags As Integer, callback As DirectoryCallback, context As IntPtr) As Integer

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
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function GetVersion() As UInteger
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function ReferenceResourceFiles(handle As IntPtr, paths As IntPtr, count As UInteger, refFlags As Integer, openFlags As Integer) As Integer

        Private Shared Sub AttachParts(archive As WimReadArchive, library As IntPtr, handle As IntPtr, errorText As GetErrorString, openFlags As Integer)
            If archive.Paths.Count = 1 Then Return
            Dim attach = Marshal.GetDelegateForFunctionPointer(Of ReferenceResourceFiles)(NativeLibrary.GetExport(library, "wimlib_reference_resource_files"))
            Dim number = archive.Paths.Count - 1
            Dim pointers(number - 1) As IntPtr
            Dim vector = Marshal.AllocHGlobal(number * IntPtr.Size)
            Try
                For i As Integer = 0 To number - 1
                    pointers(i) = Marshal.StringToHGlobalUni(archive.Paths(i + 1))
                    Marshal.WriteIntPtr(vector, i * IntPtr.Size, pointers(i))
                Next
                Dim rc = attach(handle, vector, CUInt(number), 0, openFlags)
                If rc <> 0 Then Throw NativeFailure("reference SWM parts", rc, errorText)
            Finally
                For Each ptr In pointers
                    If ptr <> IntPtr.Zero Then Marshal.FreeHGlobal(ptr)
                Next
                Marshal.FreeHGlobal(vector)
            End Try
        End Sub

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
            Return WithImage(Of IReadOnlyList(Of Wim360Index))(image, AddressOf InventoryFromHandle)
        End Function

        Private Shared Function InventoryFromHandle(library As IntPtr, handle As IntPtr, errorText As GetErrorString, count As Integer) As IReadOnlyList(Of Wim360Index)
            Dim getProperty = Marshal.GetDelegateForFunctionPointer(Of GetImageProperty)(NativeLibrary.GetExport(library, "wimlib_get_image_property"))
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
        End Function

        Public Shared Function ListDirectory(image As String, index As Integer, directory As String) As WimDirectoryListing
            Return WithImage(Of WimDirectoryListing)(image, Function(library, handle, errorText, count)
                If index < 1 OrElse index > count Then Throw New ArgumentOutOfRangeException(NameOf(index))
                Return ListFromHandle(library, handle, errorText, index, directory, ChildrenOnly, MaxDirectoryEntries, CancellationToken.None)
            End Function)
        End Function

        Friend Shared Sub ServeDirectorySession(image As String, index As Integer)
            If Not Console.IsInputRedirected OrElse Not Console.IsOutputRedirected Then Throw New InvalidOperationException("Directory worker requires redirected streams.")
            Console.OutputEncoding = New UTF8Encoding(False)
            WithImage(Of Integer)(image, Function(library, handle, errorText, count)
                If index < 1 OrElse index > count Then Throw New ArgumentOutOfRangeException(NameOf(index))
                Do
                    Dim line = Console.In.ReadLine()
                    If line Is Nothing Then Exit Do
                    Dim reply As WimDirectoryReply
                    Try
                        Dim target = WimDirectoryProtocol.DecodePath(line)
                        If target <> "\" Then
                            Dim item = ReadExactEntry(library, handle, errorText, index, target, CancellationToken.None)
                            If item Is Nothing OrElse Not item.IsDirectory OrElse item.IsReparsePoint Then Throw New IOException("Directory not found or not a regular directory.")
                        End If
                        reply = WimDirectoryReply.FromListing(ListFromHandle(library, handle, errorText, index, target, ChildrenOnly, MaxDirectoryEntries, CancellationToken.None))
                    Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is InvalidDataException OrElse TypeOf ex Is ArgumentException OrElse TypeOf ex Is FormatException
                        reply = New WimDirectoryReply() With {.ErrorMessage = ex.Message}
                    End Try
                    Console.Out.WriteLine(System.Text.Json.JsonSerializer.Serialize(reply))
                    Console.Out.Flush()
                Loop
                Return 0
            End Function)
        End Sub

        Public Shared Function CompareTrees(image As String, leftIndex As Integer, rightIndex As Integer, recursive As Boolean, cancellation As CancellationToken) As WimTreeComparisonResult
            Return WithImage(Of WimTreeComparisonResult)(image, Function(library, handle, errorText, count)
                If leftIndex < 1 OrElse leftIndex > count OrElse rightIndex < 1 OrElse rightIndex > count Then Throw New ArgumentOutOfRangeException("index")
                Dim flags = If(recursive, RecursiveChildren, ChildrenOnly)
                Dim limit = If(recursive, MaxTreeEntries, MaxDirectoryEntries)
                Dim left = ListFromHandle(library, handle, errorText, leftIndex, "\", flags, limit, cancellation)
                cancellation.ThrowIfCancellationRequested()
                Dim right = If(leftIndex = rightIndex, left, ListFromHandle(library, handle, errorText, rightIndex, "\", flags, limit, cancellation))
                Return WimTreeComparison.Compare(left, right, cancellation)
            End Function)
        End Function

        Public Shared Function ReadSelectedRows(image As String, leftIndex As Integer, rightIndex As Integer, paths As IReadOnlyList(Of String), cancellation As CancellationToken) As IReadOnlyDictionary(Of String, WimTreeRow)
            If paths Is Nothing OrElse paths.Count = 0 Then Throw New ArgumentException("No paths selected.")
            Dim unique As New HashSet(Of String)(StringComparer.Ordinal)
            For Each item In paths
                If String.IsNullOrEmpty(item) OrElse Not item.StartsWith("\", StringComparison.Ordinal) OrElse item.Length < 2 OrElse item.IndexOf(ChrW(0)) >= 0 OrElse Not unique.Add(item) Then Throw New InvalidDataException("Invalid or duplicate selected WIM path.")
            Next
            Return WithImage(Of IReadOnlyDictionary(Of String, WimTreeRow))(image, Function(library, handle, errorText, count)
                If leftIndex < 1 OrElse leftIndex > count OrElse rightIndex < 1 OrElse rightIndex > count Then Throw New ArgumentOutOfRangeException("index")
                ' Group exact lookups by index, avoiding repeated selection of
                ' image metadata and enumeration of unrelated directory entries.
                Dim left As New Dictionary(Of String, WimDirectoryEntry)(StringComparer.Ordinal)
                Dim right As New Dictionary(Of String, WimDirectoryEntry)(StringComparer.Ordinal)
                For Each item In paths
                    cancellation.ThrowIfCancellationRequested()
                    left.Add(item, ReadExactEntry(library, handle, errorText, leftIndex, item, cancellation))
                Next
                If rightIndex = leftIndex Then
                    right = left
                Else
                    For Each item In paths
                        cancellation.ThrowIfCancellationRequested()
                        right.Add(item, ReadExactEntry(library, handle, errorText, rightIndex, item, cancellation))
                    Next
                End If
                Dim result As New Dictionary(Of String, WimTreeRow)(StringComparer.Ordinal)
                For Each item In paths
                    cancellation.ThrowIfCancellationRequested()
                    If left(item) IsNot Nothing OrElse right(item) IsNot Nothing Then result.Add(item, New WimTreeRow(item, left(item), right(item), False, False))
                Next
                Return New System.Collections.ObjectModel.ReadOnlyDictionary(Of String, WimTreeRow)(result)
            End Function)
        End Function

        Private Shared Function ReadExactEntry(library As IntPtr, handle As IntPtr, errorText As GetErrorString, index As Integer, item As String, cancellation As CancellationToken) As WimDirectoryEntry
            ' With flags=0 the public iterator visits the specified entry only.
            Dim listing = ListFromHandle(library, handle, errorText, index, item, 0, 1, cancellation, True)
            If listing.Entries.Count = 0 AndAlso Not listing.Truncated Then Return Nothing
            If listing.Truncated OrElse listing.Entries.Count <> 1 OrElse Not String.Equals(listing.Entries(0).FullPath, item, StringComparison.Ordinal) Then Throw New InvalidDataException("Exact WIM path lookup returned an unexpected entry: " & item)
            Return listing.Entries(0)
        End Function

        Private Shared Function ListFromHandle(library As IntPtr, handle As IntPtr, errorText As GetErrorString, index As Integer, directory As String, flags As Integer, limit As Integer, cancellation As CancellationToken, Optional allowMissing As Boolean = False) As WimDirectoryListing
            cancellation.ThrowIfCancellationRequested()
            Dim iterate = Marshal.GetDelegateForFunctionPointer(Of IterateDirectory)(NativeLibrary.GetExport(library, "wimlib_iterate_dir_tree"))
            Dim entries As New List(Of WimDirectoryEntry)()
            Dim streamAbi = SupportsStreamAbi(library)
            Dim truncated As Boolean = False
            Dim callbackError As Exception = Nothing
            Dim callback As DirectoryCallback =
                Function(entry As IntPtr, context As IntPtr) As Integer
                    Try
                        If cancellation.IsCancellationRequested Then Return 1
                        If entries.Count >= limit Then
                            truncated = True
                            Return 1
                        End If
                        If entry = IntPtr.Zero Then Throw New InvalidDataException("Empty directory entry.")
                        ' The public wimlib ABI starts with six pointer-sized fields,
                        ' followed by uint32 attributes and uint32 reparse_tag.
                        Dim filename = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry))
                        Dim fullPath = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry, 2 * IntPtr.Size))
                        Dim attributes = Marshal.ReadInt32(entry, 6 * IntPtr.Size)
                        Dim reparseTag = Marshal.ReadInt32(entry, 6 * IntPtr.Size + 4)
                        If String.IsNullOrEmpty(filename) OrElse String.IsNullOrEmpty(fullPath) Then Throw New InvalidDataException("Invalid directory entry.")
                        Dim size As Long? = Nothing
                        Dim sha1 As String = Nothing
                        Dim namedStreams As Integer? = Nothing
                        If streamAbi AndAlso (attributes And (&H10 Or &H400 Or &H4000)) = 0 Then
                            ReadDefaultStream(entry, size, sha1, namedStreams)
                        End If
                        entries.Add(New WimDirectoryEntry(filename, fullPath, (attributes And &H10) <> 0, (attributes And &H400) <> 0, attributes, reparseTag, size, sha1, namedStreams))
                        Return 0
                    Catch ex As Exception
                        callbackError = ex
                        Return 1
                    End Try
                End Function
            Dim rc = iterate(handle, index, directory, flags, callback, IntPtr.Zero)
            GC.KeepAlive(callback)
            cancellation.ThrowIfCancellationRequested()
            If callbackError IsNot Nothing Then Throw New IOException("Failed to read directory metadata.", callbackError)
            If allowMissing AndAlso rc = PathDoesNotExist AndAlso entries.Count = 0 AndAlso Not truncated Then Return New WimDirectoryListing(entries.AsReadOnly(), False)
            If rc <> 0 AndAlso Not truncated Then Throw NativeFailure("directory listing", rc, errorText)
            If flags = ChildrenOnly Then
                entries.Sort(Function(a, b)
                                 Dim order = b.IsDirectory.CompareTo(a.IsDirectory)
                                 Return If(order <> 0, order, StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name))
                             End Function)
            End If
            Return New WimDirectoryListing(entries.AsReadOnly(), truncated)
        End Function

        ' Read-only startup probe: exercise the same initialization and
        ' reviewed ABI gate as the archive worker, without opening an image.
        Friend Shared Sub CheckRuntime()
            SyncLock NativeGate
                Dim dll = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "libwim-15.dll")
                If Not File.Exists(dll) Then Throw New FileNotFoundException("Architecture-specific wimlib DLL is not installed.", dll)
                Dim library = NativeLibrary.Load(dll)
                Try
                    If Not SupportsStreamAbi(library) Then Throw New NotSupportedException("Unsupported wimlib stream ABI.")
                    For Each name In New String() {"wimlib_open_wim", "wimlib_free", "wimlib_get_image_property", "wimlib_iterate_dir_tree", "wimlib_extract_paths", "wimlib_verify_wim", "wimlib_open_wim_with_progress", "wimlib_reference_resource_files"}
                        NativeLibrary.GetExport(library, name)
                    Next
                    Dim init = Marshal.GetDelegateForFunctionPointer(Of GlobalInit)(NativeLibrary.GetExport(library, "wimlib_global_init"))
                    Dim cleanup = Marshal.GetDelegateForFunctionPointer(Of GlobalCleanup)(NativeLibrary.GetExport(library, "wimlib_global_cleanup"))
                    Dim errorText = Marshal.GetDelegateForFunctionPointer(Of GetErrorString)(NativeLibrary.GetExport(library, "wimlib_get_error_string"))
                    Dim rc = init(ReadOnlyInitFlags)
                    If rc <> 0 Then Throw NativeFailure("startup initialization", rc, errorText)
                    cleanup()
                Finally
                    NativeLibrary.Free(library)
                End Try
            End SyncLock
        End Sub

        Private Shared Function SupportsStreamAbi(library As IntPtr) As Boolean
            Dim address As IntPtr
            If Not NativeLibrary.TryGetExport(library, "wimlib_get_version", address) Then Return False
            Dim version = Marshal.GetDelegateForFunctionPointer(Of GetVersion)(address)()
            ' Restrict access to the public layouts reviewed against these headers.
            Return version = &H103804UI OrElse version = &H103805UI
        End Function

        Private Shared Sub ReadDefaultStream(entry As IntPtr, ByRef size As Long?, ByRef sha1 As String, ByRef namedStreams As Integer?)
            ' Windows wimlib 1.14.4/1.14.5 public ABI; runtime tests still required.
            Dim count = Marshal.ReadInt32(entry, 6 * IntPtr.Size + 12)
            If count < 0 OrElse count > 65535 Then Return
            namedStreams = count
            Dim stream = IntPtr.Add(entry, If(IntPtr.Size = 8, 248, 200))
            If Marshal.ReadIntPtr(stream) <> IntPtr.Zero Then Return
            Dim resource = IntPtr.Add(stream, 8)
            Dim flags = Marshal.ReadInt32(resource, 52)
            If (flags And &H10) <> 0 Then Return
            Dim length = Marshal.ReadInt64(resource)
            If length < 0 Then Return
            Dim hash(19) As Byte
            Marshal.Copy(IntPtr.Add(resource, 24), hash, 0, hash.Length)
            Dim nonzero As Boolean = False
            For Each octet In hash
                If octet <> 0 Then
                    nonzero = True
                    Exit For
                End If
            Next
            If Not nonzero AndAlso length <> 0 Then Return
            size = length
            sha1 = If(nonzero, Convert.ToHexString(hash), "EMPTY")
        End Sub

        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function ProgressCallback(message As Integer, info As IntPtr, context As IntPtr) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function OpenWithProgress(<MarshalAs(UnmanagedType.LPWStr)> image As String, flags As Integer, ByRef handle As IntPtr, callback As ProgressCallback, context As IntPtr) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function VerifyWim(handle As IntPtr, flags As Integer) As Integer

        Public Shared Function VerifyIntegrity(image As String, cancellation As CancellationToken) As Integer
            SyncLock NativeGate
                cancellation.ThrowIfCancellationRequested()
                Dim absolutePath = Path.GetFullPath(image)
                Using source As New WimReadArchive(absolutePath)
                    Dim count = source.ImageCount
                    Dim dll = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "libwim-15.dll")
                    If Not File.Exists(dll) Then Throw New FileNotFoundException("Architecture-specific wimlib DLL is not installed.", dll)
                    Dim library = NativeLibrary.Load(dll)
                    Try
                        Dim init = Marshal.GetDelegateForFunctionPointer(Of GlobalInit)(NativeLibrary.GetExport(library, "wimlib_global_init"))
                        Dim cleanup = Marshal.GetDelegateForFunctionPointer(Of GlobalCleanup)(NativeLibrary.GetExport(library, "wimlib_global_cleanup"))
                        Dim open = Marshal.GetDelegateForFunctionPointer(Of OpenWithProgress)(NativeLibrary.GetExport(library, "wimlib_open_wim_with_progress"))
                        Dim free = Marshal.GetDelegateForFunctionPointer(Of FreeWim)(NativeLibrary.GetExport(library, "wimlib_free"))
                        Dim verify = Marshal.GetDelegateForFunctionPointer(Of VerifyWim)(NativeLibrary.GetExport(library, "wimlib_verify_wim"))
                        Dim errorText = Marshal.GetDelegateForFunctionPointer(Of GetErrorString)(NativeLibrary.GetExport(library, "wimlib_get_error_string"))
                        Dim callback As ProgressCallback = Function(message, info, context) If(cancellation.IsCancellationRequested, 1, 0)
                        Dim rc = init(ReadOnlyInitFlags)
                        If rc <> 0 Then Throw NativeFailure("initialization", rc, errorText)
                        Try
                            Dim handle As IntPtr = IntPtr.Zero
                            ' Check the optional integrity table of the first part.
                            rc = open(absolutePath, 1, handle, callback, IntPtr.Zero)
                            If rc <> 0 Then
                                cancellation.ThrowIfCancellationRequested()
                                Throw NativeFailure("integrity table/open", rc, errorText)
                            End If
                            If handle = IntPtr.Zero Then Throw New IOException("wimlib returned an empty handle.")
                            Try
                                cancellation.ThrowIfCancellationRequested()
                                AttachParts(source, library, handle, errorText, 1)
                                cancellation.ThrowIfCancellationRequested()
                                rc = verify(handle, 0)
                                cancellation.ThrowIfCancellationRequested()
                                If rc <> 0 Then Throw NativeFailure("resource verification", rc, errorText)
                                Return count
                            Finally
                                free(handle)
                                GC.KeepAlive(callback)
                            End Try
                        Finally
                            cleanup()
                        End Try
                    Finally
                        NativeLibrary.Free(library)
                    End Try
                End Using
            End SyncLock
        End Function

        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function ExtractPaths(handle As IntPtr, index As Integer, <MarshalAs(UnmanagedType.LPWStr)> target As String, paths As IntPtr, count As UIntPtr, flags As Integer) As Integer
        <UnmanagedFunctionPointer(CallingConvention.Cdecl)>
        Private Delegate Function SetCrtMode(fd As Integer, mode As Integer) As Integer

        Private Shared Sub EnableBinaryStdout()
            ' The Windows distributions use either MSVCRT or UCRT.
            ' This runs only in the dedicated, redirected worker process.
            Dim enabled As Boolean = False
            For Each name As String In New String() {"msvcrt.dll", "ucrtbase.dll"}
                Dim runtime As IntPtr
                If Not NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, name), runtime) Then Continue For
                Try
                    Dim address As IntPtr
                    If NativeLibrary.TryGetExport(runtime, "_setmode", address) Then
                        Dim setter = Marshal.GetDelegateForFunctionPointer(Of SetCrtMode)(address)
                        If setter(1, &H8000) <> -1 Then enabled = True
                    End If
                Finally
                    NativeLibrary.Free(runtime)
                End Try
            Next
            If Not enabled Then Throw New IOException("Could not configure binary stdout in the native worker.")
        End Sub

        Friend Shared Sub StreamDefaultFile(image As String, index As Integer, imagePath As String)
            StreamDefaultFiles(image, New WimStreamPath() {New WimStreamPath(index, imagePath)})
        End Sub

        Friend Shared Sub StreamDefaultFiles(image As String, requests As IReadOnlyList(Of WimStreamPath))
            If Not Console.IsOutputRedirected Then Throw New InvalidOperationException("Native file worker requires redirected stdout.")
            If requests Is Nothing OrElse requests.Count < 1 OrElse requests.Count > WimNativeStreamWorker.MaxRequests Then Throw New ArgumentException("Invalid stream request count.")
            For Each request In requests
                If request Is Nothing OrElse String.IsNullOrEmpty(request.ImagePath) OrElse Not request.ImagePath.StartsWith("\", StringComparison.Ordinal) OrElse request.ImagePath.Length < 2 OrElse request.ImagePath.IndexOf(ChrW(0)) >= 0 Then Throw New InvalidDataException("Invalid absolute image path.")
            Next
            WithImage(Of Integer)(image, Function(library, handle, errorText, count)
                For Each request In requests
                    If request.ImageIndex < 1 OrElse request.ImageIndex > count Then Throw New ArgumentOutOfRangeException("index")
                Next
                EnableBinaryStdout()
                Dim extract = Marshal.GetDelegateForFunctionPointer(Of ExtractPaths)(NativeLibrary.GetExport(library, "wimlib_extract_paths"))
                Dim pathArray = Marshal.AllocHGlobal(IntPtr.Size)
                Try
                    ' Keep the WIM handle and DLL alive for the entire request list.
                    ' Output is concatenated raw streams; the parent verifies each
                    ' known length/hash and the final EOF and exit code.
                    For Each request In requests
                        Dim nativePath = Marshal.StringToHGlobalUni(request.ImagePath)
                        Try
                            Marshal.WriteIntPtr(pathArray, nativePath)
                            Dim rc = extract(handle, request.ImageIndex, ".", pathArray, New UIntPtr(1UI), &H400)
                            If rc <> 0 Then Throw NativeFailure("stream extraction", rc, errorText)
                        Finally
                            Marshal.FreeHGlobal(nativePath)
                        End Try
                    Next
                    Return 0
                Finally
                    Marshal.FreeHGlobal(pathArray)
                End Try
            End Function)
        End Sub

        Private Shared Function WithImage(Of T)(image As String, operation As Func(Of IntPtr, IntPtr, GetErrorString, Integer, T)) As T
            SyncLock NativeGate
                Dim absolutePath = Path.GetFullPath(image)
                Using archive As New WimReadArchive(absolutePath)
                    Return ReadNative(archive, operation)
                End Using
            End SyncLock
        End Function

        Friend Shared Function ReadImageCount(source As Stream) As Integer
            Dim header = WimReadArchive.ReadHeader(source)
            If header.PartNumber <> 1 OrElse header.TotalParts <> 1 Then Throw New InvalidDataException("Use the complete SWM archive scope for split images.")
            Return WimReadArchive.ValidateImageCount(header.ImageCount)
        End Function

        Private Shared Function ReadNative(Of T)(archive As WimReadArchive, operation As Func(Of IntPtr, IntPtr, GetErrorString, Integer, T)) As T
            Dim dll = Path.Combine(AppContext.BaseDirectory, "native", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "libwim-15.dll")
            If Not File.Exists(dll) Then Throw New FileNotFoundException("Architecture-specific wimlib DLL is not installed.", dll)
            Dim library = NativeLibrary.Load(dll)
            Try
                Dim init = Marshal.GetDelegateForFunctionPointer(Of GlobalInit)(NativeLibrary.GetExport(library, "wimlib_global_init"))
                Dim cleanup = Marshal.GetDelegateForFunctionPointer(Of GlobalCleanup)(NativeLibrary.GetExport(library, "wimlib_global_cleanup"))
                Dim openImage = Marshal.GetDelegateForFunctionPointer(Of OpenWim)(NativeLibrary.GetExport(library, "wimlib_open_wim"))
                Dim freeImage = Marshal.GetDelegateForFunctionPointer(Of FreeWim)(NativeLibrary.GetExport(library, "wimlib_free"))
                Dim errorText = Marshal.GetDelegateForFunctionPointer(Of GetErrorString)(NativeLibrary.GetExport(library, "wimlib_get_error_string"))
                Dim rc = init(ReadOnlyInitFlags)
                If rc <> 0 Then Throw NativeFailure("initialization", rc, errorText)
                Try
                    Dim handle As IntPtr = IntPtr.Zero
                    rc = openImage(archive.Paths(0), 0, handle)
                    If rc <> 0 Then Throw NativeFailure("open", rc, errorText)
                    If handle = IntPtr.Zero Then Throw New IOException("wimlib returned an empty handle.")
                    Try
                        AttachParts(archive, library, handle, errorText, 0)
                        Return operation(library, handle, errorText, archive.ImageCount)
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
