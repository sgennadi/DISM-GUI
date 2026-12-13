Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Collections.ObjectModel
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Threading

Namespace IndependentDismGui
    Friend NotInheritable Class DismInfScanResult
        Public ReadOnly Property Architecture As UInteger
        Public ReadOnly Property Folder As String
        Public ReadOnly Property Candidates As IReadOnlyList(Of DismInfCandidate)
        Public ReadOnly Property SkippedLinks As Integer
        Private ReadOnly candidateSet As HashSet(Of DismInfCandidate)

        Public Sub New(architecture As UInteger, folder As String, candidates As IReadOnlyList(Of DismInfCandidate), skippedLinks As Integer)
            Me.Architecture = architecture
            Me.Folder = folder
            Me.Candidates = Array.AsReadOnly(candidates.ToArray())
            candidateSet = New HashSet(Of DismInfCandidate)(Me.Candidates)
            Me.SkippedLinks = skippedLinks
        End Sub

        Friend Function ContainsCandidate(item As DismInfCandidate) As Boolean
            Return candidateSet.Contains(item)
        End Function
    End Class

    Partial Friend NotInheritable Class DismNativeInventory
        Private Const MaxInfFiles As Integer = 10000
        Private Const MaxInfFolders As Integer = 100000

        <StructLayout(LayoutKind.Sequential, Pack:=1)>
        Private Structure NativeDriverModel
            Public ManufacturerName As IntPtr
            Public HardwareDescription As IntPtr
            Public HardwareId As IntPtr
            Public Architecture As UInteger
            Public ServiceName As IntPtr
            Public CompatibleIds As IntPtr
            Public ExcludeIds As IntPtr
        End Structure

        <DllImport("DismApi.dll", CharSet:=CharSet.Unicode, ExactSpelling:=True), DefaultDllImportSearchPaths(DllImportSearchPath.System32)>
        Private Shared Function DismGetDriverInfo(session As UInteger, driverPath As String, ByRef models As IntPtr, ByRef count As UInteger, ByRef package As IntPtr) As Integer
        End Function

        Private Shared Function ConvertPackage(item As NativeDriverPackage) As DismDriverRecord
            Dim version = String.Join(".", New String() {item.MajorVersion.ToString(CultureInfo.InvariantCulture), item.MinorVersion.ToString(CultureInfo.InvariantCulture), item.Build.ToString(CultureInfo.InvariantCulture), item.Revision.ToString(CultureInfo.InvariantCulture)})
            Return New DismDriverRecord(Value(item.PublishedName), Value(item.OriginalFileName), Value(item.ProviderName), Value(item.ClassName), version, FormatDriverDate(item.BuildDate), item.InBox <> 0, item.BootCritical <> 0, item.DriverSignature, Value(item.CatalogFile))
        End Function

        Private Shared Function LoadDriverPackages(session As UInteger, Optional allDrivers As Boolean = True) As IReadOnlyList(Of DismDriverRecord)
            Dim data As IntPtr
            Dim count As UInteger
            Try
                Dim hr = DismGetDrivers(session, If(allDrivers, 1, 0), data, count)
                Try
                    Check(hr, If(allDrivers, "DismGetDrivers (all)", "DismGetDrivers (OEM only)"))
                Catch ex As InvalidOperationException When hr = -2147024883
                    ' 0x8007000D was observed with long VM mount paths, but
                    ' the exact native cause is not established. Never fall
                    ' back to an incomplete list or change the user's mount.
                    Throw New InvalidOperationException(ex.Message & " If servicing a mounted WIM, review DISM.log and try a short local NTFS mount path (leave Mount folder empty in Mount Manager). Save or discard current changes explicitly before unmounting. No partial inventory is accepted.", ex)
                End Try
                ValidateArray(data, count)
                Dim result As New List(Of DismDriverRecord)(CInt(count))
                For i As Integer = 0 To CInt(count) - 1
                    Dim item = ConvertPackage(Marshal.PtrToStructure(Of NativeDriverPackage)(IntPtr.Add(data, i * Marshal.SizeOf(Of NativeDriverPackage)())))
                    If String.IsNullOrWhiteSpace(item.PublishedName) Then Throw New InvalidDataException("Installed INF has no published name.")
                    result.Add(item)
                Next
                Return result.AsReadOnly()
            Finally
                If data <> IntPtr.Zero Then DismDelete(data)
            End Try
        End Function

        Private Shared Function ReadInfDetails(session As UInteger, driverPath As String) As DismInfDetails
            Dim data As IntPtr
            Dim package As IntPtr
            Dim count As UInteger
            Try
                Check(DismGetDriverInfo(session, driverPath, data, count, package), "DismGetDriverInfo")
                ValidateArray(data, count)
                If package = IntPtr.Zero Then Throw New InvalidDataException("DISM did not return driver package details.")
                Dim nativePackage = Marshal.PtrToStructure(Of NativeDriverPackage)(package)
                Dim groups As New Dictionary(Of UInteger, HashSet(Of String))()
                For i As Integer = 0 To CInt(count) - 1
                    Dim item = Marshal.PtrToStructure(Of NativeDriverModel)(IntPtr.Add(data, i * Marshal.SizeOf(Of NativeDriverModel)()))
                    Dim hardwareId = Value(item.HardwareId)
                    If String.IsNullOrWhiteSpace(hardwareId) Then Continue For
                    Dim ids As HashSet(Of String) = Nothing
                    If Not groups.TryGetValue(item.Architecture, ids) Then
                        ids = New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                        groups.Add(item.Architecture, ids)
                    End If
                    ids.Add(hardwareId.Trim())
                Next
                Dim result As New Dictionary(Of UInteger, IReadOnlyList(Of String))()
                For Each pair In groups
                    result.Add(pair.Key, Array.AsReadOnly(pair.Value.OrderBy(Function(id) id, StringComparer.OrdinalIgnoreCase).ToArray()))
                Next
                Return New DismInfDetails(ConvertPackage(nativePackage), Value(nativePackage.ClassGuid), New ReadOnlyDictionary(Of UInteger, IReadOnlyList(Of String))(result))
            Finally
                If data <> IntPtr.Zero Then DismDelete(data)
                If package <> IntPtr.Zero AndAlso package <> data Then DismDelete(package)
            End Try
        End Function

        Private Shared Function ReadTargetArchitecture(mount As DismMountRecord) As UInteger
            Dim data As IntPtr
            Dim count As UInteger
            Try
                Check(DismGetImageInfo(mount.ImagePath, data, count), "DismGetImageInfo (target architecture)")
                ValidateArray(data, count)
                Dim architecture As UInteger? = Nothing
                For i As Integer = 0 To CInt(count) - 1
                    Dim item = Marshal.PtrToStructure(Of ImageInfo)(IntPtr.Add(data, i * Marshal.SizeOf(Of ImageInfo)()))
                    If item.ImageIndex = mount.ImageIndex Then
                        If architecture.HasValue Then Throw New InvalidDataException("Duplicate image index.")
                        architecture = item.Architecture
                    End If
                Next
                If Not architecture.HasValue Then Throw New InvalidDataException("The mounted image index was not found in the archive.")
                Return architecture.Value
            Finally
                If data <> IntPtr.Zero Then DismDelete(data)
            End Try
        End Function

        Private Shared Function FingerprintInf(path As String) As String
            Using stream As New FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                Return Convert.ToHexString(SHA256.HashData(stream))
            End Using
        End Function

        Private Shared Function CollectInfFiles(folder As String, mount As DismMountRecord, cancellation As CancellationToken, ByRef skippedLinks As Integer) As IReadOnlyList(Of String)
            Dim root As New DirectoryInfo(folder)
            If Not root.Exists Then Throw New DirectoryNotFoundException(folder)
            RejectReparseAncestors(root)
            If Overlaps(root.FullName, mount.MountPath) Then Throw New IOException("The source folder must be outside the mounted image tree.")
            Dim paths As New List(Of String)()
            Dim pending As New Stack(Of DirectoryInfo)()
            pending.Push(root)
            Dim visited = 0
            While pending.Count > 0
                cancellation.ThrowIfCancellationRequested()
                Dim directory = pending.Pop()
                visited += 1
                If visited > MaxInfFolders Then Throw New IOException("Folder scan limit reached. Choose a narrower driver source.")
                If (directory.Attributes And FileAttributes.ReparsePoint) <> 0 Then
                    skippedLinks += 1
                    Continue While
                End If
                If Overlaps(directory.FullName, mount.MountPath) Then Throw New IOException("Driver source contains the mounted image path.")
                For Each entry In directory.EnumerateFileSystemInfos()
                    cancellation.ThrowIfCancellationRequested()
                    If (entry.Attributes And FileAttributes.ReparsePoint) <> 0 Then
                        skippedLinks += 1
                    ElseIf (entry.Attributes And FileAttributes.Directory) <> 0 Then
                        pending.Push(New DirectoryInfo(entry.FullName))
                        If pending.Count > MaxInfFolders Then Throw New IOException("Folder scan limit reached. Choose a narrower driver source.")
                    ElseIf String.Equals(entry.Extension, ".inf", StringComparison.OrdinalIgnoreCase) Then
                        paths.Add(entry.FullName)
                        If paths.Count > MaxInfFiles Then Throw New IOException("INF scan limit reached. Choose a narrower driver source.")
                    End If
                Next
            End While
            paths.Sort(StringComparer.OrdinalIgnoreCase)
            Return paths.AsReadOnly()
        End Function

        Public Shared Function ScanDriverFolder(expected As DismMountRecord, folder As String, cancellation As CancellationToken, Optional progress As IProgress(Of String) = Nothing) As DismInfScanResult
            RequireAdministrator()
            If String.IsNullOrWhiteSpace(folder) Then Throw New ArgumentException("Select a driver folder.")
            Dim source = Path.GetFullPath(folder)
            cancellation.ThrowIfCancellationRequested()
            Return WithLifecycle(Function()
                                     Dim current = MatchMount(LoadMountRecords(), expected)
                                     If current.Status <> 0 OrElse (current.Mode <> 0 AndAlso current.Mode <> 1) Then Throw New IOException("Select a healthy mounted image.")
                                     Dim target = LocalPath(current.MountPath)
                                     Dim skipped As Integer = 0
                                     Dim paths = CollectInfFiles(source, current, cancellation, skipped)
                                     Dim architecture = ReadTargetArchitecture(current)
                                     Dim session As UInteger
                                     Check(DismOpenSession(target, Nothing, Nothing, session), "DismOpenSession (INF comparison)")
                                     Dim completed = False
                                     Try
                                         Dim inventory = LoadDriverPackages(session)
                                         Dim byName As New Dictionary(Of String, List(Of DismDriverRecord))(StringComparer.OrdinalIgnoreCase)
                                         For Each installed In inventory
                                             Dim name = Path.GetFileName(installed.OriginalFile)
                                             If String.IsNullOrWhiteSpace(name) Then Throw New InvalidDataException("Installed driver has no original INF filename; comparison is incomplete.")
                                             Dim group As List(Of DismDriverRecord) = Nothing
                                             If Not byName.TryGetValue(name, group) Then
                                                 group = New List(Of DismDriverRecord)()
                                                 byName.Add(name, group)
                                             End If
                                             group.Add(installed)
                                         Next
                                         Dim cache As New Dictionary(Of String, DismInfDetails)(StringComparer.OrdinalIgnoreCase)
                                         Dim candidates As New List(Of DismInfCandidate)(paths.Count)
                                         For Each inf In paths
                                             cancellation.ThrowIfCancellationRequested()
                                             If progress IsNot Nothing Then progress.Report((candidates.Count + 1).ToString(CultureInfo.InvariantCulture) & "/" & paths.Count & "  " & Path.GetFileName(inf))
                                             Dim details As DismInfDetails = Nothing
                                             Dim fingerprint As String = ""
                                             Dim decision As DismInfDecision
                                             Dim audit As DismCatalogResult = Nothing
                                             Dim packageAudit As DismPackageAuditResult = Nothing
                                             Dim dependencyAudit As DismInfDependencyResult = Nothing
                                             Dim copyGraph As DismCopyInfGraph = Nothing
                                             Try
                                                 RejectReparseAncestors(New FileInfo(inf).Directory)
                                                 If (File.GetAttributes(inf) And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("INF path became a reparse point.")
                                                 fingerprint = FingerprintInf(inf)
                                                 details = ReadInfDetails(session, inf)
                                                 Dim related As New List(Of DismInfDetails)()
                                                 Dim group As List(Of DismDriverRecord) = Nothing
                                                 Dim originalName = Path.GetFileName(details.Package.OriginalFile)
                                                 If Not String.Equals(originalName, Path.GetFileName(inf), StringComparison.OrdinalIgnoreCase) Then Throw New InvalidDataException("External INF identity could not be confirmed.")
                                                 If byName.TryGetValue(originalName, group) Then
                                                     For Each installed In group
                                                         cancellation.ThrowIfCancellationRequested()
                                                         Dim item As DismInfDetails = Nothing
                                                         If Not cache.TryGetValue(installed.PublishedName, item) Then
                                                             item = ReadInfDetails(session, installed.PublishedName)
                                                             If Not DismDriverComparison.SameOriginal(installed, item.Package) OrElse Not DismDriverComparison.SameText(installed.Version, item.Package.Version) Then Throw New InvalidDataException("Installed INF metadata changed during comparison.")
                                                             cache.Add(installed.PublishedName, item)
                                                         End If
                                                         related.Add(item)
                                                     Next
                                                 End If
                                                 decision = DismDriverComparison.Evaluate(details, architecture, related.AsReadOnly())
                                                 If details.Package.SignatureCode = 2 Then
                                                     cancellation.ThrowIfCancellationRequested()
                                                     audit = DismCatalogTrust.AuditInf(inf, details.Package.Catalog)
                                                     If decision.Eligible AndAlso Not audit.Trusted Then decision = New DismInfDecision(audit.Status, audit.Detail, False)
                                                     If decision.Eligible AndAlso (architecture = 9UI OrElse architecture = 12UI) Then
                                                         Using packageLease = DismDriverPackageAudit.OpenAudit(inf, details.Package.Catalog, cancellation, progress)
                                                             packageAudit = packageLease.Result
                                                             If Not packageAudit.MatchesIdentity(Path.GetFileName(inf), fingerprint, audit.CatalogSha256) Then
                                                                 decision = New DismInfDecision("Package audit / review", "Selected INF/CAT trust or required package snapshot not established.", False)
                                                             Else
                                                                 dependencyAudit = DismInfDependencyAudit.Inspect(inf, architecture, packageAudit, cancellation, Path.Combine(target, "Windows", "INF"))
                                                                 dependencyAudit.RequireValid(dependencyAudit.CopyInfReferences.Count > 0)
                                                                 If dependencyAudit.CopyInfReferences.Count > 0 Then
                                                                     copyGraph = DismCopyInfGraph.Build(inf, details, packageLease, dependencyAudit, architecture, Path.Combine(target, "Windows", "INF"), Function(path) ReadInfDetails(session, path), cancellation)
                                                                     ValidateCopyGraphInventory(session, copyGraph, architecture, inventory, Path.Combine(target, "Windows", "INF"), cancellation)
                                                                 End If
                                                                 packageLease.CheckFileSet(cancellation)
                                                                 decision = New DismInfDecision(decision.Status, decision.Reason & " " & dependencyAudit.Summary() & If(copyGraph IsNot Nothing, " CopyINF: " & If(copyGraph Is Nothing, 0, copyGraph.Nodes.Count) & " reviewed packages.", If(packageAudit.UsesProjection, " Mixed OEM folder: only selected-CAT members will be copied to isolation.", "")), True)
                                                             End If
                                                         End Using
                                                     End If
                                                 End If
                                                 If Not String.Equals(FingerprintInf(inf), fingerprint, StringComparison.Ordinal) Then Throw New IOException("The INF changed during inspection.")
                                             Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is InvalidDataException OrElse TypeOf ex Is UnauthorizedAccessException OrElse TypeOf ex Is InvalidOperationException OrElse TypeOf ex Is ArgumentException OrElse TypeOf ex Is System.ComponentModel.Win32Exception
                                                 decision = New DismInfDecision("Read failed / review", ex.Message, False)
                                             End Try
                                             candidates.Add(New DismInfCandidate(inf, details, fingerprint, decision, audit, packageAudit, dependencyAudit, copyGraph))
                                         Next
                                         cancellation.ThrowIfCancellationRequested()
                                         MatchMount(LoadMountRecords(), current)
                                         completed = True
                                         Return New DismInfScanResult(architecture, source, candidates.AsReadOnly(), skipped)
                                     Finally
                                         Dim hr = DismCloseSession(session)
                                         If completed Then Check(hr, "DismCloseSession (INF comparison)")
                                     End Try
                                 End Function)
        End Function

        Friend Shared Function ReadOnlineInfDetails(publishedName As String) As DismInfDetails
            RequireAdministrator()
            Return WithLifecycle(Function()
                                     Dim session As UInteger
                                     Check(DismOpenSession("DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}", Nothing, Nothing, session), "DismOpenSession (test driver details)")
                                     Dim completed = False
                                     Try
                                         Dim result = ReadInfDetails(session, publishedName)
                                         completed = True
                                         Return result
                                     Finally
                                         Dim hr = DismCloseSession(session)
                                         If completed Then Check(hr, "DismCloseSession (test driver details)")
                                     End Try
                                 End Function)
        End Function
    End Class
End Namespace
