Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Security
Imports System.Security.AccessControl
Imports System.Security.Principal

Namespace IndependentDismGui
    ' Private, single-identity update state. A trusted installer must still
    ' choose the root and secure its parent chain against replacement.
    ' Never interpret this as permission to elevate from a user-writable path.
    Friend NotInheritable Class IndependentUpdateAccess
        Private Shared Function TrustedSids() As HashSet(Of SecurityIdentifier)
            Using identity = WindowsIdentity.GetCurrent()
                If identity.User Is Nothing Then Throw New SecurityException("Update identity unavailable.")
                Return New HashSet(Of SecurityIdentifier) From {identity.User, New SecurityIdentifier(WellKnownSidType.LocalSystemSid, Nothing), New SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, Nothing)}
            End Using
        End Function

        Private Shared Sub CheckPath(pathValue As String)
            If String.IsNullOrWhiteSpace(pathValue) OrElse Not Path.IsPathFullyQualified(pathValue) OrElse pathValue.StartsWith("\\", StringComparison.Ordinal) Then Throw New SecurityException("Update storage must be an absolute local path.")
            Dim volume As New DriveInfo(Path.GetPathRoot(pathValue))
            If volume.DriveType <> DriveType.Fixed OrElse Not String.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) Then Throw New SecurityException("Update storage requires local NTFS.")
        End Sub

        Private Shared Sub CheckSecurity(acl As FileSystemSecurity, protectedRoot As Boolean)
            Dim trusted = TrustedSids()
            If protectedRoot AndAlso Not acl.AreAccessRulesProtected Then Throw New SecurityException("Update state root must have an explicit protected DACL.")
            If Not acl.AreAccessRulesCanonical Then Throw New SecurityException("Noncanonical update storage DACL.")
            Dim owner = TryCast(acl.GetOwner(GetType(SecurityIdentifier)), SecurityIdentifier)
            If owner Is Nothing OrElse Not trusted.Contains(owner) Then Throw New SecurityException("Untrusted owner of update storage.")
            ' Reject even read-only extra allow rules. This deliberately
            ' restricts this storage to the current identity, SYSTEM, and
            ' local administrators; it is not a shared-installation policy.
            Dim descriptor As New RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0)
            If descriptor.DiscretionaryAcl Is Nothing OrElse descriptor.DiscretionaryAcl.Count = 0 Then Throw New SecurityException("Missing or empty update storage DACL.")
            Dim hasFullControl As Boolean = False
            For Each ace As GenericAce In descriptor.DiscretionaryAcl
                Dim common = TryCast(ace, CommonAce)
                If common Is Nothing OrElse common.IsCallback OrElse common.AceQualifier <> AceQualifier.AccessAllowed OrElse Not trusted.Contains(common.SecurityIdentifier) Then Throw New SecurityException("Unexpected ACE in update storage DACL.")
                If (common.AceFlags And AceFlags.InheritOnly) = 0 AndAlso (common.AccessMask And CInt(FileSystemRights.FullControl)) = CInt(FileSystemRights.FullControl) Then hasFullControl = True
            Next
            If Not hasFullControl Then Throw New SecurityException("Update storage lacks a trusted full-control rule.")
        End Sub

        Friend Shared Sub RequireDirectory(pathValue As String, Optional protectedRoot As Boolean = False)
            CheckPath(pathValue)
            Dim full = Path.GetFullPath(pathValue)
            CheckPath(full)
            Dim folder As New DirectoryInfo(full)
            If Not folder.Exists Then Throw New DirectoryNotFoundException(full)
            IndependentUpdatePayloadLease.CheckDirectory(folder)
            CheckSecurity(FileSystemAclExtensions.GetAccessControl(folder, AccessControlSections.Access Or AccessControlSections.Owner), protectedRoot)
        End Sub

        Friend Shared Sub RequireFile(pathValue As String)
            CheckPath(pathValue)
            Dim full = Path.GetFullPath(pathValue)
            CheckPath(full)
            Dim info As New FileInfo(full)
            If Not info.Exists Then Throw New FileNotFoundException("Update file missing.", full)
            If (info.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New SecurityException("Reparse point in update storage.")
            IndependentUpdatePayloadLease.CheckDirectory(info.Directory)
            CheckSecurity(FileSystemAclExtensions.GetAccessControl(info, AccessControlSections.Access Or AccessControlSections.Owner), False)
        End Sub

        Friend Shared Sub CreatePrivateRoot(pathValue As String)
            CheckPath(pathValue)
            Dim full = Path.GetFullPath(pathValue)
            CheckPath(full)
            If File.Exists(full) OrElse Directory.Exists(full) Then Throw New SecurityException("Update state root already exists.")
            Dim parent = New DirectoryInfo(Path.GetDirectoryName(full))
            If Not parent.Exists Then Throw New DirectoryNotFoundException(parent.FullName)
            IndependentUpdatePayloadLease.CheckDirectory(parent)
            Dim acl As New DirectorySecurity()
            acl.SetAccessRuleProtection(True, False)
            For Each sid In TrustedSids()
                acl.AddAccessRule(New FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit Or InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow))
            Next
            FileSystemAclExtensions.CreateDirectory(acl, full)
            RequireDirectory(full, True)
        End Sub
    End Class
End Namespace
