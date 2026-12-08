using System.IO.Compression;
using System.Globalization;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Merpie.Core.Export;
using Merpie.Core.Model;
using Xunit;

namespace Merpie.Core.Tests;

public class PowerPointExporterTests
{
    [Fact]
    public void NonOrthogonalManualRouteKeepsItsExactEditablePathAndReportsDetachedEndpoints()
    {
        var model = MerpieDocument.Load("flowchart LR\nA[First] -.-> B[Second]\n");
        model.Nodes[0].X = 20; model.Nodes[0].Y = 30; model.Nodes[0].Width = 120; model.Nodes[0].Height = 50;
        model.Nodes[1].X = 380; model.Nodes[1].Y = 130; model.Nodes[1].Width = 120; model.Nodes[1].Height = 50;
        model.EdgeWaypoints[model.Edges[0].Key] = [new(240, 71), new(240, 155)];
        var before = MerpieDocument.SavePositions("flowchart LR\nA[First] -.-> B[Second]\n", model);
        var result = PowerPointExporter.Export(model);
        using var zip = new ZipArchive(new MemoryStream(result.Document));
        var xml = XDocument.Load(zip.GetEntry("ppt/slides/slide1.xml")!.Open());
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        Assert.Empty(xml.Descendants(p + "cxnSp"));
        var freeform = Assert.Single(xml.Descendants(p + "sp"), s => s.Element(p + "spPr")?.Element(a + "custGeom") is not null);
        Assert.Equal(new[] { (0L, 0L), (952500L, 95250L), (952500L, 895350L), (2286000L, 895350L) },
            freeform.Descendants(a + "path").Single().Descendants(a + "pt")
                .Select(point => ((long)point.Attribute("x")!, (long)point.Attribute("y")!)));
        Assert.NotNull(freeform.Descendants(a + "tailEnd").SingleOrDefault());
        Assert.Equal("dash", (string?)freeform.Descendants(a + "prstDash").Single().Attribute("val"));
        Assert.Contains(result.Warnings, warning => warning.Contains("freeform", StringComparison.Ordinal) &&
            warning.Contains("will not auto-follow", StringComparison.Ordinal));
        Assert.Contains("freeform", (string?)freeform.Element(p + "nvSpPr")!.Element(p + "cNvPr")!.Attribute("descr"));
        Assert.Equal(before, MerpieDocument.SavePositions("flowchart LR\nA[First] -.-> B[Second]\n", model));
        using var document = PresentationDocument.Open(new MemoryStream(result.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
        Assert.Empty(document.PresentationPart!.SlideParts.Single().ImageParts);
    }

    [Fact]
    public void LinkedPresetRoutesPreserveBendsAcrossEveryAxisAndDirectionIncludingOvershoots()
    {
        var routes = new[]
        {
            new[] { (0d, 0d), (300d, 0d), (300d, 200d) },
            new[] { (0d, 0d), (100d, 0d), (100d, 200d), (300d, 200d) },
            new[] { (0d, 0d), (100d, 0d), (100d, 120d), (300d, 120d), (300d, 200d) },
            new[] { (0d, 0d), (100d, 0d), (100d, 120d), (250d, 120d), (250d, 200d), (300d, 200d) },
            new[] { (0d, 0d), (-100d, 0d), (-100d, 200d), (300d, 200d) },
        };
        foreach (var route in routes)
        foreach (var vertical in new[] { false, true })
        foreach (var xSign in new[] { -1, 1 })
        foreach (var ySign in new[] { -1, 1 })
        {
            var points = route.Select(point => new DiagramPoint(
                (vertical ? point.Item2 : point.Item1) * xSign, (vertical ? point.Item1 : point.Item2) * ySign)).ToArray();
            var model = MerpieDocument.Load("flowchart LR\nA --> B\n");
            var first = points[1]; var last = points[^1]; var prior = points[^2];
            var from = model.Nodes[0]; var to = model.Nodes[1];
            from.Width = from.Height = to.Width = to.Height = 20;
            from.X = -10 - Math.Sign(first.X) * 10; from.Y = -10 - Math.Sign(first.Y) * 10;
            to.X = last.X - 10 + Math.Sign(last.X - prior.X) * 10;
            to.Y = last.Y - 10 + Math.Sign(last.Y - prior.Y) * 10;
            model.EdgeWaypoints[model.Edges[0].Key] = points.Skip(1).SkipLast(1).ToArray();
            var result = PowerPointExporter.Export(model);
            using var zip = new ZipArchive(new MemoryStream(result.Document));
            var xml = XDocument.Load(zip.GetEntry("ppt/slides/slide1.xml")!.Open());
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            var connector = Assert.Single(xml.Descendants(p + "cxnSp"));
            var rendered = PresetRoute(connector);
            Assert.Equal(points.Length, rendered.Length);
            for (var i = 0; i < points.Length; i++)
            {
                Assert.InRange(Math.Abs((rendered[i].X - rendered[0].X) / 9525 - points[i].X), 0, .01);
                Assert.InRange(Math.Abs((rendered[i].Y - rendered[0].Y) / 9525 - points[i].Y), 0, .01);
            }
            Assert.Empty(result.Warnings);
        }
    }

    private static (double X, double Y)[] PresetRoute(XElement connector)
    {
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var properties = connector.Element(p + "spPr")!;
        var geometry = properties.Element(a + "prstGeom")!;
        var values = geometry.Descendants(a + "gd").Select(e =>
            double.Parse(e.Attribute("fmla")!.Value["val ".Length..], CultureInfo.InvariantCulture) / 100000).ToArray();
        var route = geometry.Attribute("prst")!.Value switch
        {
            "bentConnector2" => new[] { (0d, 0d), (1d, 0d), (1d, 1d) },
            "bentConnector3" => [(0d, 0d), (values[0], 0d), (values[0], 1d), (1d, 1d)],
            "bentConnector4" => [(0d, 0d), (values[0], 0d), (values[0], values[1]), (1d, values[1]), (1d, 1d)],
            "bentConnector5" => [(0d, 0d), (values[0], 0d), (values[0], values[1]), (values[2], values[1]), (values[2], 1d), (1d, 1d)],
            _ => throw new Exception("Expected a native bent connector."),
        };
        var transform = properties.Element(a + "xfrm")!;
        var width = (double)transform.Element(a + "ext")!.Attribute("cx")!;
        var height = (double)transform.Element(a + "ext")!.Attribute("cy")!;
        var x = (double)transform.Element(a + "off")!.Attribute("x")!;
        var y = (double)transform.Element(a + "off")!.Attribute("y")!;
        var angle = ((double?)transform.Attribute("rot") ?? 0) / 60000 * Math.PI / 180;
        return route.Select(point =>
        {
            var u = (bool?)transform.Attribute("flipH") == true ? 1 - point.Item1 : point.Item1;
            var v = (bool?)transform.Attribute("flipV") == true ? 1 - point.Item2 : point.Item2;
            var dx = (u - .5) * width; var dy = (v - .5) * height;
            return (x + width / 2 + dx * Math.Cos(angle) - dy * Math.Sin(angle),
                y + height / 2 + dx * Math.Sin(angle) + dy * Math.Cos(angle));
        }).ToArray();
    }

    [Fact]
    public void OrthogonalManualRouteUsesAnAdjustedLinkedConnectorThatPowerPointCanOpen()
    {
        const string source = "---\nx-merpie:\n  spec: 1\n  layout:\n    nodes:\n      A: {x: 20, y: 30, w: 120, h: 50}\n      B: {x: 380, y: 130, w: 120, h: 50}\n    edges:\n      \"A->B#0\": {waypoints: [[240, 55], [240, 155]]}\n---\nflowchart LR\nA[First] --> B[Second]\n";
        var result = PowerPointExporter.Export(MerpieDocument.Load(source));
        using var zip = new ZipArchive(new MemoryStream(result.Document));
        var xml = XDocument.Load(zip.GetEntry("ppt/slides/slide1.xml")!.Open());
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var connector = Assert.Single(xml.Descendants(p + "cxnSp"));
        Assert.Null(connector.Element(p + "spPr")!.Element(a + "custGeom"));
        var geometry = connector.Element(p + "spPr")!.Element(a + "prstGeom");
        Assert.Equal("bentConnector3", (string?)geometry?.Attribute("prst"));
        Assert.Equal("val 41667", (string?)geometry?.Descendants(a + "gd").Single().Attribute("fmla"));
        Assert.Single(connector.Descendants(a + "stCxn"));
        Assert.Single(connector.Descendants(a + "endCxn"));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void SavedBendsPaletteAndMixedStyleRunsSurviveWithoutChangingTheSource()
    {
        const string source = "---\nx-merpie:\n  spec: 1\n  layout:\n    nodes:\n      A: {x: 20, y: 30, w: 160, h: 56}\n      B: {x: 360, y: 30, w: 160, h: 56}\n    edges:\n      \"A->B#0\":\n        waypoints: [[200, 150], [340, 150]]\n  style:\n    nodes:\n      A: {fill: '#EFF6FF', text: '#1E3A8A'}\n---\nflowchart LR\nA[Start] --> B[Finish]\n";
        var model = MerpieDocument.Load(source);
        var before = MerpieDocument.SavePositions(source, model);
        using var document = PresentationDocument.Open(new MemoryStream(PowerPointExporter.Export(model).Document), false);
        var slide = document.PresentationPart!.SlideParts.Single().Slide!;
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var xml = XDocument.Parse(slide.OuterXml);
        Assert.Contains(xml.Descendants(a + "pt"), point => (string?)point.Attribute("y") == "609600");
        Assert.Contains(xml.Descendants(a + "srgbClr"), color => (string?)color.Attribute("val") == "EFF6FF");
        Assert.Contains(xml.Descendants(a + "srgbClr"), color => (string?)color.Attribute("val") == "1E3A8A");
        Assert.Equal(before, MerpieDocument.SavePositions(source, model));

        var entity = PowerPointExporter.Export(MerpieDocument.Load("erDiagram\n\"This **is** _Markdown_\"\n"));
        using var styled = PresentationDocument.Open(new MemoryStream(entity.Document), false);
        var styledXml = XDocument.Parse(styled.PresentationPart!.SlideParts.Single().Slide!.OuterXml);
        Assert.Contains(styledXml.Descendants(a + "r"), run => run.Element(a + "t")?.Value == "is" &&
            (string?)run.Element(a + "rPr")?.Attribute("b") == "true");
        Assert.Contains(styledXml.Descendants(a + "r"), run => run.Element(a + "t")?.Value == "Markdown" &&
            (string?)run.Element(a + "rPr")?.Attribute("i") == "true");
    }

    [Fact]
    public void StrongSlideDownscalingIsReportedRatherThanSilentlyProducingUnreadableText()
    {
        var model = MerpieDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n");
        model.Nodes[1].X = 6000;
        Assert.NotEmpty(PowerPointExporter.Export(model).Warnings);
    }

    [Fact]
    public void SimpleNodeLabelIsInsideItsFilledNativeShapeNotASeparateTransparentOverlay()
    {
        var result = PowerPointExporter.Export(MerpieDocument.Load("flowchart LR\nA[Start]\n"));
        using var zip = new ZipArchive(new MemoryStream(result.Document));
        var xml = XDocument.Load(zip.GetEntry("ppt/slides/slide1.xml")!.Open());
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var node = Assert.Single(xml.Descendants(p + "sp"), s => s.Descendants(a + "t").Any(t => t.Value == "Start"));
        Assert.NotNull(node.Element(p + "spPr")?.Element(a + "solidFill"));
        Assert.NotNull(node.Element(p + "txBody"));
    }

    [Theory]
    [InlineData("stateDiagram-v2\n[*] --> Ready\nReady --> Done : finish\nDone --> [*]\n", "Ready")]
    [InlineData("classDiagram\nclass Invoice {\n+int id\n+save()\n}\nInvoice ..> Service : uses\nclass Service\n", "Invoice")]
    [InlineData("erDiagram\nCUSTOMER ||--o{ ORDER : places\nCUSTOMER {\nint id PK\nstring name\n}\nORDER {\nint id PK\n}\n", "CUSTOMER")]
    [InlineData("flowchart LR\nsubgraph Outer[Outer]\nsubgraph Inner[Inner]\nA[Start] --> B[(Database)]\nend\nend\n", "Start")]
    public void AllSupportedFamiliesKeepNativeLabelsGroupsAndValidSchema(string source, string expectedText)
    {
        var model = MerpieDocument.Load(source);
        var before = MerpieDocument.SavePositions(source, model);
        var result = PowerPointExporter.Export(model);
        using var document = PresentationDocument.Open(new MemoryStream(result.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
        var slide = Assert.Single(document.PresentationPart!.SlideParts);
        Assert.Contains(slide.Slide!.Descendants<DocumentFormat.OpenXml.Drawing.Text>(), t => t.Text == expectedText);
        Assert.NotEmpty(slide.Slide.Descendants<DocumentFormat.OpenXml.Presentation.GroupShape>());
        var xml = XDocument.Parse(slide.Slide.OuterXml);
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        Assert.All(xml.Descendants(p + "cxnSp"), connector =>
        {
            Assert.Null(connector.Element(p + "spPr")!.Element(a + "custGeom"));
            Assert.NotNull(connector.Element(p + "spPr")!.Element(a + "prstGeom"));
        });
        Assert.Empty(slide.ImageParts);
        Assert.Equal(before, MerpieDocument.SavePositions(source, model));
    }

    [Fact]
    public void UnknownModelsAreRejectedWithoutSilentImageFallback()
    {
        var model = new DiagramModel { Kind = "unknownDiagram" };
        Assert.False(PowerPointExporter.Supports(model));
        Assert.Throws<NotSupportedException>(() => PowerPointExporter.Export(model));
    }

    [Fact]
    public void EveryCatalogFamilyAndDialectExportsSchemaValidNativeSlidesWithoutPictures()
    {
        var context = new GanttEvaluationContext(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        foreach (var family in MermaidDiagramCatalog.Families)
        foreach (var dialect in family.Dialects)
        {
            var empty = MermaidDiagramCatalog.CreateEmpty(family.Id, dialect.Id).Model;
            Assert.True(PowerPointExporter.Supports(empty), $"Expected PowerPoint support for empty {dialect.Id}");
            using (var emptyDoc = PresentationDocument.Open(new MemoryStream(PowerPointExporter.Export(empty, evaluationContext: context).Document), false))
            {
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(emptyDoc)
                    .Select(e => $"{dialect.Id} (empty): {e.Description} at {e.Path?.XPath}"));
                Assert.Empty(Assert.Single(emptyDoc.PresentationPart!.SlideParts).ImageParts);
            }

            var source = WordExporterTests.AllFamilySample(family.Id, dialect.Directive);
            var populated = MerpieDocument.Load(source);
            var before = MerpieDocument.Save(source, populated);
            Assert.True(PowerPointExporter.Supports(populated), $"Expected PowerPoint support for {dialect.Id}");
            var exported = PowerPointExporter.Export(populated, evaluationContext: context);
            using var doc = PresentationDocument.Open(new MemoryStream(exported.Document), false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc)
                .Select(e => $"{dialect.Id}: {e.Description} at {e.Path?.XPath}"));
            var slide = Assert.Single(doc.PresentationPart!.SlideParts);
            Assert.Empty(slide.ImageParts);
            Assert.Contains(slide.Slide!.Descendants<DocumentFormat.OpenXml.Drawing.Text>(),
                t => !string.IsNullOrWhiteSpace(t.Text));
            var xml = XDocument.Parse(slide.Slide.OuterXml);
            Assert.All(xml.Descendants(p + "cxnSp"), connector =>
            {
                Assert.Null(connector.Element(p + "spPr")!.Element(a + "custGeom"));
                Assert.NotNull(connector.Element(p + "spPr")!.Element(a + "prstGeom"));
            });
            Assert.Equal(before, MerpieDocument.Save(source, populated));
        }
    }

    [Fact]
    public void EveryFlowchartShapeRemainsNative()
    {
        foreach (var shape in Enum.GetValues<NodeShape>())
        {
            var model = MerpieDocument.Load("flowchart LR\nA[Editable]\n");
            model.Nodes[0].Shape = shape;
            var result = PowerPointExporter.Export(model);
            using var document = PresentationDocument.Open(new MemoryStream(result.Document), false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
            Assert.Empty(Assert.Single(document.PresentationPart!.SlideParts).ImageParts);
        }
    }

    [Fact]
    public void FlowchartExportsNativeSlideShapesTextAndEndpointConnectorsWithoutPictures()
    {
        var result = PowerPointExporter.Export(MerpieDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n"));
        using var document = PresentationDocument.Open(new MemoryStream(result.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document)
            .Select(e => $"{e.Description} at {e.Path?.XPath}"));
        var slide = Assert.Single(document.PresentationPart!.SlideParts);
        Assert.Empty(slide.ImageParts);
        Assert.NotNull(slide.SlideLayoutPart?.SlideMasterPart?.ThemePart);
        using var zip = new ZipArchive(new MemoryStream(result.Document));
        var xml = XDocument.Load(zip.GetEntry("ppt/slides/slide1.xml")!.Open());
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        Assert.Contains(xml.Descendants(a + "t"), t => t.Value == "Start");
        Assert.Contains(xml.Descendants(a + "t"), t => t.Value == "Finish");
        var connector = Assert.Single(xml.Descendants(p + "cxnSp"));
        Assert.Single(connector.Descendants(a + "stCxn"));
        Assert.Single(connector.Descendants(a + "endCxn"));
        var ids = xml.Descendants(p + "cNvPr").Select(e => (string?)e.Attribute("id")).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(connector.Descendants().Where(e => e.Name == a + "stCxn" || e.Name == a + "endCxn"),
            endpoint => Assert.Contains((string?)endpoint.Attribute("id"), ids));
        Assert.DoesNotContain(xml.Descendants(), e => e.Name == p + "pic");
    }
}
