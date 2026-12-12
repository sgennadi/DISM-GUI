Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.ComponentModel
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Runtime.InteropServices
Imports System.Text
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class DismInfDependencyResult
        Public ReadOnly Property RequiredFiles As IReadOnlyList(Of String)
        Public ReadOnly Property Problems As IReadOnlyList(Of String)
        Public ReadOnly Property Advisory As IReadOnlyList(Of String)
        Public Sub New(required As IReadOnlyList(Of String), problems As IReadOnlyList(Of String), advisory As IReadOnlyList(Of String))
            RequiredFiles = required
            Me.Problems = problems
            Me.Advisory = advisory
        End Sub
        Public Sub RequireValid()
            If Problems.Count > 0 Then Throw New IOException("INF source preflight: " & String.Join("; ", Problems.Take(8)) & If(Problems.Count > 8, "; more omitted", ""))
        End Sub
        Public Function Summary() As String
            Return RequiredFiles.Count & " declared source files verified. " & If(Advisory.Count > 0, String.Join("; ", Advisory.Take(4)) & If(Advisory.Count > 4, "; more references omitted", "") & ". ", "") & "Not a complete installation simulation."
        End Function
    End Class

    ' Read-only SetupAPI parsing. Source disk mappings are evaluated for the
    ' image architecture, not the host. No installation or queue calls.
    Friend NotInheritable Class DismInfDependencyAudit
        <StructLayout(LayoutKind.Sequential)>
        Private Structure InfContext
            Public Inf As IntPtr
            Public CurrentInf As IntPtr
            Public Section As UInteger
            Public Line As UInteger
        End Structure

        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupOpenInfFileW(fileName As String, infClass As String, style As UInteger, ByRef errorLine As UInteger) As IntPtr
        End Function
        <DllImport("setupapi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Sub SetupCloseInfFile(handle As IntPtr)
        End Sub
        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupEnumInfSectionsW(handle As IntPtr, index As UInteger, buffer As StringBuilder, capacity As UInteger, ByRef needed As UInteger) As Boolean
        End Function
        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupGetLineCountW(handle As IntPtr, section As String) As Integer
        End Function
        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupGetLineByIndexW(handle As IntPtr, section As String, index As UInteger, ByRef context As InfContext) As Boolean
        End Function
        <DllImport("setupapi.dll", ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupGetFieldCount(ByRef context As InfContext) As UInteger
        End Function
        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupGetStringFieldW(ByRef context As InfContext, index As UInteger, buffer As StringBuilder, capacity As UInteger, ByRef needed As UInteger) As Boolean
        End Function
        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupFindFirstLineW(handle As IntPtr, section As String, key As String, ByRef context As InfContext) As Boolean
        End Function
        <DllImport("setupapi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True, SetLastError:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function SetupFindNextMatchLineW(ByRef context As InfContext, key As String, ByRef following As InfContext) As Boolean
        End Function

        Private Shared Function Field(ByRef context As InfContext, index As UInteger) As String
            Dim buffer As New StringBuilder(4096)
            Dim needed As UInteger
            If SetupGetStringFieldW(context, index, buffer, CUInt(buffer.Capacity), needed) Then Return buffer.ToString()
            Dim code = Marshal.GetLastWin32Error()
            If code <> 122 OrElse needed = 0UI OrElse needed > 65536UI Then Throw New Win32Exception(code, "Cannot read INF field.")
            buffer = New StringBuilder(CInt(needed))
            If Not SetupGetStringFieldW(context, index, buffer, CUInt(buffer.Capacity), needed) Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot read INF field.")
            Return buffer.ToString()
        End Function

        Private Shared Function Values(ByRef context As InfContext) As String()
            Dim count = SetupGetFieldCount(context)
            If count > 256UI Then Throw New IOException("INF field limit exceeded.")
            Dim result As New List(Of String)()
            For i As Integer = 1 To CInt(count)
                result.Add(Field(context, CUInt(i)))
            Next
            Return result.ToArray()
        End Function

        Private Shared Function At(values As String(), index As Integer) As String
            Return If(index < values.Length, values(index), "")
        End Function

        Private Shared Function Sections(handle As IntPtr, cancellation As CancellationToken) As HashSet(Of String)
            Dim result As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For i As Integer = 0 To 4096
                cancellation.ThrowIfCancellationRequested()
                Dim buffer As New StringBuilder(4096)
                Dim needed As UInteger
                If Not SetupEnumInfSectionsW(handle, CUInt(i), buffer, CUInt(buffer.Capacity), needed) Then
                    Dim code = Marshal.GetLastWin32Error()
                    If code = 259 Then Return result
                    Throw New Win32Exception(code, "Cannot enumerate INF sections.")
                End If
                If i = 4096 Then Throw New IOException("INF section limit exceeded.")
                result.Add(buffer.ToString())
            Next
            Throw New IOException("INF section limit exceeded.")
        End Function

        Private Shared Function DiskId(value As String) As String
            Dim number As UInteger
            If Not UInteger.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, number) Then Throw New IOException("Invalid INF source disk identifier.")
            Return number.ToString(CultureInfo.InvariantCulture)
        End Function

        Private Shared Function Map(handle As IntPtr, names As HashSet(Of String), baseName As String, suffix As String, isDisk As Boolean, cancellation As CancellationToken) As Dictionary(Of String, String())
            Dim result As New Dictionary(Of String, String())(StringComparer.OrdinalIgnoreCase)
            For Each section In New String() {baseName, baseName & "." & suffix}
                If Not names.Contains(section) Then Continue For
                Dim count = SetupGetLineCountW(handle, section)
                If count < 0 OrElse count > 50000 Then Throw New IOException("Invalid source mapping section: " & section)
                Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                For i As Integer = 0 To count - 1
                    cancellation.ThrowIfCancellationRequested()
                    Dim context As InfContext
                    If Not SetupGetLineByIndexW(handle, section, CUInt(i), context) Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot read INF source mapping.")
                    Dim key = Field(context, 0UI)
                    If isDisk Then key = DiskId(key)
                    If String.IsNullOrWhiteSpace(key) OrElse Not seen.Add(key) Then Throw New IOException("Ambiguous INF source mapping: " & section)
                    result(key) = Values(context)
                Next
            Next
            Return result
        End Function

        Private Shared Function Parts(value As String, allowPrefix As Boolean) As String()
            Dim normalized = value.Replace("/"c, "\"c)
            If allowPrefix AndAlso normalized.StartsWith("\", StringComparison.Ordinal) AndAlso Not normalized.StartsWith("\\", StringComparison.Ordinal) Then normalized = normalized.Substring(1)
            If normalized.Length = 0 Then Return Array.Empty(Of String)()
            Dim segments = normalized.Split("\"c)
            If segments.Any(Function(segment) segment.Length = 0 OrElse segment = "." OrElse segment = ".." OrElse segment.EndsWith(".", StringComparison.Ordinal) OrElse segment.EndsWith(" ", StringComparison.Ordinal) OrElse segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 OrElse segment.Contains("%"c)) Then Throw New IOException("Unsafe or unresolved INF source path: " & value)
            Return segments
        End Function

        ' File-list lines are keyless, with destination as field 1 and
        ' optional renamed source as field 2. These references remain advisory
        ' until complete DDInstall/OS-decoration applicability is available.
        Private Shared Sub InspectCopyReference(handle As IntPtr, names As HashSet(Of String), files As Dictionary(Of String, String()), entry As String, advisory As HashSet(Of String), seenLists As HashSet(Of String), cancellation As CancellationToken)
            If entry.StartsWith("@", StringComparison.Ordinal) Then
                Dim source = entry.Substring(1)
                If Not files.ContainsKey(source) Then
                    advisory.Add("CopyFiles unmapped: " & entry)
                Else
                    advisory.Add("CopyFiles mapped: " & source)
                End If
                Return
            End If
            advisory.Add("CopyFiles: " & entry)
            If Not seenLists.Add(entry) Then Return
            If Not names.Contains(entry) Then
                advisory.Add("CopyFiles section unresolved: " & entry)
                Return
            End If
            Dim count = SetupGetLineCountW(handle, entry)
            If count < 0 OrElse count > 50000 Then Throw New IOException("Invalid CopyFiles section: " & entry)
            For i As Integer = 0 To count - 1
                cancellation.ThrowIfCancellationRequested()
                Dim context As InfContext
                If Not SetupGetLineByIndexW(handle, entry, CUInt(i), context) Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot read CopyFiles list.")
                Dim valuesList = Values(context)
                Dim destination = At(valuesList, 0)
                Dim source = At(valuesList, 1)
                If source.Length = 0 Then source = destination
                If source.Length = 0 Then
                    advisory.Add("CopyFiles empty source: " & entry)
                ElseIf Not files.ContainsKey(source) Then
                    advisory.Add("CopyFiles unmapped: " & source & " (" & entry & ")")
                Else
                    advisory.Add("CopyFiles mapped: " & source & " (" & entry & ")")
                End If
                If advisory.Count > 10000 Then Throw New IOException("INF advisory limit exceeded.")
            Next
        End Sub

        Private Shared Function RelativeSource(fileName As String, diskPath As String, subdirectory As String) As String
            Dim leaf = Parts(fileName, False)
            If leaf.Length <> 1 Then Throw New IOException("Expected a source filename: " & fileName)
            Return String.Join("\", Parts(diskPath, True).Concat(Parts(subdirectory, True)).Concat(leaf))
        End Function

        Public Shared Function Inspect(inf As String, architecture As UInteger, package As DismPackageAuditResult, cancellation As CancellationToken) As DismInfDependencyResult
            Dim suffix As String
            Select Case architecture
                Case 9UI : suffix = "amd64"
                Case 12UI : suffix = "arm64"
                Case 0UI : suffix = "x86"
                Case Else : Throw New NotSupportedException("Unknown INF target architecture.")
            End Select
            If package Is Nothing Then Throw New ArgumentNullException(NameOf(package))
            cancellation.ThrowIfCancellationRequested()
            If New FileInfo(inf).Length > 16777216L Then Throw New IOException("INF size exceeds audit limit.")
            Dim errorLine As UInteger
            Dim handle = SetupOpenInfFileW(Path.GetFullPath(inf), Nothing, 2UI, errorLine)
            If handle = New IntPtr(-1) OrElse handle = IntPtr.Zero Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot parse INF at line " & errorLine)
            Try
                Dim names = Sections(handle, cancellation)
                Dim disks = Map(handle, names, "SourceDisksNames", suffix, True, cancellation)
                Dim files = Map(handle, names, "SourceDisksFiles", suffix, False, cancellation)
                Dim trusted As New HashSet(Of String)(package.Rows.Where(Function(item) item.Trusted).Select(Function(item) item.RelativePath), StringComparer.OrdinalIgnoreCase)
                Dim required As New List(Of String)()
                Dim problems As New List(Of String)()
                Dim advisory As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                For Each pair In files
                    cancellation.ThrowIfCancellationRequested()
                    Dim disk As String() = Nothing
                    If Not disks.TryGetValue(DiskId(At(pair.Value, 0)), disk) Then
                        problems.Add("Missing source disk for " & pair.Key)
                        Continue For
                    End If
                    Dim relative = RelativeSource(pair.Key, At(disk, 3), At(pair.Value, 1))
                    required.Add(relative)
                    If Not trusted.Contains(relative) Then problems.Add("Missing or CAT-unverified: " & relative)
                Next
                ' Report references across sections; applicability is not proven.
                ' Never use an advisory to authorize an external dependency.
                Dim total As Integer = 0
                Dim seenLists As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                For Each section In names
                    For Each directive In New String() {"CopyFiles", "CopyINF", "Include", "Needs"}
                        cancellation.ThrowIfCancellationRequested()
                        Dim context As InfContext
                        If Not SetupFindFirstLineW(handle, section, directive, context) Then Continue For
                        Do
                            cancellation.ThrowIfCancellationRequested()
                            total += 1
                            If total > 50000 Then Throw New IOException("INF reference limit exceeded.")
                            For Each entry In Values(context)
                                If entry.Length = 0 Then Continue For
                                If directive = "CopyFiles" Then
                                    InspectCopyReference(handle, names, files, entry, advisory, seenLists, cancellation)
                                ElseIf directive = "CopyINF" Then
                                    ' CopyINF can recursively stage an additional package at
                                    ' import time, bypassing this package's CAT-only projection.
                                    ' Block even when section applicability is uncertain.
                                    Dim message = "CopyINF requires independent recursive package verification: " & entry
                                    If Not problems.Any(Function(problem) String.Equals(problem, message, StringComparison.OrdinalIgnoreCase)) Then problems.Add(message)
                                Else
                                    advisory.Add(directive & ": " & entry)
                                End If
                                If advisory.Count > 10000 Then Throw New IOException("INF advisory limit exceeded.")
                            Next
                            Dim following As InfContext
                            If Not SetupFindNextMatchLineW(context, directive, following) Then Exit Do
                            context = following
                        Loop
                    Next
                Next
                Return New DismInfDependencyResult(required.AsReadOnly(), problems.AsReadOnly(), advisory.OrderBy(Function(item) item, StringComparer.OrdinalIgnoreCase).ToArray())
            Finally
                SetupCloseInfFile(handle)
            End Try
        End Function
    End Class
End Namespace
