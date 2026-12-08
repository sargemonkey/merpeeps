using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Merpie.Core.Model;

namespace Merpie.Core.Export;

public sealed record PowerPointExportResult(byte[] Document, IReadOnlyList<string> Warnings);

public static partial class PowerPointExporter
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const long SlideWidth = 11430000;
    private const long SlideHeight = 6429375;

    public static bool Supports(DiagramModel model) => WordExporter.Supports(model);

    public static PowerPointExportResult Export(DiagramModel model, string? theme = null,
        GanttEvaluationContext? evaluationContext = null)
    {
        if (!Supports(model))
            throw new NotSupportedException($"Native PowerPoint export is not supported for '{model?.Kind ?? ""}'. No image replacement was produced.");
        var drawing = OfficeDrawing.Build(model, theme, 1152, 627, evaluationContext);
        var warnings = new List<string>();
        var tree = ShapeTree();
        var diagram = new XElement(P + "grpSp",
            NonVisualGroup(2, "Merpie diagram"),
            new XElement(P + "grpSpPr", new XElement(A + "xfrm",
                Point("off", (SlideWidth - Emu(drawing.Width)) / 2, (SlideHeight - Emu(drawing.Height)) / 2),
                Extent("ext", Emu(drawing.Width), Emu(drawing.Height)), Point("chOff", 0, 0),
                Extent("chExt", Emu(drawing.Width), Emu(drawing.Height)))),
            drawing.Elements.Select(element => RenderElement(element, warnings)));
        tree.Add(diagram);
        var slide = Root("sld", new XElement(P + "cSld", new XAttribute("name", "Merpie diagram"), tree),
            new XElement(P + "clrMapOvr", new XElement(A + "masterClrMapping")));
        var layout = Root("sldLayout", new XAttribute("type", "blank"), new XAttribute("preserve", true),
            new XElement(P + "cSld", new XAttribute("name", "Blank"), ShapeTree()),
            new XElement(P + "clrMapOvr", new XElement(A + "masterClrMapping")));
        var master = Root("sldMaster",
            new XElement(P + "cSld", ShapeTree()),
            new XElement(P + "clrMap", new XAttribute("bg1", "lt1"), new XAttribute("tx1", "dk1"),
                new XAttribute("bg2", "lt2"), new XAttribute("tx2", "dk2"),
                Enumerable.Range(1, 6).Select(i => new XAttribute("accent" + i, "accent" + i)),
                new XAttribute("hlink", "hlink"), new XAttribute("folHlink", "folHlink")),
            new XElement(P + "sldLayoutIdLst", new XElement(P + "sldLayoutId",
                new XAttribute("id", 2147483649), new XAttribute(R + "id", "layout"))),
            new XElement(P + "txStyles", new XElement(P + "titleStyle"), new XElement(P + "bodyStyle"), new XElement(P + "otherStyle")));
        var presentation = Root("presentation",
            new XElement(P + "sldMasterIdLst", new XElement(P + "sldMasterId",
                new XAttribute("id", 2147483648), new XAttribute(R + "id", "master"))),
            new XElement(P + "sldIdLst", new XElement(P + "sldId", new XAttribute("id", 256), new XAttribute(R + "id", "slide"))),
            new XElement(P + "sldSz", new XAttribute("cx", SlideWidth), new XAttribute("cy", SlideHeight), new XAttribute("type", "screen16x9")),
            new XElement(P + "notesSz", new XAttribute("cx", 6858000), new XAttribute("cy", 9144000)));
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            XNamespace ct = "http://schemas.openxmlformats.org/package/2006/content-types";
            var contentTypes = new XElement(ct + "Types",
                new XElement(ct + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(ct + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")));
            foreach (var (path, kind) in new[] { ("/ppt/presentation.xml", "presentation.main"),
                ("/ppt/slides/slide1.xml", "slide"), ("/ppt/slideLayouts/slideLayout1.xml", "slideLayout"),
                ("/ppt/slideMasters/slideMaster1.xml", "slideMaster") })
                contentTypes.Add(new XElement(ct + "Override", new XAttribute("PartName", path),
                    new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.presentationml.{kind}+xml")));
            contentTypes.Add(new XElement(ct + "Override", new XAttribute("PartName", "/ppt/theme/theme1.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.theme+xml")));
            Write(zip, "[Content_Types].xml", contentTypes);
            Write(zip, "_rels/.rels", Relationships(("officeDocument", "document", "ppt/presentation.xml")));
            Write(zip, "ppt/presentation.xml", presentation);
            Write(zip, "ppt/_rels/presentation.xml.rels", Relationships(
                ("slideMaster", "master", "slideMasters/slideMaster1.xml"), ("slide", "slide", "slides/slide1.xml")));
            Write(zip, "ppt/slides/slide1.xml", slide);
            Write(zip, "ppt/slides/_rels/slide1.xml.rels", Relationships(("slideLayout", "layout", "../slideLayouts/slideLayout1.xml")));
            Write(zip, "ppt/slideLayouts/slideLayout1.xml", layout);
            Write(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", Relationships(("slideMaster", "master", "../slideMasters/slideMaster1.xml")));
            Write(zip, "ppt/slideMasters/slideMaster1.xml", master);
            Write(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", Relationships(
                ("slideLayout", "layout", "../slideLayouts/slideLayout1.xml"), ("theme", "theme", "../theme/theme1.xml")));
            Write(zip, "ppt/theme/theme1.xml", Theme());
        }
        if (drawing.Scale < .7)
            warnings.Add("The diagram is scaled to fit one slide; check text readability in PowerPoint.");
        return new(output.ToArray(), warnings);
    }

    private static XElement RenderElement(OfficeElement element, List<string> warnings)
    {
        if (element is OfficeGroup group)
            return new(P + "grpSp", NonVisualGroup(group.Id + 2, group.Name),
                new XElement(P + "grpSpPr", new XElement(A + "xfrm",
                    Point("off", group.X, group.Y), Extent("ext", group.Width, group.Height),
                    Point("chOff", 0, 0), Extent("chExt", group.Width, group.Height))),
                group.Children.Select(child => RenderElement(child, warnings)));

        var shape = (OfficeShape)element;
        var metadata = new XElement(P + "cNvPr", new XAttribute("id", shape.Id + 2), new XAttribute("name", shape.Name));
        var properties = OfficeDrawing.BuildShapeProperties(P, shape);
        if (shape.Connection is { } conn)
        {
            if (!TryPresetConnector(properties))
            {
                var warning = $"Manual route '{shape.Name}' was preserved as an editable freeform; its endpoints will not auto-follow moved nodes.";
                warnings.Add(warning);
                metadata.SetAttributeValue("descr", warning);
                return new(P + "sp", new XElement(P + "nvSpPr", metadata,
                    new XElement(P + "cNvSpPr"), new XElement(P + "nvPr")), properties);
            }
            var ends = new XElement(P + "cNvCxnSpPr",
                new XElement(A + "stCxn", new XAttribute("id", conn.StartId + 2), new XAttribute("idx", conn.StartSite)),
                new XElement(A + "endCxn", new XAttribute("id", conn.EndId + 2), new XAttribute("idx", conn.EndSite)));
            return new(P + "cxnSp", new XElement(P + "nvCxnSpPr", metadata, ends, new XElement(P + "nvPr")), properties);
        }

        var result = new XElement(P + "sp",
            new XElement(P + "nvSpPr", metadata, new XElement(P + "cNvSpPr",
                shape.Text is not null && shape.Fill is OfficePaint.None ? new XAttribute("txBox", true) : null), new XElement(P + "nvPr")),
            properties);
        if (shape.Text is { } text)
        {
            var body = new XElement(A + "bodyPr", new XAttribute("wrap", "none"),
                new XAttribute("lIns", text.LeftInset), new XAttribute("tIns", text.TopInset),
                new XAttribute("rIns", text.RightInset), new XAttribute("bIns", text.BottomInset),
                new XAttribute("anchor", "ctr"), new XElement(A + "noAutofit"));
            result.Add(new XElement(P + "txBody", body, new XElement(A + "lstStyle"), RenderParagraph(text)));
        }
        return result;
    }

    private static XElement RenderParagraph(OfficeText text)
    {
        var result = new XElement(A + "p", new XElement(A + "pPr",
            new XAttribute("algn", text.Alignment == "center" ? "ctr" : text.Alignment == "right" ? "r" : "l"),
            new XElement(A + "spcBef", new XElement(A + "spcPts", new XAttribute("val", 0))),
            new XElement(A + "spcAft", new XElement(A + "spcPts", new XAttribute("val", 0)))));
        foreach (var run in text.Runs)
        {
            var halfPoints = Math.Max(1, (int)Math.Round(run.ScaledPointSize * 1.5));
            var runProperties = new XElement(A + "rPr", new XAttribute("lang", "en-US"), new XAttribute("sz", halfPoints * 50),
                run.Bold ? new XAttribute("b", true) : null,
                run.Italic ? new XAttribute("i", true) : null,
                run.Underline ? new XAttribute("u", "sng") : null,
                new XElement(A + "solidFill", new XElement(A + "srgbClr",
                    new XAttribute("val", $"{run.Color.Red:X2}{run.Color.Green:X2}{run.Color.Blue:X2}"))),
                new XElement(A + "latin", new XAttribute("typeface", run.FontFamily)),
                new XElement(A + "ea", new XAttribute("typeface", run.FontFamily)),
                new XElement(A + "cs", new XAttribute("typeface", run.FontFamily)));
            if (run.LineBreakBefore) result.Add(new XElement(A + "br", new XElement(runProperties)));
            var lines = run.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) result.Add(new XElement(A + "br", new XElement(runProperties)));
                result.Add(new XElement(A + "r", new XElement(runProperties),
                    new XElement(A + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), lines[i])));
            }
        }
        return result;
    }

    private static XElement Theme()
    {
        var colors = new XElement(A + "clrScheme", new XAttribute("name", "Merpie"),
            new[] { ("dk1", "000000"), ("lt1", "FFFFFF"), ("dk2", "172033"), ("lt2", "F6F5FA"),
                ("accent1", "5B2BFF"), ("accent2", "2563EB"), ("accent3", "008060"), ("accent4", "A44A00"),
                ("accent5", "9A268F"), ("accent6", "007E87"), ("hlink", "0000FF"), ("folHlink", "800080") }
            .Select(c => new XElement(A + c.Item1, new XElement(A + "srgbClr", new XAttribute("val", c.Item2)))));
        XElement SchemeFill() => new(A + "solidFill", new XElement(A + "schemeClr", new XAttribute("val", "phClr")));
        var fonts = new XElement(A + "fontScheme", new XAttribute("name", "Merpie"),
            new[] { "majorFont", "minorFont" }.Select(name => new XElement(A + name,
                new XElement(A + "latin", new XAttribute("typeface", "Segoe UI")),
                new XElement(A + "ea", new XAttribute("typeface", "")), new XElement(A + "cs", new XAttribute("typeface", "")))));
        var styles = new XElement(A + "fmtScheme", new XAttribute("name", "Merpie"),
            new XElement(A + "fillStyleLst", Enumerable.Range(0, 3).Select(_ => SchemeFill())),
            new XElement(A + "lnStyleLst", Enumerable.Range(0, 3).Select(_ => new XElement(A + "ln",
                new XAttribute("w", 12700), SchemeFill(), new XElement(A + "prstDash", new XAttribute("val", "solid"))))),
            new XElement(A + "effectStyleLst", Enumerable.Range(0, 3).Select(_ => new XElement(A + "effectStyle", new XElement(A + "effectLst")))),
            new XElement(A + "bgFillStyleLst", Enumerable.Range(0, 3).Select(_ => SchemeFill())));
        return new(A + "theme", new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute("name", "Merpie"),
            new XElement(A + "themeElements", colors, fonts, styles));
    }

    private static XElement ShapeTree() => new(P + "spTree", NonVisualGroup(1, "Slide"),
        new XElement(P + "grpSpPr", new XElement(A + "xfrm", Point("off", 0, 0), Extent("ext", 0, 0),
            Point("chOff", 0, 0), Extent("chExt", 0, 0))));
    private static XElement NonVisualGroup(uint id, string name) => new(P + "nvGrpSpPr",
        new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", name)),
        new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr"));
    private static XElement Point(string name, long x, long y) => new(A + name, new XAttribute("x", x), new XAttribute("y", y));
    private static XElement Extent(string name, long width, long height) => new(A + name, new XAttribute("cx", width), new XAttribute("cy", height));
    private static long Emu(double pixels) => checked((long)Math.Round(pixels * 9525));
    private static XElement Root(string name, params object[] content) => new(P + name,
        new XAttribute(XNamespace.Xmlns + "p", P), new XAttribute(XNamespace.Xmlns + "a", A),
        new XAttribute(XNamespace.Xmlns + "r", R), content);
    private static XElement Relationships(params (string Type, string Id, string Target)[] entries)
    {
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/relationships";
        return new(ns + "Relationships", entries.Select(e => new XElement(ns + "Relationship", new XAttribute("Id", e.Id),
            new XAttribute("Type", R.NamespaceName + "/" + e.Type), new XAttribute("Target", e.Target))));
    }
    private static void Write(ZipArchive zip, string path, XElement contents)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(contents.ToString(SaveOptions.DisableFormatting));
    }
}
