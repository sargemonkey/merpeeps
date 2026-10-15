using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Merpeeps.Core.Export;
using Merpeeps.Core.Model;
using Xunit;

namespace Merpeeps.Core.Tests;

public class WordExporterTests
{
    [Fact]
    public void EntityNameFormattingBecomesEditableWordRuns()
    {
        var export = WordExporter.Export(MerpeepsDocument.Load("erDiagram\n\"This **is** _Markdown_\"\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Assert.Contains(xml.Descendants(w + "r"), r => r.Element(w + "t")?.Value == "is" && r.Element(w + "rPr")?.Element(w + "b") is not null);
        Assert.Contains(xml.Descendants(w + "r"), r => r.Element(w + "t")?.Value == "Markdown" && r.Element(w + "rPr")?.Element(w + "i") is not null);
    }

    [Fact]
    public void DocumentUsesModernWordCompatibilitySoSavingDoesNotDowngradeEditableShapes()
    {
        var export = WordExporter.Export(MerpeepsDocument.Load("flowchart LR\nA[Start]\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var part = zip.GetEntry("word/settings.xml");
        Assert.NotNull(part);
        var xml = XDocument.Load(part.Open());
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Assert.Contains(xml.Descendants(w + "compatSetting"), e =>
            (string?)e.Attribute(w + "name") == "compatibilityMode" && (string?)e.Attribute(w + "val") == "15");
    }

    [Fact]
    public void NestedGroupsUseTheWordGroupShapeElementRatherThanAnIgnoredTopLevelGroup()
    {
        var export = WordExporter.Export(MerpeepsDocument.Load("flowchart LR\nsubgraph G[Group]\nA[Start]\nend\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace wpg = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";
        Assert.DoesNotContain(xml.Descendants(wpg + "wgp"), group =>
            group.Parent?.Name == wpg + "wgp" || group.Parent?.Name == wpg + "grpSp");
        Assert.Contains(xml.Descendants(), e => e.Name == wpg + "grpSp");
    }

    [Fact]
    public void ExportPreservesSourceCoordinatesAndStylesAndKeepsExactSavedBends()
    {
        const string source = "---\nx-merpeeps:\n  spec: 1\n  layout:\n    nodes:\n      A: {x: 20, y: 30, w: 160, h: 56}\n      B: {x: 360, y: 30, w: 160, h: 56}\n    edges:\n      \"A->B#0\":\n        waypoints: [[200, 150], [340, 150]]\n  style:\n    nodes:\n      A: {fill: '#EFF6FF', stroke: '#2563EB', text: '#1E3A8A'}\n---\nflowchart LR\nA[Editable] --> B[Target]\n";
        var model = MerpeepsDocument.Load(source);
        var before = MerpeepsDocument.SavePositions(source, model);
        var export = WordExporter.Export(model);
        Assert.Equal(before, MerpeepsDocument.SavePositions(source, model));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        Assert.Contains(xml.Descendants(a + "srgbClr"), e => (string?)e.Attribute("val") == "EFF6FF");
        Assert.Contains(xml.Descendants(a + "pt"), e => (string?)e.Attribute("y") == "609600");
    }

    [Fact]
    public void NestedContainersKeepTheirNativeMemberGroupsTogether()
    {
        var export = WordExporter.Export(MerpeepsDocument.Load("flowchart LR\nsubgraph Outer[Outer]\nsubgraph Inner[Inner]\nA[Contained]\nend\nB[Sibling]\nend\nA --> B\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace wpg = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var outer = Assert.Single(xml.Descendants(wpg + "wgp"), g => (string?)g.Element(wpg + "cNvPr")?.Attribute("name") == "Outer");
        Assert.Contains(outer.Descendants(w + "t"), t => t.Value == "Contained");
        Assert.Contains(outer.Descendants(w + "t"), t => t.Value == "Sibling");
    }

    [Fact]
    public void RelationshipsConnectToNativeNodeBodiesRatherThanBeingUnattachedLines()
    {
        var export = WordExporter.Export(MerpeepsDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
        var connector = Assert.Single(xml.Descendants(wps + "cNvCnPr"));
        Assert.NotNull(connector.Element(a + "stCxn"));
        Assert.NotNull(connector.Element(a + "endCxn"));
        var ids = xml.Descendants(wps + "cNvPr").Select(e => (string?)e.Attribute("id")).ToHashSet();
        Assert.Contains((string?)connector.Element(a + "stCxn")!.Attribute("id"), ids);
        Assert.Contains((string?)connector.Element(a + "endCxn")!.Attribute("id"), ids);
    }

    [Theory]
    [InlineData(NodeShape.Cylinder)]
    [InlineData(NodeShape.Rhombus)]
    [InlineData(NodeShape.DoubleCircle)]
    [InlineData(NodeShape.Subroutine)]
    public void SupportedFlowchartShapesStayEditableWithoutRasterization(NodeShape shape)
    {
        var model = MerpeepsDocument.Load("flowchart LR\nA[Editable]\n");
        model.Nodes.Single().Shape = shape;
        var export = WordExporter.Export(model);
        using var document = WordprocessingDocument.Open(new MemoryStream(export.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
        Assert.Empty(document.MainDocumentPart!.ImageParts);
    }

    [Fact]
    public void UnsupportedFamiliesAreRejectedInsteadOfExportedAsPicturesOrPartialDiagrams()
    {
        var model = MerpeepsDocument.Load("sequenceDiagram\nClient->>Server: Request\n");
        Assert.Throws<NotSupportedException>(() => WordExporter.Export(model));
    }

    [Theory]
    [InlineData("stateDiagram-v2\n[*] --> Ready\nReady --> Done : finish\nDone --> [*]\n", "Ready")]
    [InlineData("classDiagram\nclass Invoice {\n+int id\n+save()\n}\nInvoice ..> Service : uses\nclass Service\n", "Invoice")]
    [InlineData("erDiagram\nCUSTOMER ||--o{ ORDER : places\nCUSTOMER {\nint id PK\nstring name\n}\nORDER {\nint id PK\n}\n", "CUSTOMER")]
    public void GraphFamiliesExportEditableLabelsAndNativeRelationshipGeometry(string source, string label)
    {
        var export = WordExporter.Export(MerpeepsDocument.Load(source));
        using var document = WordprocessingDocument.Open(new MemoryStream(export.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
        Assert.Contains(document.MainDocumentPart!.Document!.Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>(),
            t => t.Text?.Contains(label, StringComparison.Ordinal) == true);
        Assert.Empty(document.MainDocumentPart!.ImageParts);
    }

    [Fact]
    public void NodeBodiesAndLabelsRemainGroupedNativeObjects()
    {
        var export = WordExporter.Export(MerpeepsDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace wpg = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Assert.Contains(xml.Descendants(wpg + "wgp"), group =>
            group.Descendants(w + "t").Any(t => t.Value == "Start"));
    }

    [Fact]
    public void FlowchartExportsSchemaValidNativeShapesAndEditableTextWithoutPictures()
    {
        var model = MerpeepsDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n");
        var export = WordExporter.Export(model);
        using var stream = new MemoryStream(export.Document);
        using var document = WordprocessingDocument.Open(stream, false);
        var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).ToArray();
        Assert.Empty(errors.Select(e => $"{e.Description}: {e.Path?.XPath}"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
        Assert.True(xml.Descendants(wps + "wsp").Count() >= 5);
        Assert.Contains(xml.Descendants(w + "t"), e => e.Value == "Start");
        Assert.Contains(xml.Descendants(w + "t"), e => e.Value == "Finish");
    }
}
