Option Strict On
Imports System
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Text

Namespace IndependentDismGui
    Partial Friend NotInheritable Class DismNativeInventory
        Private Const WorkerArgument As String = "--internal-dism-inventory"
        Private Const MaxCount As UInteger = 100000UI

        ' DISM API structures use byte packing, including on 64-bit hosts.
        <StructLayout(LayoutKind.Sequential, Pack:=1)>
        Private Structure MountedInfo
            Public MountPath As IntPtr
            Public ImageFilePath As IntPtr
            Public ImageIndex As UInteger
            Public MountMode As Integer
            Public MountStatus As Integer
        End Structure

        <StructLayout(LayoutKind.Sequential, Pack:=1)>
        Private Structure ImageInfo
            Public ImageType As Integer
            Public ImageIndex As UInteger
            Public ImageName As IntPtr
            Public ImageDescription As IntPtr
            Public ImageSize As ULong
            Public Architecture As UInteger
            Public ProductName As IntPtr
            Public EditionId As IntPtr
            Public InstallationType As IntPtr
            Public Hal As IntPtr
            Public ProductType As IntPtr
            Public ProductSuite As IntPtr
            Public MajorVersion As UInteger
            Public MinorVersion As UInteger
            Public Build As UInteger
            Public SpBuild As UInteger
            Public SpLevel As UInteger
            Public Bootable As Integer
            Public SystemRoot As IntPtr
            Public Language As IntPtr
            Public LanguageCount As UInteger
            Public DefaultLanguageIndex As UInteger
            Public CustomizedInfo As IntPtr
        End Structure

        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismInitialize(level As Integer, logPath As String, scratchPath As String) As Integer
        End Function
        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismShutdown() As Integer
        End Function
        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismGetMountedImageInfo(ByRef data As IntPtr, ByRef count As UInteger) As Integer
        End Function
        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismGetImageInfo(image As String, ByRef data As IntPtr, ByRef count As UInteger) As Integer
        End Function
        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismGetLastErrorMessage(ByRef message As IntPtr) As Integer
        End Function
        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismDelete(data As IntPtr) As Integer
        End Function

        Private Shared Function Value(pointer As IntPtr) As String
            Return If(pointer = IntPtr.Zero, "", Marshal.PtrToStringUni(pointer))
        End Function

        Private Shared Sub Check(hr As Integer, operation As String, Optional details As Boolean = True)
            If hr >= 0 Then Return
            Dim message As String = ""
            If details Then
                Dim pointer As IntPtr
                Try
                    If DismGetLastErrorMessage(pointer) = 0 AndAlso pointer <> IntPtr.Zero Then message = Value(Marshal.ReadIntPtr(pointer))
                Finally
                    If pointer <> IntPtr.Zero Then DismDelete(pointer)
                End Try
            End If
            Throw New InvalidOperationException(operation & " failed (0x" & hr.ToString("X8", CultureInfo.InvariantCulture) & "): " & message)
        End Sub

        Private Shared Sub ValidateArray(data As IntPtr, count As UInteger)
            If count > MaxCount OrElse (count > 0UI AndAlso data = IntPtr.Zero) Then Throw New InvalidDataException("Invalid DISM result array.")
        End Sub

        Private Shared Function MountModeText(mode As Integer) As String
            Select Case mode
                Case 0 : Return "Read/write"
                Case 1 : Return "Read-only"
                Case Else : Return "Unknown (" & mode & ")"
            End Select
        End Function

        Private Shared Function MountStatusText(status As Integer) As String
            Select Case status
                Case 0 : Return "OK"
                Case 1 : Return "Needs remount"
                Case 2 : Return "Invalid"
                Case Else : Return "Unknown (" & status & ")"
            End Select
        End Function

        Private Shared Function MountedReport() As String
            Dim data As IntPtr
            Dim count As UInteger
            Try
                Check(DismGetMountedImageInfo(data, count), "DismGetMountedImageInfo")
                ValidateArray(data, count)
                Dim result As New StringBuilder()
                result.AppendLine("Mounted image count: " & count)
                For i As Integer = 0 To CInt(count) - 1
                    Dim item = Marshal.PtrToStructure(Of MountedInfo)(IntPtr.Add(data, i * Marshal.SizeOf(Of MountedInfo)()))
                    result.AppendLine()
                    result.AppendLine("Mount path: " & Value(item.MountPath))
                    result.AppendLine("Image file: " & Value(item.ImageFilePath))
                    result.AppendLine("Image index: " & item.ImageIndex)
                    result.AppendLine("Mode: " & MountModeText(item.MountMode))
                    result.AppendLine("Status: " & MountStatusText(item.MountStatus))
                Next
                Return result.ToString()
            Finally
                If data <> IntPtr.Zero Then DismDelete(data)
            End Try
        End Function

        Private Shared Function ImageReport(image As String) As String
            Dim data As IntPtr
            Dim count As UInteger
            Try
                Check(DismGetImageInfo(image, data, count), "DismGetImageInfo")
                ValidateArray(data, count)
                Dim result As New StringBuilder()
                result.AppendLine("Image count: " & count)
                For i As Integer = 0 To CInt(count) - 1
                    Dim item = Marshal.PtrToStructure(Of ImageInfo)(IntPtr.Add(data, i * Marshal.SizeOf(Of ImageInfo)()))
                    result.AppendLine()
                    result.AppendLine("Index: " & item.ImageIndex)
                    result.AppendLine("Name: " & Value(item.ImageName))
                    result.AppendLine("Description: " & Value(item.ImageDescription))
                    result.AppendLine("Size in bytes: " & item.ImageSize)
                    result.AppendLine("Architecture code: " & item.Architecture)
                    result.AppendLine("Product: " & Value(item.ProductName))
                    result.AppendLine("Edition: " & Value(item.EditionId))
                    result.AppendLine("Installation type: " & Value(item.InstallationType))
                    result.AppendLine("Version: " & item.MajorVersion & "." & item.MinorVersion & "." & item.Build)
                    result.AppendLine("System root: " & Value(item.SystemRoot))
                Next
                Return result.ToString()
            Finally
                If data <> IntPtr.Zero Then DismDelete(data)
            End Try
        End Function

        Friend Shared Function TryRun(args As String()) As Boolean
            If args.Length = 0 OrElse args(0) <> WorkerArgument Then Return False
            Environment.ExitCode = 1
            Try
                If Not Console.IsOutputRedirected Then Throw New InvalidOperationException("DISM worker requires redirected output.")
                Console.OutputEncoding = New UTF8Encoding(False)
                If Not ((args.Length = 2 AndAlso args(1) = "mounts") OrElse (args.Length = 3 AndAlso args(1) = "image")) Then Throw New ArgumentException("Invalid DISM inventory request.")
                Check(DismInitialize(1, Nothing, Nothing), "DismInitialize", False)
                Dim report As String
                Try
                    report = If(args(1) = "mounts", MountedReport(), ImageReport(Path.GetFullPath(args(2))))
                Finally
                    Check(DismShutdown(), "DismShutdown", False)
                End Try
                Console.Out.WriteLine(report)
                Console.Out.Flush()
                Environment.ExitCode = 0
            Catch ex As Exception
                Console.Error.WriteLine(ex.Message)
            End Try
            Return True
        End Function

        Public Shared Function ReadMounts() As String
            Return Query("mounts", Nothing)
        End Function

        Public Shared Function ReadImage(image As String) As String
            Return Query("image", Path.GetFullPath(image))
        End Function

        Private Shared Function Query(kind As String, image As String) As String
            Dim executable = Environment.ProcessPath
            If String.IsNullOrEmpty(executable) OrElse Not File.Exists(executable) OrElse String.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase) Then Throw New InvalidOperationException("Run the published application executable to query DISM API.")
            Dim info As New ProcessStartInfo() With {.FileName = executable, .UseShellExecute = False, .CreateNoWindow = True, .RedirectStandardOutput = True, .RedirectStandardError = True, .StandardOutputEncoding = New UTF8Encoding(False)}
            info.ArgumentList.Add(WorkerArgument)
            info.ArgumentList.Add(kind)
            If image IsNot Nothing Then info.ArgumentList.Add(image)
            Using child As New Process() With {.StartInfo = info}
                If Not child.Start() Then Throw New IOException("Cannot start the DISM inventory worker.")
                Try
                    Dim output = child.StandardOutput.ReadToEndAsync()
                    Dim errors = child.StandardError.ReadToEndAsync()
                    If Not child.WaitForExit(120000) Then Throw New TimeoutException("DISM API inventory exceeded 120 seconds.")
                    Dim report = output.GetAwaiter().GetResult()
                    Dim detail = errors.GetAwaiter().GetResult()
                    If child.ExitCode <> 0 Then Throw New IOException("DISM API worker failed: " & detail)
                    If String.IsNullOrWhiteSpace(report) Then Throw New InvalidDataException("Empty DISM API response.")
                    Return report
                Finally
                    If Not child.HasExited Then
                        child.Kill(True)
                        child.WaitForExit()
                    End If
                End Try
            End Using
        End Function
    End Class
End Namespace
