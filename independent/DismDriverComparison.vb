Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Linq

Namespace IndependentDismGui
    Friend NotInheritable Class DismInfDetails
        Public ReadOnly Property Package As DismDriverRecord
        Public ReadOnly Property ClassGuid As String
        Public ReadOnly Property Hardware As IReadOnlyDictionary(Of UInteger, IReadOnlyList(Of String))

        Public Sub New(package As DismDriverRecord, classGuid As String, hardware As IReadOnlyDictionary(Of UInteger, IReadOnlyList(Of String)))
            Me.Package = package
            Me.ClassGuid = classGuid
            Me.Hardware = hardware
        End Sub

        Public Function Ids(architecture As UInteger) As HashSet(Of String)
            Dim result As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim values As IReadOnlyList(Of String) = Nothing
            If Hardware.TryGetValue(architecture, values) Then
                For Each item In values
                    If Not String.IsNullOrWhiteSpace(item) Then result.Add(item.Trim())
                Next
            End If
            Return result
        End Function
    End Class

    Friend NotInheritable Class DismInfDecision
        Public ReadOnly Property Status As String
        Public ReadOnly Property Reason As String
        Public ReadOnly Property Eligible As Boolean

        Public Sub New(status As String, reason As String, eligible As Boolean)
            Me.Status = status
            Me.Reason = reason
            Me.Eligible = eligible
        End Sub
    End Class

    Friend NotInheritable Class DismInfCandidate
        Public ReadOnly Property InfPath As String
        Public ReadOnly Property Details As DismInfDetails
        Public ReadOnly Property Fingerprint As String
        Public ReadOnly Property Decision As DismInfDecision
        Public ReadOnly Property CatalogAudit As DismCatalogResult
        Public ReadOnly Property PackageAudit As DismPackageAuditResult
        Public ReadOnly Property DependencyAudit As DismInfDependencyResult
        Public ReadOnly Property CopyInfGraph As DismCopyInfGraph

        Public Sub New(path As String, details As DismInfDetails, fingerprint As String, decision As DismInfDecision, Optional audit As DismCatalogResult = Nothing, Optional packageAudit As DismPackageAuditResult = Nothing, Optional dependencyAudit As DismInfDependencyResult = Nothing, Optional copyInfGraph As DismCopyInfGraph = Nothing)
            InfPath = path
            Me.Details = details
            Me.Fingerprint = fingerprint
            Me.Decision = decision
            CatalogAudit = audit
            Me.PackageAudit = packageAudit
            Me.DependencyAudit = dependencyAudit
            Me.CopyInfGraph = copyInfGraph
        End Sub
    End Class

    Friend NotInheritable Class DismDriverComparison
        Public Shared Function SameText(a As String, b As String) As Boolean
            Return Not String.IsNullOrWhiteSpace(a) AndAlso Not String.IsNullOrWhiteSpace(b) AndAlso String.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)
        End Function

        Public Shared Function SameOriginal(a As DismDriverRecord, b As DismDriverRecord) As Boolean
            Return SameText(Path.GetFileName(a.OriginalFile), Path.GetFileName(b.OriginalFile))
        End Function

        Private Shared Function TryOrder(package As DismDriverRecord, ByRef buildDate As DateTime, ByRef versionParts As UInteger()) As Boolean
            versionParts = Nothing
            If Not DateTime.TryParseExact(package.DriverDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, buildDate) Then Return False
            If String.IsNullOrEmpty(package.Version) Then Return False
            Dim parts = package.Version.Split("."c)
            If parts.Length <> 4 Then Return False
            Dim parsed(3) As UInteger
            For i As Integer = 0 To 3
                If Not UInteger.TryParse(parts(i), NumberStyles.None, CultureInfo.InvariantCulture, parsed(i)) Then Return False
            Next
            versionParts = parsed
            Return True
        End Function

        Private Shared Function CompareVersion(a As UInteger(), b As UInteger()) As Integer
            For i As Integer = 0 To 3
                Dim difference = a(i).CompareTo(b(i))
                If difference <> 0 Then Return difference
            Next
            Return 0
        End Function

        Public Shared Function Evaluate(candidate As DismInfDetails, architecture As UInteger, related As IReadOnlyList(Of DismInfDetails)) As DismInfDecision
            If candidate Is Nothing OrElse candidate.Package Is Nothing Then Return New DismInfDecision("Unknown", "Driver metadata unavailable.", False)
            If architecture <> 0UI AndAlso architecture <> 9UI AndAlso architecture <> 12UI Then Return New DismInfDecision("Unknown architecture", "The target image architecture is unsupported or unverified.", False)
            Dim package = candidate.Package
            Dim ids = candidate.Ids(architecture)
            If ids.Count = 0 Then Return New DismInfDecision("Architecture / models", "No explicit hardware IDs for the selected image architecture.", False)
            Dim guidValue As Guid
            If String.IsNullOrWhiteSpace(package.Provider) OrElse String.IsNullOrWhiteSpace(package.ClassName) OrElse String.IsNullOrWhiteSpace(package.OriginalFile) OrElse Not Guid.TryParse(candidate.ClassGuid, guidValue) Then Return New DismInfDecision("Unknown identity", "Provider, original INF name or class GUID unavailable.", False)
            If package.InBox Then Return New DismInfDecision("Inbox", "Inbox packages are not selected for third-party integration.", False)
            If package.SignatureCode <> 2 Then Return New DismInfDecision("Signature review", "DISM did not report this package as signed.", False)
            Dim candidateDate As DateTime
            Dim candidateVersion As UInteger() = Nothing
            If Not TryOrder(package, candidateDate, candidateVersion) Then Return New DismInfDecision("Unknown version", "Driver date or numeric version unavailable.", False)
            If related Is Nothing Then Return New DismInfDecision("Not checked", "The image inventory is unavailable.", False)
            If related.Count = 0 Then Return New DismInfDecision("New INF family", "No installed package with the same original INF filename. Hardware overlap with other INF families is not ruled out.", True)

            Dim sameVersion As Boolean = False
            Dim newer As Boolean = False
            For Each existing In related
                If existing Is Nothing OrElse existing.Package Is Nothing Then Return New DismInfDecision("Review", "Installed INF details could not be read.", False)
                Dim other = existing.Package
                If Not SameOriginal(package, other) OrElse Not SameText(package.Provider, other.Provider) OrElse Not SameText(package.ClassName, other.ClassName) OrElse Not SameText(candidate.ClassGuid, existing.ClassGuid) Then Return New DismInfDecision("Identity conflict", "An installed package shares the INF filename but not its identity.", False)
                If Not ids.SetEquals(existing.Ids(architecture)) Then Return New DismInfDecision("Hardware ID changes", "The candidate and installed INF do not describe the same explicit target hardware IDs.", False)
                Dim oldDate As DateTime
                Dim oldVersion As UInteger() = Nothing
                If Not TryOrder(other, oldDate, oldVersion) Then Return New DismInfDecision("Unknown installed version", "An installed version could not be compared.", False)
                Dim dateOrder = candidateDate.CompareTo(oldDate)
                Dim versionOrder = CompareVersion(candidateVersion, oldVersion)
                If dateOrder < 0 OrElse versionOrder < 0 Then Return New DismInfDecision("Older / mixed", "An installed package has a later date or higher version.", False)
                If dateOrder = 0 AndAlso versionOrder = 0 Then
                    sameVersion = True
                Else
                    newer = True
                End If
            Next
            If sameVersion Then Return New DismInfDecision("Same date/version", "Matching metadata is already present; binary equivalence is not established.", False)
            If newer Then Return New DismInfDecision("Newer candidate", "Date/version are not lower and at least one is higher; original name, provider, class and explicit IDs match.", True)
            Return New DismInfDecision("Review", "No reliable version decision.", False)
        End Function
    End Class
End Namespace
