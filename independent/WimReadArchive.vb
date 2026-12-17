Option Strict On
Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Text
Imports System.Globalization

Namespace IndependentDismGui
    ' Hold every part without write/delete sharing until the operation ends.
    Friend NotInheritable Class WimReadArchive
        Implements IDisposable

        Friend Structure ArchiveHeader
            Public Version As UInteger
            Public ArchiveId As String
            Public PartNumber As Integer
            Public TotalParts As Integer
            Public ImageCount As UInteger
            Public BootIndex As UInteger?
        End Structure

        Private ReadOnly held As New List(Of FileStream)()
        Private ReadOnly names As New List(Of String)()
        Public ReadOnly Property ImageCount As Integer
        Public ReadOnly Property BootIndex As UInteger?
        Public ReadOnly Property Paths As IReadOnlyList(Of String)
            Get
                Return names.AsReadOnly()
            End Get
        End Property

        Public Sub New(image As String)
            Dim firstPath = Path.GetFullPath(image)
            Try
                Dim first = OpenPart(firstPath)
                If first.PartNumber <> 1 Then Throw New InvalidDataException("Select the first SWM part, for example install.swm.")
                If first.TotalParts < 1 OrElse first.TotalParts > 256 Then Throw New InvalidDataException("Unsupported SWM part count (maximum 256).")
                ImageCount = ValidateImageCount(first.ImageCount)
                BootIndex = first.BootIndex
                If first.TotalParts > 1 Then
                    If Not String.Equals(Path.GetExtension(firstPath), ".swm", StringComparison.OrdinalIgnoreCase) Then Throw New InvalidDataException("Split images must use the SWM first-part filename.")
                    Dim stem = Path.Combine(Path.GetDirectoryName(firstPath), Path.GetFileNameWithoutExtension(firstPath))
                    For partIndex As Integer = 2 To first.TotalParts
                        Dim filename = stem & partIndex.ToString(CultureInfo.InvariantCulture) & Path.GetExtension(firstPath)
                        Dim nextPart = OpenPart(filename)
                        If nextPart.PartNumber <> partIndex OrElse nextPart.TotalParts <> first.TotalParts OrElse nextPart.Version <> first.Version OrElse Not String.Equals(nextPart.ArchiveId, first.ArchiveId, StringComparison.Ordinal) Then
                            Throw New InvalidDataException("SWM part does not belong to the selected set: " & filename)
                        End If
                    Next
                End If
            Catch
                Dispose()
                Throw
            End Try
        End Sub

        Private Function OpenPart(filename As String) As ArchiveHeader
            Dim stream As FileStream
            Try
                stream = New FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read)
            Catch ex As FileNotFoundException
                Throw New FileNotFoundException("Required WIM/SWM part is missing: " & filename, filename, ex)
            End Try
            held.Add(stream)
            names.Add(filename)
            Return ReadHeader(stream)
        End Function

        Friend Shared Function ReadHeader(source As Stream) As ArchiveHeader
            If source.Length < 48 Then Throw New InvalidDataException("Truncated WIM header.")
            source.Position = 0
            Using reader As New BinaryReader(source, Encoding.UTF8, True)
                If BitConverter.ToString(reader.ReadBytes(8)) <> "4D-53-57-49-4D-00-00-00" Then Throw New InvalidDataException("Unsupported WIM header.")
                Dim headerSize = reader.ReadUInt32()
                If headerSize < 48UI OrElse CLng(headerSize) > source.Length Then Throw New InvalidDataException("Invalid WIM header length.")
                Dim version = reader.ReadUInt32()
                source.Position = 24
                Dim archiveId = Convert.ToHexString(reader.ReadBytes(16))
                Dim partNumber = CInt(reader.ReadUInt16())
                Dim total = CInt(reader.ReadUInt16())
                Dim count = reader.ReadUInt32()
                Dim boot As UInteger? = Nothing
                ' Microsoft WIM header boot index, offset 0x78. Retain the
                ' existing abbreviated-header policy for read-only inventory.
                If headerSize >= 124UI Then
                    source.Position = &H78
                    boot = reader.ReadUInt32()
                End If
                Return New ArchiveHeader With {.Version = version, .ArchiveId = archiveId, .PartNumber = partNumber, .TotalParts = total, .ImageCount = count, .BootIndex = boot}
            End Using
        End Function

        Friend Shared Function ValidateImageCount(count As UInteger) As Integer
            If count = 0UI OrElse count > 100000UI Then Throw New InvalidDataException("Unexpected WIM image count.")
            Return CInt(count)
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            For i As Integer = held.Count - 1 To 0 Step -1
                held(i).Dispose()
            Next
            held.Clear()
        End Sub
    End Class
End Namespace
