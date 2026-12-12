Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.ComponentModel
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Text
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class DismInfDependencyResult
        Public ReadOnly Property RequiredFiles As IReadOnlyList(Of String)
        Public ReadOnly Property Problems As IReadOnlyList(Of String)
        Public ReadOnly Property Advisory As IReadOnlyList(Of String)
        Public ReadOnly Property TargetFiles As IReadOnlyDictionary(Of String, String)
        Public ReadOnly Property CopyInfReferences As IReadOnlyList(Of String)
        Public Sub New(required As IReadOnlyList(Of String), problems As IReadOnlyList(Of String), advisory As IReadOnlyList(Of String), Optional targetFiles As IReadOnlyDictionary(Of String, String) = Nothing, Optional copyInfReferences As IReadOnlyList(Of String) = Nothing)
            RequiredFiles = required
            Me.Problems = problems
            Me.Advisory = advisory
            Me.CopyInfReferences = If(copyInfReferences, Array.Empty(Of String)())
            Me.TargetFiles = If(targetFiles, New System.Collections.ObjectModel.ReadOnlyDictionary(Of String, String)(New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)))
        End Sub
        Public Sub RequireSameTarget(current As DismInfDependencyResult, Optional graphReviewed As Boolean = False)
            If current Is Nothing Then Throw New IOException("Dependency review is missing. Rescan.")
            current.RequireValid(graphReviewed)
            If Not CopyInfReferences.SequenceEqual(current.CopyInfReferences, StringComparer.OrdinalIgnoreCase) Then Throw New IOException("CopyINF reference set changed. Rescan.")
            If TargetFiles.Count <> current.TargetFiles.Count Then Throw New IOException("Target INF dependency set changed. Rescan.")
            For Each pair In TargetFiles
                Dim fingerprint As String = Nothing
                If Not current.TargetFiles.TryGetValue(pair.Key, fingerprint) OrElse Not String.Equals(pair.Value, fingerprint, StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Target INF dependency changed: " & pair.Key)
            Next
        End Sub
        Public Sub RequireValid(Optional graphReviewed As Boolean = False)
            If CopyInfReferences.Count > 0 AndAlso Not graphReviewed Then Throw New IOException("CopyINF references require an independently reviewed package graph.")
            If Problems.Count > 0 Then Throw New IOException("INF source preflight: " & String.Join("; ", Problems.Take(8)) & If(Problems.Count > 8, "; more omitted", ""))
        End Sub
        Public Function Summary() As String
            Return RequiredFiles.Count & " declared source files verified; " & TargetFiles.Count & " target INF dependencies checked. " & If(Advisory.Count > 0, String.Join("; ", Advisory.Take(4)) & If(Advisory.Count > 4, "; more references omitted", "") & ". ", "") & "Not a complete installation simulation."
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

        Private NotInheritable Class LinkedSection
            Public ReadOnly Includes As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Public ReadOnly Needs As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        End Class

        Private NotInheritable Class LinkedDocument
            Public ReadOnly Identity As String
            Public ReadOnly Names As HashSet(Of String)
            Public ReadOnly Links As Dictionary(Of String, LinkedSection)
            Public Sub New(identity As String, names As HashSet(Of String), links As Dictionary(Of String, LinkedSection))
                Me.Identity = identity
                Me.Names = names
                Me.Links = links
            End Sub
        End Class

        Private Shared Function ReadLinks(handle As IntPtr, names As HashSet(Of String), identity As String, cancellation As CancellationToken) As LinkedDocument
            Dim links As New Dictionary(Of String, LinkedSection)(StringComparer.OrdinalIgnoreCase)
            Dim count As Integer = 0
            For Each section In names
                cancellation.ThrowIfCancellationRequested()
                Dim entry As New LinkedSection()
                For Each directive In New String() {"Include", "Needs"}
                    Dim context As InfContext
                    If Not SetupFindFirstLineW(handle, section, directive, context) Then Continue For
                    Do
                        For Each value In Values(context)
                            cancellation.ThrowIfCancellationRequested()
                            count += 1
                            If count > 50000 Then Throw New IOException("Linked INF reference limit exceeded.")
                            If String.IsNullOrWhiteSpace(value) Then Throw New IOException("Empty " & directive & " in " & identity & " [" & section & "].")
                            If directive = "Include" Then
                                entry.Includes.Add(value)
                            Else
                                entry.Needs.Add(value)
                            End If
                        Next
                        Dim following As InfContext
                        If Not SetupFindNextMatchLineW(context, directive, following) Then Exit Do
                        context = following
                    Loop
                Next
                If entry.Includes.Count > 0 OrElse entry.Needs.Count > 0 Then links.Add(section, entry)
            Next
            Return New LinkedDocument(identity, names, links)
        End Function

        Private Shared Function AppliesToArchitecture(section As String, suffix As String) As Boolean
            For Each token In section.Split("."c)
                Select Case token.ToLowerInvariant()
                    Case "ntx86", "ntamd64", "ntarm64", "ntarm", "ntia64"
                        If Not String.Equals(token, "nt" & suffix, StringComparison.OrdinalIgnoreCase) Then Return False
                End Select
            Next
            Return True
        End Function

        Private Shared Function ResolveSection(document As LinkedDocument, requested As String, suffix As String) As String
            If Not AppliesToArchitecture(requested, suffix) Then Return Nothing
            If document.Names.Contains(requested) Then Return requested
            ' Accept a unique standard architecture decoration, including
            ' DDInstall.Services/HW/Interfaces companion sections.
            Dim candidates As New List(Of String)()
            For Each ending In New String() {".Services", ".HW", ".Interfaces", ".CoInstallers", ".Components", ".Software", ".Events", ".Filters", ".COM"}
                If requested.EndsWith(ending, StringComparison.OrdinalIgnoreCase) Then
                    Dim stem = requested.Substring(0, requested.Length - ending.Length)
                    candidates.Add(stem & ".NT" & suffix & ending)
                    candidates.Add(stem & ".NT" & ending)
                    Exit For
                End If
            Next
            candidates.Add(requested & ".NT" & suffix)
            candidates.Add(requested & ".NT")
            Dim matches = candidates.Where(Function(candidate) document.Names.Contains(candidate)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            If matches.Length > 1 Then Throw New IOException("Ambiguous decorated Needs section: " & document.Identity & " [" & requested & "].")
            Return If(matches.Length = 1, matches(0), Nothing)
        End Function

        Private NotInheritable Class LinkedResolver
            Private ReadOnly targetFolder As String
            Private ReadOnly suffix As String
            Private ReadOnly cancellation As CancellationToken
            Private ReadOnly documents As New Dictionary(Of String, LinkedDocument)(StringComparer.OrdinalIgnoreCase)
            Private ReadOnly fingerprints As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
            Private ReadOnly active As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Private ReadOnly visited As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            Public Sub New(targetFolder As String, suffix As String, cancellation As CancellationToken)
                Me.targetFolder = Path.GetFullPath(targetFolder)
                Me.suffix = suffix
                Me.cancellation = cancellation
            End Sub

            Private Function OpenTarget(name As String) As LinkedDocument
                cancellation.ThrowIfCancellationRequested()
                Dim segments = Parts(name, False)
                If segments.Length <> 1 OrElse Not String.Equals(Path.GetExtension(name), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Include must name an INF in the target Windows\INF directory: " & name)
                Dim document As LinkedDocument = Nothing
                If documents.TryGetValue(name, document) Then Return document
                If documents.Count >= 128 Then Throw New IOException("Target INF dependency limit exceeded.")
                Dim full = Path.Combine(targetFolder, name)
                If Not File.Exists(full) Then Throw New IOException("Include INF is missing in target Windows\INF: " & name)
                DismCatalogTrust.RejectLinks(full)
                Using guard As New FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read)
                    If guard.Length > 16777216L Then Throw New IOException("Target INF exceeds size limit: " & name)
                    Dim fingerprint = Convert.ToHexString(SHA256.HashData(guard))
                    Dim errorLine As UInteger
                    Dim handle = SetupOpenInfFileW(full, Nothing, 2UI, errorLine)
                    If handle = New IntPtr(-1) OrElse handle = IntPtr.Zero Then Throw New Win32Exception(Marshal.GetLastWin32Error(), "Cannot parse target INF " & name & " at line " & errorLine)
                    Try
                        document = ReadLinks(handle, Sections(handle, cancellation), "target:" & name, cancellation)
                    Finally
                        SetupCloseInfFile(handle)
                    End Try
                    guard.Position = 0
                    If Not String.Equals(Convert.ToHexString(SHA256.HashData(guard)), fingerprint, StringComparison.Ordinal) Then Throw New IOException("Target INF changed during dependency review: " & name)
                    fingerprints.Add(name, fingerprint)
                    documents.Add(name, document)
                End Using
                Return document
            End Function

            Private Sub Visit(document As LinkedDocument, section As String, depth As Integer)
                cancellation.ThrowIfCancellationRequested()
                If depth > 64 OrElse visited.Count >= 4096 Then Throw New IOException("Needs traversal limit exceeded.")
                Dim key = document.Identity & "|" & section
                If active.Contains(key) Then Throw New IOException("Cyclic Needs dependency: " & document.Identity & " [" & section & "].")
                If visited.Contains(key) Then Return
                active.Add(key)
                Try
                    Dim links As LinkedSection = Nothing
                    If document.Links.TryGetValue(section, links) Then
                        Dim available As New List(Of LinkedDocument) From {document}
                        For Each included In links.Includes.OrderBy(Function(value) value, StringComparer.OrdinalIgnoreCase)
                            Dim item = OpenTarget(included)
                            If Not available.Any(Function(existing) String.Equals(existing.Identity, item.Identity, StringComparison.OrdinalIgnoreCase)) Then available.Add(item)
                        Next
                        For Each needed In links.Needs
                            Dim matches As New List(Of KeyValuePair(Of LinkedDocument, String))()
                            For Each candidate In available
                                Dim actual = ResolveSection(candidate, needed, suffix)
                                If actual IsNot Nothing Then matches.Add(New KeyValuePair(Of LinkedDocument, String)(candidate, actual))
                            Next
                            If matches.Count <> 1 Then Throw New IOException(If(matches.Count = 0, "Missing", "Ambiguous") & " Needs section " & needed & " in " & document.Identity & " [" & section & "].")
                            Visit(matches(0).Key, matches(0).Value, depth + 1)
                        Next
                    End If
                    visited.Add(key)
                Finally
                    active.Remove(key)
                End Try
            End Sub

            Public Function Resolve(source As LinkedDocument) As IReadOnlyDictionary(Of String, String)
                For Each section In source.Links.Keys.OrderBy(Function(value) value, StringComparer.OrdinalIgnoreCase)
                    If AppliesToArchitecture(section, suffix) Then Visit(source, section, 0)
                Next
                Return New System.Collections.ObjectModel.ReadOnlyDictionary(Of String, String)(fingerprints)
            End Function
        End Class

        Private Shared Function RelativeSource(fileName As String, diskPath As String, subdirectory As String) As String
            Dim leaf = Parts(fileName, False)
            If leaf.Length <> 1 Then Throw New IOException("Expected a source filename: " & fileName)
            Return String.Join("\", Parts(diskPath, True).Concat(Parts(subdirectory, True)).Concat(leaf))
        End Function

        Public Shared Function Inspect(inf As String, architecture As UInteger, package As DismPackageAuditResult, cancellation As CancellationToken, Optional targetInfFolder As String = Nothing) As DismInfDependencyResult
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
                Dim copyReferences As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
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
                                    Dim segments = Parts(entry, False)
                                    If segments.Length = 0 OrElse Not String.Equals(Path.GetExtension(entry), ".inf", StringComparison.OrdinalIgnoreCase) Then Throw New IOException("Invalid CopyINF relative INF path: " & entry)
                                    copyReferences.Add(String.Join("\", segments))
                                    If copyReferences.Count > 128 Then Throw New IOException("CopyINF reference limit exceeded.")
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
                Dim targetFiles As IReadOnlyDictionary(Of String, String) = Nothing
                If targetInfFolder IsNot Nothing Then
                    Dim resolver As New LinkedResolver(targetInfFolder, suffix, cancellation)
                    targetFiles = resolver.Resolve(ReadLinks(handle, names, "source:" & Path.GetFileName(inf), cancellation))
                End If
                Return New DismInfDependencyResult(required.AsReadOnly(), problems.AsReadOnly(), advisory.OrderBy(Function(item) item, StringComparer.OrdinalIgnoreCase).ToArray(), targetFiles, copyReferences.OrderBy(Function(item) item, StringComparer.OrdinalIgnoreCase).ToArray())
            Finally
                SetupCloseInfFile(handle)
            End Try
        End Function
    End Class
End Namespace
