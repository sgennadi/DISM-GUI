Option Strict On
Imports System.Collections.Generic

Namespace IndependentDismGui
    Friend NotInheritable Class WimDirectoryEntry
        Public ReadOnly Property Name As String
        Public ReadOnly Property FullPath As String
        Public ReadOnly Property IsDirectory As Boolean
        Public ReadOnly Property IsReparsePoint As Boolean
        Public ReadOnly Property Attributes As Integer
        Public ReadOnly Property ReparseTag As Integer
        Public ReadOnly Property DefaultSize As Long?
        Public ReadOnly Property StoredSha1 As String
        Public ReadOnly Property NamedStreams As Integer?
        Public ReadOnly Property SizeText As String
            Get
                Return If(DefaultSize.HasValue, DefaultSize.GetValueOrDefault().ToString(System.Globalization.CultureInfo.InvariantCulture), "")
            End Get
        End Property

        Public Sub New(name As String, fullPath As String, directory As Boolean, reparse As Boolean, Optional attributes As Integer = 0, Optional reparseTag As Integer = 0, Optional defaultSize As Long? = Nothing, Optional storedSha1 As String = Nothing, Optional namedStreams As Integer? = Nothing)
            Me.Name = name
            Me.FullPath = fullPath
            IsDirectory = directory
            IsReparsePoint = reparse
            Me.Attributes = attributes
            Me.ReparseTag = reparseTag
            Me.DefaultSize = defaultSize
            Me.StoredSha1 = storedSha1
            Me.NamedStreams = namedStreams
        End Sub

        Public ReadOnly Property Kind As String
            Get
                If IsReparsePoint Then Return If(IsDirectory, "Directory reparse point", "File reparse point")
                Return If(IsDirectory, "Directory", "File")
            End Get
        End Property
    End Class

    Friend NotInheritable Class WimDirectoryListing
        Public ReadOnly Property Entries As IReadOnlyList(Of WimDirectoryEntry)
        Public ReadOnly Property Truncated As Boolean

        Public Sub New(entries As IReadOnlyList(Of WimDirectoryEntry), truncated As Boolean)
            Me.Entries = entries
            Me.Truncated = truncated
        End Sub
    End Class
End Namespace
