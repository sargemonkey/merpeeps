using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Merpeeps.Core.Model;

namespace Merpeeps.Core.Export;

public sealed record WordExportResult(byte[] Document, IReadOnlyList<string> Warnings);

public static partial class WordExporter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace Wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private static readonly XNamespace Wpc = "http://schemas.microsoft.com/office/word/2010/wordprocessingCanvas";
    private static readonly XNamespace Wpg = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const double EmuPerPixel = 9525;

    public static bool Supports(DiagramModel model) => model.Kind.ToLowerInvariant() is
        "flowchart" or "graph" or "flowchart-elk" or "statediagram" or "statediagram-v2" or "classdiagram" or "class" or "erdiagram";

    public static WordExportResult Export(DiagramModel model, string? theme = null)
    {
        if (!Supports(model))
            throw new NotSupportedException("Native Word export currently supports Flowchart, State, Class and ER diagrams. No image replacement was produced.");
        var svg = XDocument.Parse(SvgExporter.ToSvg(model, theme), LoadOptions.PreserveWhitespace).Root!;
        var width = Number(svg, "width"); var height = Number(svg, "height");
        var scale = Math.Min(1, Math.Min(720 / width, 960 / height));
        var shapes = new List<XElement>();
        var groups = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, (uint Id, double X, double Y, double Width, double Height)>(StringComparer.Ordinal);
        var connections = new List<(XElement Shape, string From, string To, DiagramPoint Start, DiagramPoint End)>();
        uint id = 1;
        void Visit(XElement element, double dx, double dy, IReadOnlyDictionary<string, string> inherited)
        {
            var style = new Dictionary<string, string>(inherited);
            foreach (var attribute in element.Attributes()) style[attribute.Name.LocalName] = attribute.Value;
            if (element.Attribute("transform") is { } transform)
            {
                var match = Regex.Match(transform.Value, @"^translate\(([-\d.]+)[, ]([-\d.]+)\)$", RegexOptions.CultureInvariant);
                if (!match.Success) throw new NotSupportedException("Word export cannot represent this transform.");
                dx += double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                dy += double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            switch (element.Name.LocalName)
            {
                case "svg":
                case "g":
                    var first = shapes.Count;
                    foreach (var child in element.Elements()) Visit(child, dx, dy, style);
                    var name = (string?)element.Attribute("id") ?? (string?)element.Attribute("data-entity")
                        ?? (string?)element.Attribute("data-class-relationship") ?? (string?)element.Attribute("data-er-relationship")
                        ?? (string?)element.Attribute("data-subgraph") ?? (string?)element.Attribute("data-er-subgraph")
                        ?? (string?)element.Attribute("data-namespace");
                    if (element.Name.LocalName == "g" && name is not null && shapes.Count > first)
                    {
                        var children = shapes.Skip(first).ToArray();
                        if (model.Node(name) is not null || model.Subgraphs.Any(g => g.Id == name))
                        {
                            var body = children.SelectMany(c => c.DescendantsAndSelf(Wps + "wsp")).First(s => s.Element(Wps + "txbx") is null);
                            var xfrm = body.Element(Wps + "spPr")!.Element(A + "xfrm")!;
                            bodies[name] = (uint.Parse(body.Element(Wps + "cNvPr")!.Attribute("id")!.Value, CultureInfo.InvariantCulture),
                                Number(xfrm.Element(A + "off")!, "x"), Number(xfrm.Element(A + "off")!, "y"),
                                Number(xfrm.Element(A + "ext")!, "cx"), Number(xfrm.Element(A + "ext")!, "cy"));
                        }
                        shapes.RemoveRange(first, children.Length);
                        var group = Group(id++, name, children);
                        shapes.Add(group);
                        groups[name] = group;
                    }
                    return;
                case "defs": return;
                case "rect":
                    var rw = (string?)element.Attribute("width") == "100%" ? width : Number(element, "width");
                    var rh = (string?)element.Attribute("height") == "100%" ? height : Number(element, "height");
                    shapes.Add(Shape(id++, Number(element, "x") + dx, Number(element, "y") + dy, rw, rh,
                        style, Number(element, "rx") > 0 ? "roundRect" : "rect", null, scale));
                    return;
                case "line":
                    var x1 = Number(element, "x1") + dx; var y1 = Number(element, "y1") + dy;
                    var x2 = Number(element, "x2") + dx; var y2 = Number(element, "y2") + dy;
                    var lineShape = Shape(id++, Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(1, Math.Abs(x2 - x1)),
                        Math.Max(1, Math.Abs(y2 - y1)), style, "line", null, scale,
                        x2 < x1, y2 < y1);
                    shapes.Add(lineShape);
                    if (element.Attribute("data-from") is { } lf && element.Attribute("data-to") is { } lt)
                        connections.Add((lineShape, lf.Value, lt.Value, new(x1, y1), new(x2, y2)));
                    return;
                case "circle":
                case "ellipse":
                    var rx = element.Name.LocalName == "circle" ? Number(element, "r") : Number(element, "rx");
                    var ry = element.Name.LocalName == "circle" ? rx : Number(element, "ry");
                    shapes.Add(Shape(id++, Number(element, "cx") + dx - rx, Number(element, "cy") + dy - ry,
                        rx * 2, ry * 2, style, "ellipse", null, scale));
                    return;
                case "polygon":
                case "polyline":
                    var values = Regex.Matches((string?)element.Attribute("points") ?? "", @"[-+]?(?:\d*\.?\d+)(?:[eE][-+]?\d+)?",
                        RegexOptions.CultureInvariant).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
                    if (values.Length < 4 || values.Length % 2 != 0) throw new NotSupportedException("Invalid diagram route.");
                    var points = Enumerable.Range(0, values.Length / 2).Select(i => new DiagramPoint(values[2 * i] + dx, values[2 * i + 1] + dy)).ToArray();
                    var left = points.Min(p => p.X); var top = points.Min(p => p.Y);
                    var pw = Math.Max(1, points.Max(p => p.X) - left); var ph = Math.Max(1, points.Max(p => p.Y) - top);
                    var path = new XElement(A + "path", new XAttribute("w", Emu(pw)), new XAttribute("h", Emu(ph)));
                    for (var i = 0; i < points.Length; i++)
                        path.Add(new XElement(A + (i == 0 ? "moveTo" : "lnTo"),
                            new XElement(A + "pt", new XAttribute("x", Emu(points[i].X - left)), new XAttribute("y", Emu(points[i].Y - top)))));
                    if (element.Name.LocalName == "polygon") path.Add(new XElement(A + "close"));
                    var routeShape = Shape(id++, left, top, pw, ph, style, "custom", null, scale, customGeometry: CustomGeometry(path));
                    shapes.Add(routeShape);
                    if (element.Attribute("data-from") is { } pf && element.Attribute("data-to") is { } pt)
                        connections.Add((routeShape, pf.Value, pt.Value, points[0], points[^1]));
                    return;
                case "path":
                    shapes.Add(PathShape(id++, (string?)element.Attribute("d") ?? "", dx, dy, style, scale));
                    return;
                case "text":
                    var text = element.Value;
                    var size = style.TryGetValue("font-size", out var fs) ? double.Parse(fs, CultureInfo.InvariantCulture) : 14;
                    var tw = Math.Max(20, text.Length * size * .65 + 8); var th = size * 1.6;
                    var tx = Number(element, "x") + dx;
                    if (style.GetValueOrDefault("text-anchor") == "middle") tx -= tw / 2;
                    else if (style.GetValueOrDefault("text-anchor") == "end") tx -= tw;
                    shapes.Add(Shape(id++, tx, Number(element, "y") + dy - size, tw, th, style, "rect", text, scale, textElement: element));
                    return;
                default: throw new NotSupportedException($"Native Word export cannot represent {element.Name.LocalName} yet.");
            }
        }
        Visit(svg, 0, 0, new Dictionary<string, string> { ["fill"] = "black", ["stroke"] = "none" });
        foreach (var connection in connections)
        {
            XElement Endpoint(string elementName, string node, DiagramPoint point)
            {
                if (!bodies.TryGetValue(node, out var body))
                    throw new NotSupportedException($"Native Word connector endpoint '{node}' has no editable node body.");
                var vx = (Emu(point.X * scale) - body.X - body.Width / 2) / Math.Max(1, body.Width);
                var vy = (Emu(point.Y * scale) - body.Y - body.Height / 2) / Math.Max(1, body.Height);
                var site = Math.Abs(vx) > Math.Abs(vy) ? vx > 0 ? 3 : 1 : vy > 0 ? 2 : 0;
                return new(A + elementName, new XAttribute("id", body.Id), new XAttribute("idx", site));
            }
            connection.Shape.Element(Wps + "cNvSpPr")!.ReplaceWith(new XElement(Wps + "cNvCnPr",
                Endpoint("stCxn", connection.From, connection.Start), Endpoint("endCxn", connection.To, connection.End)));
        }
        foreach (var container in model.Subgraphs.OrderBy(g => GraphGroupGeometry.Descendants(model, g).Count))
        {
            if (!groups.TryGetValue(container.Id, out var frame)) continue;
            var members = model.Nodes.Where(n => (model.ClassOptions is null ? n.SubgraphId : ClassDiagramGeometry.NamespaceFor(model, n)) == container.Id)
                .Select(n => groups.GetValueOrDefault(n.Id)).OfType<XElement>()
                .Concat(model.Subgraphs.Where(g => g.ParentId == container.Id).Select(g => groups.GetValueOrDefault(g.Id)).OfType<XElement>()).ToArray();
            if (members.Length == 0) continue;
            shapes.Remove(frame);
            foreach (var member in members) shapes.Remove(member);
            frame.Element(Wpg + "cNvPr")!.SetAttributeValue("name", container.Id + " frame");
            var group = Group(id++, container.Id, [frame, .. members]);
            groups[container.Id] = group;
            shapes.Add(group);
        }
        foreach (var connection in connections)
        {
            var top = connection.Shape;
            while (top.Parent is { } parent) top = parent;
            if (shapes.Remove(top)) shapes.Add(top);
        }
        var canvas = new XElement(Wpc + "wpc", shapes);
        var inline = new XElement(Wp + "inline",
            new XElement(Wp + "extent", new XAttribute("cx", Emu(width * scale)), new XAttribute("cy", Emu(height * scale))),
            new XElement(Wp + "docPr", new XAttribute("id", 1), new XAttribute("name", "Merpie editable diagram"),
                new XAttribute("descr", "Native Word shapes and editable diagram text.")),
            new XElement(Wp + "cNvGraphicFramePr"),
            new XElement(A + "graphic", new XElement(A + "graphicData",
                new XAttribute("uri", Wpc.NamespaceName), canvas)));
        var document = new XElement(W + "document",
            new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "a", A),
            new XAttribute(XNamespace.Xmlns + "wp", Wp), new XAttribute(XNamespace.Xmlns + "wps", Wps),
            new XAttribute(XNamespace.Xmlns + "wpc", Wpc), new XAttribute(XNamespace.Xmlns + "mc", Mc),
            new XAttribute(XNamespace.Xmlns + "wpg", Wpg),
            new XAttribute(Mc + "Ignorable", "wps wpc wpg"),
            new XElement(W + "body", new XElement(W + "p", new XElement(W + "r", new XElement(W + "drawing", inline))),
                new XElement(W + "sectPr",
                    new XElement(W + "pgSz", new XAttribute(W + "w", 12240), new XAttribute(W + "h", 15840)),
                    new XElement(W + "pgMar", new XAttribute(W + "top", 720), new XAttribute(W + "right", 720),
                        new XAttribute(W + "bottom", 720), new XAttribute(W + "left", 720),
                        new XAttribute(W + "header", 0), new XAttribute(W + "footer", 0), new XAttribute(W + "gutter", 0)))));
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            Write(zip, "[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                  <Override PartName="/word/settings.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml"/>
                </Types>
                """);
            Write(zip, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="document" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);
            Write(zip, "word/document.xml", document.ToString(SaveOptions.DisableFormatting));
            Write(zip, "word/_rels/document.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="settings" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings" Target="settings.xml"/>
                </Relationships>
                """);
            Write(zip, "word/settings.xml", new XElement(W + "settings", new XAttribute(XNamespace.Xmlns + "w", W),
                new XElement(W + "compat", new XElement(W + "compatSetting",
                    new XAttribute(W + "name", "compatibilityMode"),
                    new XAttribute(W + "uri", "http://schemas.microsoft.com/office/word"),
                    new XAttribute(W + "val", 15)))).ToString(SaveOptions.DisableFormatting));
        }
        return new(output.ToArray(), scale < .7 ? ["The diagram is scaled to fit one page; check text readability in Word."] : []);
    }

    private static XElement Group(uint id, string name, IReadOnlyList<XElement> children)
    {
        XElement Transform(XElement child) => child.Element(Wps + "spPr")?.Element(A + "xfrm")
            ?? child.Element(Wpg + "grpSpPr")!.Element(A + "xfrm")!;
        long Value(XElement? element, string attribute) => long.Parse(element!.Attribute(attribute)!.Value, CultureInfo.InvariantCulture);
        var transforms = children.Select(Transform).ToArray();
        var x = transforms.Min(t => Value(t.Element(A + "off"), "x"));
        var y = transforms.Min(t => Value(t.Element(A + "off"), "y"));
        var width = transforms.Max(t => Value(t.Element(A + "off"), "x") + Value(t.Element(A + "ext"), "cx")) - x;
        var height = transforms.Max(t => Value(t.Element(A + "off"), "y") + Value(t.Element(A + "ext"), "cy")) - y;
        foreach (var transform in transforms)
        {
            var off = transform.Element(A + "off")!;
            off.SetAttributeValue("x", Value(off, "x") - x);
            off.SetAttributeValue("y", Value(off, "y") - y);
        }
        foreach (var child in children.Where(c => c.Name == Wpg + "wgp"))
            child.Name = Wpg + "grpSp";
        return new(Wpg + "wgp",
            new XElement(Wpg + "cNvPr", new XAttribute("id", id), new XAttribute("name", name)),
            new XElement(Wpg + "cNvGrpSpPr"),
            new XElement(Wpg + "grpSpPr", new XElement(A + "xfrm",
                new XElement(A + "off", new XAttribute("x", x), new XAttribute("y", y)),
                new XElement(A + "ext", new XAttribute("cx", width), new XAttribute("cy", height)),
                new XElement(A + "chOff", new XAttribute("x", 0), new XAttribute("y", 0)),
                new XElement(A + "chExt", new XAttribute("cx", width), new XAttribute("cy", height)))),
            children);
    }

    private static XElement Shape(uint id, double x, double y, double width, double height,
        IReadOnlyDictionary<string, string> style, string geometry, string? text, double scale, bool flipX = false, bool flipY = false,
        XElement? customGeometry = null, XElement? textElement = null)
    {
        var properties = new XElement(Wps + "spPr",
            new XElement(A + "xfrm", flipX ? new XAttribute("flipH", true) : null, flipY ? new XAttribute("flipV", true) : null,
                new XElement(A + "off", new XAttribute("x", Emu(x * scale)), new XAttribute("y", Emu(y * scale))),
                new XElement(A + "ext", new XAttribute("cx", Emu(width * scale)), new XAttribute("cy", Emu(height * scale)))),
            customGeometry ?? new XElement(A + "prstGeom", new XAttribute("prst", geometry), new XElement(A + "avLst")),
            text is null ? Fill(style.GetValueOrDefault("fill", "none")) : new XElement(A + "noFill"));
        var line = new XElement(A + "ln", new XAttribute("w", Emu((style.TryGetValue("stroke-width", out var sw)
            ? double.Parse(sw, CultureInfo.InvariantCulture) : 1) * scale)),
            text is null ? Fill(style.GetValueOrDefault("stroke", "none")) : new XElement(A + "noFill"));
        if (style.ContainsKey("stroke-dasharray")) line.Add(new XElement(A + "prstDash", new XAttribute("val", "dash")));
        if (geometry is "line" or "custom" && style.ContainsKey("marker-end"))
            line.Add(new XElement(A + "tailEnd", new XAttribute("type", "triangle")));
        properties.Add(line);
        var shape = new XElement(Wps + "wsp", new XElement(Wps + "cNvPr", new XAttribute("id", id), new XAttribute("name", "Diagram element " + id)),
            new XElement(Wps + "cNvSpPr", text is null ? null : new XAttribute("txBox", true)), properties);
        if (text is not null)
        {
            var font = style.GetValueOrDefault("font-family", "Segoe UI").Split(',')[0].Trim(' ', '\'', '"');
            var size = style.TryGetValue("font-size", out var value) ? double.Parse(value, CultureInfo.InvariantCulture) : 14;
            var paragraph = new XElement(W + "p",
                new XElement(W + "pPr", new XElement(W + "spacing", new XAttribute(W + "before", 0), new XAttribute(W + "after", 0)),
                    new XElement(W + "jc", new XAttribute(W + "val", style.GetValueOrDefault("text-anchor") == "middle" ? "center" : "left"))));
            void Run(string value, IReadOnlyDictionary<string, string> runStyle)
            {
                var properties = new XElement(W + "rPr",
                    new XElement(W + "rFonts", new XAttribute(W + "ascii", font), new XAttribute(W + "hAnsi", font)));
                if (runStyle.GetValueOrDefault("font-weight") is "bold" or "700") properties.Add(new XElement(W + "b"));
                if (runStyle.GetValueOrDefault("font-style") == "italic") properties.Add(new XElement(W + "i"));
                properties.Add(new XElement(W + "color", new XAttribute(W + "val", Hex(runStyle.GetValueOrDefault("fill", "black")))),
                    new XElement(W + "sz", new XAttribute(W + "val", Math.Max(1, (int)Math.Round(size * scale * 1.5)))));
                if (runStyle.GetValueOrDefault("text-decoration") == "underline")
                    properties.Add(new XElement(W + "u", new XAttribute(W + "val", "single")));
                var run = new XElement(W + "r", properties);
                var lines = value.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i > 0) run.Add(new XElement(W + "br"));
                    run.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), lines[i]));
                }
                paragraph.Add(run);
            }
            if (textElement is null) Run(text, style);
            else foreach (var part in textElement.Nodes())
            {
                if (part is XText plain) Run(plain.Value, style);
                else if (part is XElement span && span.Name.LocalName == "tspan")
                {
                    var runStyle = new Dictionary<string, string>(style);
                    foreach (var attribute in span.Attributes()) runStyle[attribute.Name.LocalName] = attribute.Value;
                    Run(span.Value, runStyle);
                }
                else throw new NotSupportedException("Native Word export cannot preserve this label markup.");
            }
            shape.Add(new XElement(Wps + "txbx", new XElement(W + "txbxContent", paragraph)));
        }
        shape.Add(new XElement(Wps + "bodyPr", new XAttribute("lIns", 0), new XAttribute("tIns", 0),
            new XAttribute("rIns", 0), new XAttribute("bIns", 0), new XAttribute("anchor", "ctr"), new XElement(A + "noAutofit")));
        return shape;
    }

    private static XElement CustomGeometry(XElement path) => new(A + "custGeom",
        new XElement(A + "avLst"), new XElement(A + "gdLst"), new XElement(A + "ahLst"),
        new XElement(A + "cxnLst",
            Connection(16200000, "hc", "t"), Connection(10800000, "l", "vc"),
            Connection(5400000, "hc", "b"), Connection(0, "r", "vc")),
        new XElement(A + "rect", new XAttribute("l", "0"), new XAttribute("t", "0"),
            new XAttribute("r", "r"), new XAttribute("b", "b")), new XElement(A + "pathLst", path));

    private static XElement Connection(int angle, string x, string y) => new(A + "cxn", new XAttribute("ang", angle),
        new XElement(A + "pos", new XAttribute("x", x), new XAttribute("y", y)));

    private static XElement Fill(string css)
    {
        if (css is "none" or "transparent") return new(A + "noFill");
        var color = DiagramContrast.Parse(css);
        return new(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", Hex(css)),
            color.Alpha == 255 ? null : new XElement(A + "alpha", new XAttribute("val", (int)Math.Round(color.Alpha / 255d * 100000)))));
    }
    private static string Hex(string css)
    {
        var color = DiagramContrast.Parse(css);
        return $"{color.Red:X2}{color.Green:X2}{color.Blue:X2}";
    }
    private static double Number(XElement element, string attribute) =>
        element.Attribute(attribute) is { } value ? double.Parse(value.Value, CultureInfo.InvariantCulture) : 0;
    private static long Emu(double pixels) => checked((long)Math.Round(pixels * EmuPerPixel));
    private static void Write(ZipArchive zip, string path, string contents)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(contents);
    }
}
