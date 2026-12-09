Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Xml
Imports System.Xml.Linq

Namespace IndependentDismGui
    Friend NotInheritable Class WimMetadata
        Public Shared Function Parse(xml As String) As IReadOnlyList(Of ImageIndex)
            Dim settings As New XmlReaderSettings With {
                .DtdProcessing = DtdProcessing.Prohibit,
                .XmlResolver = Nothing,
                .MaxCharactersInDocument = 33554432
            }
            Dim result As New List(Of ImageIndex)
            Using source As New StringReader(xml)
                Using reader = XmlReader.Create(source, settings)
                    Dim document = XDocument.Load(reader)
                    If document.Root Is Nothing OrElse document.Root.Name <> XName.Get("WIM") Then Throw New InvalidDataException("Invalid WIM XML root.")
                    Dim seen As New HashSet(Of Integer)
                    For Each element In document.Root.Elements("IMAGE")
                        Dim index As Integer
                        If Not Integer.TryParse(CStr(element.Attribute("INDEX")), index) OrElse index < 1 OrElse Not seen.Add(index) Then Throw New InvalidDataException("Invalid or duplicate WIM index.")
                        Dim windows = element.Element("WINDOWS")
                        Dim version = If(windows Is Nothing, Nothing, windows.Element("VERSION"))
                        result.Add(New ImageIndex With {
                            .Index = index,
                            .Name = CStr(element.Element("NAME")),
                            .Description = CStr(element.Element("DESCRIPTION")),
                            .Architecture = If(windows Is Nothing, Nothing, CStr(windows.Element("ARCH"))),
                            .Edition = If(windows Is Nothing, Nothing, CStr(windows.Element("EDITIONID"))),
                            .Build = If(version Is Nothing, Nothing, CStr(version.Element("BUILD"))),
                            .TotalBytes = CStr(element.Element("TOTALBYTES")),
                            .FileCount = CStr(element.Element("FILECOUNT"))
                        })
                    Next
                End Using
            End Using
            Return result.AsReadOnly()
        End Function
    End Class

    Friend NotInheritable Class ImageIndex
        Public Property Index As Integer
        Public Property Name As String
        Public Property Description As String
        Public Property Architecture As String
        Public Property Edition As String
        Public Property Build As String
        Public Property TotalBytes As String
        Public Property FileCount As String
    End Class
End Namespace
