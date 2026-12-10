Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Runtime.InteropServices

Namespace IndependentDismGui
    Friend NotInheritable Class DismDriverRecord
        Public ReadOnly Property PublishedName As String
        Public ReadOnly Property OriginalFile As String
        Public ReadOnly Property Provider As String
        Public ReadOnly Property ClassName As String
        Public ReadOnly Property Version As String
        Public ReadOnly Property DriverDate As String
        Public ReadOnly Property InBox As Boolean
        Public ReadOnly Property BootCritical As Boolean
        Public ReadOnly Property SignatureCode As Integer
        Public ReadOnly Property Catalog As String

        Public Sub New(published As String, original As String, providerName As String, driverClass As String, driverVersion As String, buildDate As String, inbox As Boolean, critical As Boolean, signature As Integer, catalogFile As String)
            PublishedName = published
            OriginalFile = original
            Provider = providerName
            ClassName = driverClass
            Version = driverVersion
            DriverDate = buildDate
            Me.InBox = inbox
            BootCritical = critical
            SignatureCode = signature
            Catalog = catalogFile
        End Sub

        Public Function Matches(query As String, includeInbox As Boolean) As Boolean
            If InBox AndAlso Not includeInbox Then Return False
            If String.IsNullOrWhiteSpace(query) Then Return True
            For Each field In New String() {PublishedName, OriginalFile, Provider, ClassName, Version, DriverDate, Catalog}
                If field IsNot Nothing AndAlso field.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) Then Return True
            Next
            Return False
        End Function
    End Class

    Partial Friend NotInheritable Class DismNativeInventory
        <StructLayout(LayoutKind.Sequential, Pack:=1)>
        Private Structure NativeSystemTime
            Public Year As UShort
            Public Month As UShort
            Public DayOfWeek As UShort
            Public Day As UShort
            Public Hour As UShort
            Public Minute As UShort
            Public Second As UShort
            Public Milliseconds As UShort
        End Structure

        <StructLayout(LayoutKind.Sequential, Pack:=1)>
        Private Structure NativeDriverPackage
            Public PublishedName As IntPtr
            Public OriginalFileName As IntPtr
            Public InBox As Integer
            Public CatalogFile As IntPtr
            Public ClassName As IntPtr
            Public ClassGuid As IntPtr
            Public ClassDescription As IntPtr
            Public BootCritical As Integer
            Public DriverSignature As Integer
            Public ProviderName As IntPtr
            Public BuildDate As NativeSystemTime
            Public MajorVersion As UInteger
            Public MinorVersion As UInteger
            Public Build As UInteger
            Public Revision As UInteger
        End Structure

        <DllImport("DismApi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismGetDrivers(session As UInteger, allDrivers As Integer, ByRef data As IntPtr, ByRef count As UInteger) As Integer
        End Function

        Private Shared Function FormatDriverDate(value As NativeSystemTime) As String
            Try
                Return New DateTime(CInt(value.Year), CInt(value.Month), CInt(value.Day)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            Catch ex As ArgumentOutOfRangeException
                Return ""
            End Try
        End Function

        Private Shared Function ReadDriverSession(imageRoot As String) As IReadOnlyList(Of DismDriverRecord)
            Dim session As UInteger
            Check(DismOpenSession(imageRoot, Nothing, Nothing, session), "DismOpenSession (driver inventory)")
            Dim completed As Boolean = False
            Try
                Dim data As IntPtr
                Dim count As UInteger
                Try
                    Check(DismGetDrivers(session, 1, data, count), "DismGetDrivers")
                    ValidateArray(data, count)
                    Dim records As New List(Of DismDriverRecord)(CInt(count))
                    For i As Integer = 0 To CInt(count) - 1
                        Dim item = Marshal.PtrToStructure(Of NativeDriverPackage)(IntPtr.Add(data, i * Marshal.SizeOf(Of NativeDriverPackage)()))
                        Dim driverVersion = String.Join(".", New String() {item.MajorVersion.ToString(CultureInfo.InvariantCulture), item.MinorVersion.ToString(CultureInfo.InvariantCulture), item.Build.ToString(CultureInfo.InvariantCulture), item.Revision.ToString(CultureInfo.InvariantCulture)})
                        Dim published = Value(item.PublishedName)
                        If String.IsNullOrWhiteSpace(published) Then Throw New InvalidDataException("DISM returned an unnamed driver package.")
                        records.Add(New DismDriverRecord(published, Value(item.OriginalFileName), Value(item.ProviderName), Value(item.ClassName), driverVersion, FormatDriverDate(item.BuildDate), item.InBox <> 0, item.BootCritical <> 0, item.DriverSignature, Value(item.CatalogFile)))
                    Next
                    completed = True
                    Return records.AsReadOnly()
                Finally
                    If data <> IntPtr.Zero Then DismDelete(data)
                End Try
            Finally
                Dim hr = DismCloseSession(session)
                If completed Then Check(hr, "DismCloseSession (driver inventory)")
            End Try
        End Function

        Public Shared Function ReadMountedDrivers(expected As DismMountRecord) As IReadOnlyList(Of DismDriverRecord)
            RequireAdministrator()
            Return WithLifecycle(Function()
                                     Dim current = MatchMount(LoadMountRecords(), expected)
                                     If current.Status <> 0 OrElse (current.Mode <> 0 AndAlso current.Mode <> 1) Then Throw New IOException("Select a healthy mounted Windows image.")
                                     Dim target = LocalPath(current.MountPath)
                                     Dim records = ReadDriverSession(target)
                                     MatchMount(LoadMountRecords(), current)
                                     Return records
                                 End Function)
        End Function

        ' Explicit host-only read path, currently used by the isolated CI harness.
        ' Offline inventory never falls back to the running operating system.
        Friend Shared Function ReadOnlineDrivers() As IReadOnlyList(Of DismDriverRecord)
            RequireAdministrator()
            Return WithLifecycle(Function() ReadDriverSession("DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}"))
        End Function
    End Class
End Namespace
