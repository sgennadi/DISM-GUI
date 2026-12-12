Option Strict On
Imports System
Imports System.IO
Imports System.Reflection.PortableExecutable
Imports System.Security

Namespace IndependentDismGui
    ' A signed release can still contain an accidentally misbuilt executable.
    ' Check the native PE machine, optional header and EXE/DLL role on the
    ' same read-locked bytes which were verified against the signed ZIP.
    ' This is not a code signature, loader or runtime compatibility test.
    Friend NotInheritable Class IndependentUpdatePe
        Friend Shared Sub RequireNative(stream As Stream, architecture As String, dll As Boolean, label As String)
            Dim machine As Machine
            Dim magic As PEMagic
            Select Case architecture
                Case "x86"
                    machine = Machine.I386
                    magic = PEMagic.PE32
                Case "x64"
                    machine = Machine.Amd64
                    magic = PEMagic.PE32Plus
                Case "arm64"
                    machine = Machine.Arm64
                    magic = PEMagic.PE32Plus
                Case Else
                    Throw New SecurityException("Unsupported release architecture.")
            End Select
            If stream Is Nothing OrElse Not stream.CanRead OrElse Not stream.CanSeek OrElse stream.Length < 64 Then Throw New SecurityException("Invalid native PE: " & label)
            Try
                stream.Position = 0
                Using reader As New PEReader(stream, PEStreamOptions.LeaveOpen)
                    Dim headers = reader.PEHeaders
                    Dim optionalHeader = headers.PEHeader
                    Dim coff = headers.CoffHeader
                    If optionalHeader Is Nothing OrElse coff.Machine <> machine OrElse optionalHeader.Magic <> magic OrElse (coff.Characteristics And Characteristics.ExecutableImage) = 0 OrElse ((coff.Characteristics And Characteristics.Dll) <> 0) <> dll OrElse headers.CorHeader IsNot Nothing OrElse coff.NumberOfSections < 1 Then
                        Throw New SecurityException("Native PE architecture or EXE/DLL role mismatch: " & label)
                    End If
                    If Not dll AndAlso optionalHeader.AddressOfEntryPoint = 0 Then Throw New SecurityException("Native executable has no entry point: " & label)
                End Using
            Catch ex As BadImageFormatException
                Throw New SecurityException("Malformed native PE: " & label, ex)
            Catch ex As IOException
                Throw New SecurityException("Cannot inspect native PE: " & label, ex)
            Finally
                stream.Position = 0
            End Try
        End Sub
    End Class
End Namespace
