using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Merpie.Core.Export;
using Merpie.Core.Model;
using Xunit;

namespace Merpie.Core.Tests;

public class WordExporterTests
{
    [Fact]
    public void EntityNameFormattingBecomesEditableWordRuns()
    {
        var export = WordExporter.Export(MerpieDocument.Load("erDiagram\n\"This **is** _Markdown_\"\n"));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Assert.Contains(xml.Descendants(w + "r"), r => r.Element(w + "t")?.Value == "is" && r.Element(w + "rPr")?.Element(w + "b") is not null);
        Assert.Contains(xml.Descendants(w + "r"), r => r.Element(w + "t")?.Value == "Markdown" && r.Element(w + "rPr")?.Element(w + "i") is not null);
    }

    [Fact]
    public void DocumentUsesModernWordCompatibilitySoSavingDoesNotDowngradeEditableShapes()
    {
        var export = WordExporter.Export(MerpieDocument.Load("flowchart LR\nA[Start]\n"));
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
        var export = WordExporter.Export(MerpieDocument.Load("flowchart LR\nsubgraph G[Group]\nA[Start]\nend\n"));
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
        const string source = "---\nx-merpie:\n  spec: 1\n  layout:\n    nodes:\n      A: {x: 20, y: 30, w: 160, h: 56}\n      B: {x: 360, y: 30, w: 160, h: 56}\n    edges:\n      \"A->B#0\":\n        waypoints: [[200, 150], [340, 150]]\n  style:\n    nodes:\n      A: {fill: '#EFF6FF', stroke: '#2563EB', text: '#1E3A8A'}\n---\nflowchart LR\nA[Editable] --> B[Target]\n";
        var model = MerpieDocument.Load(source);
        var before = MerpieDocument.SavePositions(source, model);
        var export = WordExporter.Export(model);
        Assert.Equal(before, MerpieDocument.SavePositions(source, model));
        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        Assert.Contains(xml.Descendants(a + "srgbClr"), e => (string?)e.Attribute("val") == "EFF6FF");
        Assert.Contains(xml.Descendants(a + "pt"), e => (string?)e.Attribute("y") == "609600");
    }

    [Fact]
    public void NestedContainersKeepTheirNativeMemberGroupsTogether()
    {
        var export = WordExporter.Export(MerpieDocument.Load("flowchart LR\nsubgraph Outer[Outer]\nsubgraph Inner[Inner]\nA[Contained]\nend\nB[Sibling]\nend\nA --> B\n"));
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
        var export = WordExporter.Export(MerpieDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n"));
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
        var model = MerpieDocument.Load("flowchart LR\nA[Editable]\n");
        model.Nodes.Single().Shape = shape;
        var export = WordExporter.Export(model);
        using var document = WordprocessingDocument.Open(new MemoryStream(export.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
        Assert.Empty(document.MainDocumentPart!.ImageParts);
    }

    [Fact]
    public void UnknownModelsAreRejectedInsteadOfExportedAsPicturesOrPartialDiagrams()
    {
        var model = new DiagramModel { Kind = "unknownDiagram" };
        Assert.False(WordExporter.Supports(model));
        Assert.Throws<NotSupportedException>(() => WordExporter.Export(model));
    }

    [Fact]
    public void EveryCatalogFamilyAndDialectExportsSchemaValidNativeWordObjectsWithoutPictures()
    {
        var context = new GanttEvaluationContext(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        foreach (var family in MermaidDiagramCatalog.Families)
        foreach (var dialect in family.Dialects)
        {
            var empty = MermaidDiagramCatalog.CreateEmpty(family.Id, dialect.Id).Model;
            Assert.True(WordExporter.Supports(empty), $"Expected Word support for empty {dialect.Id}");
            using (var emptyDoc = WordprocessingDocument.Open(new MemoryStream(WordExporter.Export(empty, evaluationContext: context).Document), false))
            {
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(emptyDoc)
                    .Select(e => $"{dialect.Id} (empty): {e.Description} at {e.Path?.XPath}"));
                Assert.Empty(emptyDoc.MainDocumentPart!.ImageParts);
            }

            var source = AllFamilySample(family.Id, dialect.Directive);
            var populated = MerpieDocument.Load(source);
            var before = MerpieDocument.Save(source, populated);
            Assert.True(WordExporter.Supports(populated), $"Expected Word support for {dialect.Id}");
            var exported = WordExporter.Export(populated, evaluationContext: context);
            using var doc = WordprocessingDocument.Open(new MemoryStream(exported.Document), false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc)
                .Select(e => $"{dialect.Id}: {e.Description} at {e.Path?.XPath}"));
            Assert.Empty(doc.MainDocumentPart!.ImageParts);
            Assert.Contains(doc.MainDocumentPart.Document!.Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>(),
                t => !string.IsNullOrWhiteSpace(t.Text));
            using (var zip = new ZipArchive(new MemoryStream(exported.Document)))
            {
                var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
                XNamespace wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
                XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
                Assert.All(xml.Descendants(wps + "wsp").Where(s => s.Element(wps + "txbx") is not null),
                    shape => Assert.Null(shape.Element(wps + "spPr")!.Element(a + "noFill")));
            }
            Assert.Equal(before, MerpieDocument.Save(source, populated));
        }
    }

    [Fact]
    public void NonGraphCurvesGradientsRotatedAxesAndMultilineSequenceLabelsExportNatively()
    {
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var sankey = WordExporter.Export(MerpieDocument.Load("---\nconfig:\n  sankey:\n    linkColor: gradient\n---\nsankey\nPower,Industry,3\n"));
        using (var doc = WordprocessingDocument.Open(new MemoryStream(sankey.Document), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).Select(e => e.Description));
        using (var zip = new ZipArchive(new MemoryStream(sankey.Document)))
        {
            var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
            Assert.NotEmpty(xml.Descendants(a + "gradFill"));
            Assert.NotEmpty(xml.Descendants(a + "cubicBezTo"));
        }

        var xy = WordExporter.Export(MerpieDocument.Load("xychart\nx-axis [A,B,C]\ny-axis \"Revenue\" 0 --> 10\nline [-5,5,20]\n"));
        using (var doc = WordprocessingDocument.Open(new MemoryStream(xy.Document), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).Select(e => e.Description));
        using (var zip = new ZipArchive(new MemoryStream(xy.Document)))
        {
            var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
            Assert.Contains(xml.Descendants(a + "xfrm"), xfrm => xfrm.Attribute("rot") is not null);
        }

        var seq = WordExporter.Export(MerpieDocument.Load("sequenceDiagram\nparticipant A as First<br/>Second\nA->>A: Call\n"));
        using (var doc = WordprocessingDocument.Open(new MemoryStream(seq.Document), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).Select(e => e.Description));
        using (var zip = new ZipArchive(new MemoryStream(seq.Document)))
        {
            var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
            Assert.NotEmpty(xml.Descendants(w + "br"));
        }
    }

    internal static string AllFamilySample(string family, string directive) => family switch
    {
        "flowchart" => directive + " LR\nsubgraph Team[Team]\nA[Alpha] --> B{Beta}\nend\nB --> C[Gamma]\n",
        "state" => directive + "\nstate Group {\nA --> B\n}\n[*] --> Group\nGroup --> Done\n",
        "class" => directive + "\nnamespace Domain {\nclass Account {\n+String name\n+save() bool\n}\nclass Order\n}\nAccount \"1\" --> \"*\" Order : owns\nnote for Account \"Keep history\"\n",
        "er" => directive + "\nsubgraph Sales\nCUSTOMER {\n int id PK\n string name\n}\nsubgraph Billing\nORDER {\n int id PK\n}\nend\nend\nCUSTOMER ||--o{ ORDER : places\n",
        "sequence" => directive + "\nbox Services\nparticipant A as Client\nparticipant B as Service\nend\nA->>+B: Request\nalt Allowed\nB->>A: Result\nelse Denied\nNote over A,B: No access\nend\nB-->>-A: Response\n",
        "journey" => directive + "\nsection Work\nLearn: 3: User\nBuild: 5: User, Team\n",
        "gantt" => directive + "\nsection Build\nImplement :a,2026-01-05,2d\nVerify :b,after a,1d\n",
        "pie" => directive + " showData\n\"Alpha\":30\n\"Beta\":20\n\"Gamma\":50\n",
        "quadrant" => directive + "\nquadrant-1 High\nquadrant-2 Next\nquadrant-3 Low\nquadrant-4 Later\nA: [0.25,0.25]\nB: [0.75,0.7]\n",
        "requirement" => directive + "\nrequirement Payment {\nid: 1\ntext: Must work\nrisk: high\nverifymethod: test\n}\nelement App {\ntype: application\n}\nApp - satisfies -> Payment\n",
        "git" => directive + "\ncommit id:\"A\"\nbranch dev\ncommit id:\"B\"\ncheckout main\ncommit id:\"C\"\nmerge dev\n",
        "c4" => directive + "\nContainer_Boundary(g,\"Application\") {\nContainer(a,\"API\",\"C#\",\"Requests\")\nContainerDb(b,\"Data\",\"SQL\")\n}\nPerson(p,\"User\")\nRel(p,a,\"Uses\")\nRel(a,b,\"Reads\")\n",
        "mindmap" => directive + "\nRoot\n  A[Alpha]\n    Child[Child]\n  B((Beta))\n",
        "timeline" => directive + "\nsection Early\nPast : First : Second\nsection Later\nNow : Third\nNext : Fourth\n",
        "sankey" => directive + "\nPower,Industry,3\nPower,Homes,1\n",
        "xy" => directive + "\nx-axis [A,B,C]\ny-axis \"Value\" -10 --> 20\nline [2,10,4]\nbar [4,6,8]\n",
        "block" => directive + "\ncolumns 3\nA[\"First\"] space B[\"Second\"]\nblock:group:2\ncolumns 2\nC D\nend\nE\nA --> B\n",
        "packet" => directive + "\n+16: \"Header\"\n+40: \"Payload\"\n",
        "kanban" => directive + "\ntodo[Todo]\n  task[Implement]\ndone[Done]\n  verified[Verified]\n",
        "architecture" => directive + "\ngroup api(cloud)[API]\nservice db(database)[Database] in api\nservice app(server)[Application] in api\njunction hub in api\ndb:R --> L:app\n",
        "radar" => directive + "\naxis A,B,C\ncurve Team{2,4,3}\n",
        "treemap" => directive + "\n\"Budget\"\n  \"Staff\": 3\n  \"Tools\": 1\n",
        "venn" => directive + "\nset A[\"Design\"]:20\nset B[\"Engineering\"]:12\nunion A,B[\"Product\"]:3\n  text t[\"Research\"]\n",
        "wardley" => directive + "\ncomponent Parent [0.8,0.6]\npipeline Parent {\ncomponent Child [0.2]\n}\ncomponent Service [0.3,0.8]\nParent -> Service\nannotation 1,[0.5,0.5] \"Review\"\n",
        "ishikawa" => directive + "\nProblem\nEquipment\n  Lens\nUser\n  Training\n",
        "cynefin" => directive + "\ncomplex\n\"Experiment\"\nclear\n\"Procedure\"\ncomplex --> clear : \"Learned\"\n",
        "railroad" => directive switch
        {
            "railroad-ebnf-beta" => directive + "\nrule = \"a\" (\"b\" | \"c\") ;\n",
            "railroad-abnf-beta" => directive + "\nrule = \"a\" / \"b\" ;\n",
            "railroad-peg-beta" => directive + "\nrule <- \"a\" / \"b\" ;\n",
            _ => directive + "\nrule = sequence(terminal(\"a\"), optional(terminal(\"b\"))) ;\n",
        },
        "swimlane" => directive + " LR\nsubgraph Team[Support]\nA[Receive request]\nend\nsubgraph Review[Review team]\nB{Approved?}\nend\nA -->|Handoff| B\n",
        "usecase" => directive + "\ndirection LR\nactor User(\"Customer\")\nsystemBoundary App[\"Application\"]@{type:package}\nLogin(\"Sign in\")\nCheck(\"Verify session\")\nend\nUser --> Login\nLogin ..> : include Check\nnote for User \"Account owner\"\n",
        "agentflow" => directive + " LR\ninput[\"Request\"]@{ shape: input }\nflow work[\"Review agent\"]\ncheck[\"Review\"]@{ shape: task }\ntool[\"Check policy\"]@{ shape: tool }\ncheck --> tool\nend\ninput --> work\n",
        "eventmodeling" => directive + "\ntf 01 ui CartUI\ntf 02 cmd AddItem { description: string }\ntf 03 evt ItemAdded\n",
        "treeview" => directive + "\nRoot/\n  A/\n    Leaf.txt\n  B.txt\n",
        "zenuml" => directive + "\n@Actor Client\nClient->Service.load() {\n DB.query()\n return result\n}\n",
        _ => throw new ArgumentException(family),
    };

    [Theory]
    [InlineData("stateDiagram-v2\n[*] --> Ready\nReady --> Done : finish\nDone --> [*]\n", "Ready")]
    [InlineData("classDiagram\nclass Invoice {\n+int id\n+save()\n}\nInvoice ..> Service : uses\nclass Service\n", "Invoice")]
    [InlineData("erDiagram\nCUSTOMER ||--o{ ORDER : places\nCUSTOMER {\nint id PK\nstring name\n}\nORDER {\nint id PK\n}\n", "CUSTOMER")]
    public void GraphFamiliesExportEditableLabelsAndNativeRelationshipGeometry(string source, string label)
    {
        var export = WordExporter.Export(MerpieDocument.Load(source));
        using var document = WordprocessingDocument.Open(new MemoryStream(export.Document), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(e => e.Description));
        Assert.Contains(document.MainDocumentPart!.Document!.Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>(),
            t => t.Text?.Contains(label, StringComparison.Ordinal) == true);
        Assert.Empty(document.MainDocumentPart!.ImageParts);
    }

    [Fact]
    public void NodeBodiesAndLabelsRemainGroupedNativeObjects()
    {
        var export = WordExporter.Export(MerpieDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n"));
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
        var model = MerpieDocument.Load("flowchart LR\nA[Start] --> B[Finish]\n");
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
        Assert.True(xml.Descendants(wps + "wsp").Count() >= 4);
        Assert.Contains(xml.Descendants(w + "t"), e => e.Value == "Start");
        Assert.Contains(xml.Descendants(w + "t"), e => e.Value == "Finish");
    }

    [Fact]
    public void WordLabelsBindToFilledBackingShapesWithReadableSurfaceContrastAndPreservedChromaticInk()
    {
        const string source = "---\nx-merpie:\n  spec: 1\n  style:\n    nodes:\n      A: {fill: '#EFF6FF', text: '#1E3A8A'}\n      B: {fill: '#FEF3C7'}\n---\nflowchart LR\nsubgraph Group[Shared services]\nA[Custom blue] -->|Handoff| B[Default dark]\nend\n";
        var export = WordExporter.Export(MerpieDocument.Load(source));
        using (var doc = WordprocessingDocument.Open(new MemoryStream(export.Document), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).Select(e => e.Description));

        using var zip = new ZipArchive(new MemoryStream(export.Document));
        var xml = XDocument.Load(zip.GetEntry("word/document.xml")!.Open());
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";

        var textShapes = xml.Descendants(wps + "wsp").Where(s => s.Element(wps + "txbx") is not null).ToArray();
        Assert.NotEmpty(textShapes);
        Assert.All(textShapes, shape => Assert.Null(shape.Element(wps + "spPr")!.Element(a + "noFill")));

        var customNode = Assert.Single(textShapes, s => s.Descendants(w + "t").Any(t => t.Value == "Custom blue"));
        Assert.Equal("EFF6FF", (string?)customNode.Element(wps + "spPr")!.Element(a + "solidFill")!.Element(a + "srgbClr")!.Attribute("val"));
        Assert.Equal("1E3A8A", (string?)customNode.Descendants(w + "color").Single().Attribute(w + "val"));

        var defaultNode = Assert.Single(textShapes, s => s.Descendants(w + "t").Any(t => t.Value == "Default dark"));
        Assert.Equal("FEF3C7", (string?)defaultNode.Element(wps + "spPr")!.Element(a + "solidFill")!.Element(a + "srgbClr")!.Attribute("val"));
        Assert.Equal("auto", (string?)defaultNode.Descendants(w + "color").Single().Attribute(w + "val"));

        var edgeLabel = Assert.Single(textShapes, s => s.Descendants(w + "t").Any(t => t.Value == "Handoff"));
        Assert.NotNull(edgeLabel.Element(wps + "spPr")!.Element(a + "solidFill"));
        Assert.Equal("auto", (string?)edgeLabel.Descendants(w + "color").Single().Attribute(w + "val"));
    }
}
