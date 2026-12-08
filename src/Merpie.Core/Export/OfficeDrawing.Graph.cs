using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Merpie.Core.Model;

namespace Merpie.Core.Export;

internal sealed partial record OfficeDrawing
{
    private sealed record GraphPathStep(string Kind, DiagramPoint Point, double Rx = 0, double Ry = 0, double Start = 0, double Sweep = 0,
        DiagramPoint Control1 = default, DiagramPoint Control2 = default);

    private static OfficeDrawing FromGraph(DiagramModel model, string? theme, double maximumWidth, double maximumHeight)
    {
        var svg = XDocument.Parse(SvgExporter.ToSvg(model, theme), LoadOptions.PreserveWhitespace).Root!;
        var width = Math.Max(1, Number(svg, "width")); var height = Math.Max(1, Number(svg, "height"));
        var scale = Math.Min(1, Math.Min(maximumWidth / width, maximumHeight / height));
        var gradients = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var clips = new Dictionary<string, DiagramRect>(StringComparer.Ordinal);
        var elements = new List<OfficeElement>();
        var groups = new Dictionary<string, OfficeGroup>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, (uint Id, long X, long Y, long Width, long Height)>(StringComparer.Ordinal);
        var connections = new List<(uint ShapeId, string From, string To, DiagramPoint Start, DiagramPoint End)>();
        uint id = 1;

        void Visit(XElement element, double dx, double dy, IReadOnlyDictionary<string, string> inherited)
        {
            var style = new Dictionary<string, string>(inherited);
            foreach (var attribute in element.Attributes()) style[attribute.Name.LocalName] = attribute.Value;
            double rotation = 0; DiagramPoint? pivot = null;
            if (element.Attribute("transform") is { } transform)
            {
                var translate = Regex.Match(transform.Value, @"^translate\(([-\d.]+)[, ]([-\d.]+)\)$", RegexOptions.CultureInvariant);
                var rotate = Regex.Match(transform.Value, @"^rotate\(([-\d.]+)(?:[, ]([-\d.]+)[, ]([-\d.]+))?\)$", RegexOptions.CultureInvariant);
                if (translate.Success)
                {
                    dx += double.Parse(translate.Groups[1].Value, CultureInfo.InvariantCulture);
                    dy += double.Parse(translate.Groups[2].Value, CultureInfo.InvariantCulture);
                }
                else if (rotate.Success && element.Name.LocalName is not ("svg" or "g"))
                {
                    rotation = double.Parse(rotate.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (rotate.Groups[2].Success && rotate.Groups[3].Success)
                        pivot = new(double.Parse(rotate.Groups[2].Value, CultureInfo.InvariantCulture) + dx,
                            double.Parse(rotate.Groups[3].Value, CultureInfo.InvariantCulture) + dy);
                }
                else throw new NotSupportedException("Native Office export cannot represent this transform.");
            }
            DiagramRect? ClipBounds() => style.TryGetValue("clip-path", out var cp) &&
                cp.StartsWith("url(#", StringComparison.Ordinal) && cp.EndsWith(')') &&
                clips.TryGetValue(cp[5..^1], out var rect) ? rect : null;
            switch (element.Name.LocalName)
            {
                case "svg":
                case "g":
                    var first = elements.Count;
                    foreach (var child in element.Elements()) Visit(child, dx, dy, style);
                    var name = (string?)element.Attribute("id") ?? (string?)element.Attribute("data-entity")
                        ?? (string?)element.Attribute("data-class-relationship") ?? (string?)element.Attribute("data-er-relationship")
                        ?? (string?)element.Attribute("data-subgraph") ?? (string?)element.Attribute("data-er-subgraph")
                        ?? (string?)element.Attribute("data-namespace");
                    if (element.Name.LocalName == "g" && name is not null && elements.Count > first)
                    {
                        var children = elements.Skip(first).ToArray();
                        if (model.Node(name) is not null || model.Subgraphs.Any(g => g.Id == name))
                        {
                            var body = DescendantShapes(children).First(s => s.Text is null);
                            bodies[name] = (body.Id, body.X, body.Y, body.Width, body.Height);
                        }
                        elements.RemoveRange(first, children.Length);
                        var group = MakeGroup(id++, name, children);
                        elements.Add(group);
                        groups[name] = group;
                    }
                    return;
                case "defs":
                    foreach (var def in element.Elements())
                    {
                        var defId = (string?)def.Attribute("id");
                        if (string.IsNullOrEmpty(defId)) continue;
                        if (def.Name.LocalName == "linearGradient") gradients[defId] = def;
                        else if (def.Name.LocalName == "clipPath" && def.Elements().FirstOrDefault(e => e.Name.LocalName == "rect") is { } clipRect)
                            clips[defId] = new(Number(clipRect, "x") + dx, Number(clipRect, "y") + dy,
                                Number(clipRect, "width"), Number(clipRect, "height"));
                    }
                    return;
                case "rect":
                    var rw = (string?)element.Attribute("width") == "100%" ? width : Number(element, "width");
                    var rh = (string?)element.Attribute("height") == "100%" ? height : Number(element, "height");
                    elements.Add(MakeShape(id++, Number(element, "x") + dx, Number(element, "y") + dy, rw, rh,
                        style, new OfficeGeometry.Preset(Number(element, "rx") > 0 ? "roundRect" : "rect"), null, scale,
                        gradients: gradients, rotation: rotation, pivot: pivot));
                    return;
                case "line":
                    var x1 = Number(element, "x1") + dx; var y1 = Number(element, "y1") + dy;
                    var x2 = Number(element, "x2") + dx; var y2 = Number(element, "y2") + dy;
                    var lineId = id++;
                    elements.Add(MakeShape(lineId, Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(1, Math.Abs(x2 - x1)),
                        Math.Max(1, Math.Abs(y2 - y1)), style, new OfficeGeometry.Preset("line"), null, scale,
                        flipX: x2 < x1, flipY: y2 < y1, isLineOrCustom: true, gradients: gradients));
                    if (element.Attribute("data-from") is { } lf && element.Attribute("data-to") is { } lt)
                        connections.Add((lineId, lf.Value, lt.Value, new(x1, y1), new(x2, y2)));
                    return;
                case "circle":
                case "ellipse":
                    var rx = element.Name.LocalName == "circle" ? Number(element, "r") : Number(element, "rx");
                    var ry = element.Name.LocalName == "circle" ? rx : Number(element, "ry");
                    elements.Add(MakeShape(id++, Number(element, "cx") + dx - rx, Number(element, "cy") + dy - ry,
                        rx * 2, ry * 2, style, new OfficeGeometry.Preset("ellipse"), null, scale,
                        gradients: gradients, rotation: rotation, pivot: pivot));
                    return;
                case "polygon":
                case "polyline":
                    var values = Regex.Matches((string?)element.Attribute("points") ?? "", @"[-+]?(?:\d*\.?\d+)(?:[eE][-+]?\d+)?",
                        RegexOptions.CultureInvariant).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
                    if (values.Length < 4 || values.Length % 2 != 0) throw new NotSupportedException("Invalid diagram route.");
                    var points = Enumerable.Range(0, values.Length / 2).Select(i => new DiagramPoint(values[2 * i] + dx, values[2 * i + 1] + dy)).ToArray();
                    var subpaths = element.Name.LocalName == "polyline" && ClipBounds() is { } clipBox
                        ? ClipPolyline(points, clipBox) : [points];
                    if (subpaths.Count == 0) return;
                    var allPoints = subpaths.SelectMany(s => s).ToArray();
                    var left = allPoints.Min(p => p.X); var top = allPoints.Min(p => p.Y);
                    var pw = Math.Max(1, allPoints.Max(p => p.X) - left); var ph = Math.Max(1, allPoints.Max(p => p.Y) - top);
                    var steps = new List<OfficePathStep>();
                    foreach (var subpath in subpaths)
                    {
                        for (var i = 0; i < subpath.Length; i++)
                            steps.Add(new(i == 0 ? "moveTo" : "lnTo", Emu(subpath[i].X - left), Emu(subpath[i].Y - top)));
                        if (element.Name.LocalName == "polygon") steps.Add(new("close"));
                    }
                    var routeId = id++;
                    elements.Add(MakeShape(routeId, left, top, pw, ph, style, new OfficeGeometry.Custom(Emu(pw), Emu(ph), steps),
                        null, scale, isLineOrCustom: true, gradients: gradients));
                    if (element.Attribute("data-from") is { } pf && element.Attribute("data-to") is { } pt)
                        connections.Add((routeId, pf.Value, pt.Value, points[0], points[^1]));
                    return;
                case "path":
                    elements.Add(ParseSvgPath(id++, (string?)element.Attribute("d") ?? "", dx, dy, style, scale, gradients));
                    return;
                case "text":
                    var text = element.Value;
                    if (string.IsNullOrEmpty(text)) return;
                    var size = style.TryGetValue("font-size", out var fs) ? double.Parse(fs, CultureInfo.InvariantCulture) : 14;
                    var positionedSpans = element.Elements().Where(e => e.Name.LocalName == "tspan" && e.Attribute("y") is not null).ToArray();
                    var lines = positionedSpans.Length > 0 ? positionedSpans.Select(s => s.Value).ToArray() : text.Split('\n');
                    var tw = Math.Max(14, lines.Max(l => l.Length) * size * .6 + 6);
                    var th = Math.Max(size * 1.25, lines.Length * size * 1.22 + 2);
                    var firstSpan = element.Elements().FirstOrDefault(e => e.Name.LocalName == "tspan");
                    var rawX = element.Attribute("x") is not null ? Number(element, "x") : firstSpan is not null ? Number(firstSpan, "x") : 0;
                    var rawY = element.Attribute("y") is not null ? Number(element, "y") : firstSpan is not null ? Number(firstSpan, "y") : 0;
                    var tx = rawX + dx;
                    var ty = rawY + dy - (style.GetValueOrDefault("dominant-baseline") == "text-before-edge" ? 0 : size);
                    if (style.GetValueOrDefault("text-anchor") == "middle") tx -= tw / 2;
                    else if (style.GetValueOrDefault("text-anchor") == "end") tx -= tw;
                    elements.Add(MakeShape(id++, tx, ty, tw, th, style, new OfficeGeometry.Preset("rect"), text, scale,
                        textElement: element, gradients: gradients, rotation: rotation, pivot: pivot));
                    return;
                default: throw new NotSupportedException($"Native Office export cannot represent {element.Name.LocalName} yet.");
            }
        }

        Visit(svg, 0, 0, new Dictionary<string, string> { ["fill"] = "black", ["stroke"] = "none" });

        var connectionMap = new Dictionary<uint, OfficeConnection>();
        foreach (var connection in connections)
        {
            (uint Id, int Site) Endpoint(string node, DiagramPoint point)
            {
                if (!bodies.TryGetValue(node, out var body))
                    throw new NotSupportedException($"Native Office connector endpoint '{node}' has no editable node body.");
                var vx = (Emu(point.X * scale) - body.X - body.Width / 2d) / Math.Max(1, body.Width);
                var vy = (Emu(point.Y * scale) - body.Y - body.Height / 2d) / Math.Max(1, body.Height);
                var site = Math.Abs(vx) > Math.Abs(vy) ? vx > 0 ? 3 : 1 : vy > 0 ? 2 : 0;
                return (body.Id, site);
            }
            var (startId, startSite) = Endpoint(connection.From, connection.Start);
            var (endId, endSite) = Endpoint(connection.To, connection.End);
            connectionMap[connection.ShapeId] = new OfficeConnection(startId, startSite, endId, endSite);
        }

        if (connectionMap.Count > 0)
        {
            elements = elements.Select(AttachConnections).ToList();
            foreach (var key in groups.Keys.ToArray())
                if (FindGroup(elements, key) is { } updated) groups[key] = updated;
        }

        OfficeElement AttachConnections(OfficeElement element) => element switch
        {
            OfficeShape shape when connectionMap.TryGetValue(shape.Id, out var conn) => shape with { Connection = conn },
            OfficeGroup grp => grp with { Children = grp.Children.Select(AttachConnections).ToArray() },
            _ => element,
        };

        foreach (var container in model.Subgraphs.OrderBy(g => GraphGroupGeometry.Descendants(model, g).Count))
        {
            if (!groups.TryGetValue(container.Id, out var frame)) continue;
            var members = model.Nodes.Where(n => (model.ClassOptions is null ? n.SubgraphId : ClassDiagramGeometry.NamespaceFor(model, n)) == container.Id)
                .Select(n => groups.GetValueOrDefault(n.Id)).OfType<OfficeElement>()
                .Concat(model.Subgraphs.Where(g => g.ParentId == container.Id).Select(g => groups.GetValueOrDefault(g.Id)).OfType<OfficeElement>()).ToArray();
            if (members.Length == 0) continue;
            elements.Remove(frame);
            foreach (var member in members) elements.Remove(member);
            var renamedFrame = frame with { Name = container.Id + " frame" };
            var merged = MakeGroup(id++, container.Id, [renamedFrame, .. members]);
            groups[container.Id] = merged;
            elements.Add(merged);
        }

        foreach (var connection in connections)
        {
            var top = elements.FirstOrDefault(e => ContainsId(e, connection.ShapeId));
            if (top is not null && elements.Remove(top)) elements.Add(top);
        }

        return new(elements, width * scale, height * scale, scale);
    }

    private static IEnumerable<OfficeShape> DescendantShapes(IEnumerable<OfficeElement> items)
    {
        foreach (var item in items)
        {
            if (item is OfficeShape s) yield return s;
            else if (item is OfficeGroup g) foreach (var c in DescendantShapes(g.Children)) yield return c;
        }
    }

    private static OfficeGroup? FindGroup(IEnumerable<OfficeElement> items, string name)
    {
        foreach (var item in items.OfType<OfficeGroup>())
        {
            if (item.Name == name) return item;
            if (FindGroup(item.Children, name) is { } found) return found;
        }
        return null;
    }

    private static bool ContainsId(OfficeElement element, uint id) => element.Id == id ||
        element is OfficeGroup g && g.Children.Any(c => ContainsId(c, id));

    private static OfficeGroup MakeGroup(uint id, string name, IReadOnlyList<OfficeElement> children)
    {
        static (long X, long Y, long W, long H) Box(OfficeElement e) => e switch
        {
            OfficeShape s => (s.X, s.Y, s.Width, s.Height),
            OfficeGroup g => (g.X, g.Y, g.Width, g.Height),
            _ => throw new InvalidOperationException(),
        };
        var boxes = children.Select(Box).ToArray();
        var x = boxes.Min(b => b.X); var y = boxes.Min(b => b.Y);
        var w = boxes.Max(b => b.X + b.W) - x; var h = boxes.Max(b => b.Y + b.H) - y;
        var shifted = children.Select(c => c switch
        {
            OfficeShape s => (OfficeElement)(s with { X = s.X - x, Y = s.Y - y }),
            OfficeGroup g => g with { X = g.X - x, Y = g.Y - y },
            _ => c,
        }).ToArray();
        return new(id, name, x, y, w, h, shifted);
    }

    private static OfficeShape MakeShape(uint id, double x, double y, double width, double height,
        IReadOnlyDictionary<string, string> style, OfficeGeometry geometry, string? text, double scale,
        bool flipX = false, bool flipY = false, bool isLineOrCustom = false, XElement? textElement = null,
        IReadOnlyDictionary<string, XElement>? gradients = null, double rotation = 0, DiagramPoint? pivot = null)
    {
        if (rotation != 0 && pivot is { } p)
        {
            var cx = x + width / 2; var cy = y + height / 2;
            var radians = rotation * Math.PI / 180;
            var rx = p.X + (cx - p.X) * Math.Cos(radians) - (cy - p.Y) * Math.Sin(radians);
            var ry = p.Y + (cx - p.X) * Math.Sin(radians) + (cy - p.Y) * Math.Cos(radians);
            x = rx - width / 2; y = ry - height / 2;
        }
        OfficeText? officeText = null;
        if (text is not null)
        {
            var font = CleanFont(style.GetValueOrDefault("font-family"));
            var size = style.TryGetValue("font-size", out var val) ? double.Parse(val, CultureInfo.InvariantCulture) : 14;
            var anchor = style.GetValueOrDefault("text-anchor");
            var align = anchor == "middle" ? "center" : anchor == "end" ? "right" : "left";
            var runs = new List<OfficeTextRun>();
            OfficeTextRun BuildRun(string value, IReadOnlyDictionary<string, string> runStyle, bool br)
            {
                var fw = runStyle.GetValueOrDefault("font-weight");
                var bold = fw is "bold" or "semibold" || int.TryParse(fw, CultureInfo.InvariantCulture, out var w) && w >= 600;
                return new(value, font, size * scale, DiagramContrast.Parse(runStyle.GetValueOrDefault("fill", "black")),
                    Bold: bold, Italic: runStyle.GetValueOrDefault("font-style") == "italic",
                    Underline: runStyle.GetValueOrDefault("text-decoration") == "underline", LineBreakBefore: br);
            }
            if (textElement is null) runs.Add(BuildRun(text, style, false));
            else
            {
                var hasPositionedLine = false;
                foreach (var part in textElement.Nodes())
                {
                    if (part is XText plain) runs.Add(BuildRun(plain.Value, style, false));
                    else if (part is XElement span && span.Name.LocalName == "tspan")
                    {
                        var runStyle = new Dictionary<string, string>(style);
                        foreach (var attribute in span.Attributes()) runStyle[attribute.Name.LocalName] = attribute.Value;
                        var positioned = span.Attribute("y") is not null || span.Attribute("dy") is not null;
                        runs.Add(BuildRun(span.Value, runStyle, positioned && hasPositionedLine));
                        if (positioned) hasPositionedLine = true;
                    }
                    else throw new NotSupportedException("Native Office export cannot preserve this label markup.");
                }
            }
            officeText = new(align, runs);
        }

        var fill = text is null ? ParsePaint(style.GetValueOrDefault("fill", "none"), gradients) : new OfficePaint.None();
        var stroke = text is null ? ParsePaint(style.GetValueOrDefault("stroke", "none"), gradients) : new OfficePaint.None();
        var sw = Math.Max(0, Emu((style.TryGetValue("stroke-width", out var swText)
            ? double.Parse(swText, CultureInfo.InvariantCulture) : 1) * scale));
        return new(id, "Diagram element " + id,
            Emu(x * scale), Emu(y * scale), Math.Max(0, Emu(width * scale)), Math.Max(0, Emu(height * scale)),
            geometry, fill, stroke, sw,
            Dashed: text is null && style.ContainsKey("stroke-dasharray"),
            ArrowTail: isLineOrCustom && style.ContainsKey("marker-end"),
            FlipX: flipX, FlipY: flipY, Rotation: NormalizeAngle(rotation), Text: officeText);
    }

    private static OfficeShape ParseSvgPath(uint id, string data, double dx, double dy,
        IReadOnlyDictionary<string, string> style, double scale, IReadOnlyDictionary<string, XElement> gradients)
    {
        var tokens = Regex.Matches(data, @"[A-Za-z]|[-+]?(?:\d*\.?\d+)(?:[eE][-+]?\d+)?", RegexOptions.CultureInvariant)
            .Select(m => m.Value).ToArray();
        var steps = new List<GraphPathStep>();
        var bounds = new List<DiagramPoint>();
        var current = new DiagramPoint(0, 0); var start = current;
        var index = 0; var command = "";
        double Read()
        {
            if (index >= tokens.Length || !double.TryParse(tokens[index++], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                throw new NotSupportedException("Malformed diagram path cannot be exported to Office.");
            return value;
        }
        while (index < tokens.Length)
        {
            if (char.IsLetter(tokens[index][0])) command = tokens[index++];
            switch (command)
            {
                case "M":
                case "L":
                    current = new(Read() + dx, Read() + dy);
                    steps.Add(new(command == "M" ? "moveTo" : "lnTo", current)); bounds.Add(current);
                    if (command == "M") { start = current; command = "L"; }
                    break;
                case "H":
                    current = current with { X = Read() + dx }; steps.Add(new("lnTo", current)); bounds.Add(current);
                    break;
                case "V":
                    current = current with { Y = Read() + dy }; steps.Add(new("lnTo", current)); bounds.Add(current);
                    break;
                case "C":
                    var c1 = new DiagramPoint(Read() + dx, Read() + dy);
                    var c2 = new DiagramPoint(Read() + dx, Read() + dy);
                    current = new(Read() + dx, Read() + dy);
                    steps.Add(new("cubicBezTo", current, Control1: c1, Control2: c2));
                    bounds.Add(c1); bounds.Add(c2); bounds.Add(current);
                    break;
                case "A":
                    var rx = Math.Abs(Read()); var ry = Math.Abs(Read()); var rotation = Read(); var large = Read(); var sweep = Read();
                    var end = new DiagramPoint(Read() + dx, Read() + dy);
                    if (rotation != 0 || rx == 0 || ry == 0 || large is not (0 or 1) || sweep is not (0 or 1))
                        throw new NotSupportedException("Native Office export cannot represent this arc.");
                    var halfX = (current.X - end.X) / 2; var halfY = (current.Y - end.Y) / 2;
                    var radiusScale = Math.Sqrt(halfX * halfX / (rx * rx) + halfY * halfY / (ry * ry));
                    if (radiusScale > 1) { rx *= radiusScale; ry *= radiusScale; }
                    var denominator = rx * rx * halfY * halfY + ry * ry * halfX * halfX;
                    if (denominator == 0) throw new NotSupportedException("A zero-length arc cannot be exported to Office.");
                    var factor = (large == sweep ? -1 : 1) * Math.Sqrt(Math.Max(0,
                        (rx * rx * ry * ry - denominator) / denominator));
                    var center = new DiagramPoint((current.X + end.X) / 2 + factor * rx * halfY / ry,
                        (current.Y + end.Y) / 2 - factor * ry * halfX / rx);
                    var from = Math.Atan2((current.Y - center.Y) / ry, (current.X - center.X) / rx);
                    var to = Math.Atan2((end.Y - center.Y) / ry, (end.X - center.X) / rx);
                    var angle = to - from;
                    if (sweep == 1 && angle < 0) angle += Math.PI * 2;
                    if (sweep == 0 && angle > 0) angle -= Math.PI * 2;
                    steps.Add(new("arcTo", end, rx, ry, from, angle));
                    bounds.Add(new(center.X - rx, center.Y - ry)); bounds.Add(new(center.X + rx, center.Y + ry));
                    current = end;
                    break;
                case "Z":
                case "z":
                    steps.Add(new("close", current)); current = start; command = "";
                    break;
                default: throw new NotSupportedException($"Native Office export cannot represent path command '{command}'.");
            }
        }
        if (bounds.Count == 0) throw new NotSupportedException("An empty diagram path cannot be exported to Office.");
        var x = bounds.Min(p => p.X); var y = bounds.Min(p => p.Y);
        var width = Math.Max(1, bounds.Max(p => p.X) - x); var height = Math.Max(1, bounds.Max(p => p.Y) - y);
        var officeSteps = steps.Select(step => step.Kind switch
        {
            "close" => new OfficePathStep("close"),
            "cubicBezTo" => new OfficePathStep("cubicBezTo",
                X: Emu(step.Point.X - x), Y: Emu(step.Point.Y - y),
                Control1X: Emu(step.Control1.X - x), Control1Y: Emu(step.Control1.Y - y),
                Control2X: Emu(step.Control2.X - x), Control2Y: Emu(step.Control2.Y - y)),
            "arcTo" => new OfficePathStep("arcTo", Rx: Emu(step.Rx), Ry: Emu(step.Ry),
                StartAngle: (long)Math.Round(step.Start * 180 / Math.PI * 60000),
                SweepAngle: (long)Math.Round(step.Sweep * 180 / Math.PI * 60000)),
            _ => new OfficePathStep(step.Kind, Emu(step.Point.X - x), Emu(step.Point.Y - y)),
        }).ToArray();
        return MakeShape(id, x, y, width, height, style, new OfficeGeometry.Custom(Emu(width), Emu(height), officeSteps),
            null, scale, isLineOrCustom: true, gradients: gradients);
    }

    private static OfficePaint ParsePaint(string css, IReadOnlyDictionary<string, XElement>? gradients)
    {
        if (css is "none" or "transparent") return new OfficePaint.None();
        if (gradients is not null && css.StartsWith("url(#", StringComparison.Ordinal) && css.EndsWith(')') &&
            gradients.TryGetValue(css[5..^1], out var gradient))
        {
            var stops = gradient.Elements().Where(e => e.Name.LocalName == "stop").Select(stop =>
            {
                var offset = stop.Attribute("offset") is { } o && double.TryParse(o.Value, CultureInfo.InvariantCulture, out var pos)
                    ? Math.Clamp((int)Math.Round(pos * 100000), 0, 100000) : 0;
                return (offset, DiagramContrast.Parse((string?)stop.Attribute("stop-color") ?? "#000000"));
            }).ToArray();
            if (stops.Length >= 2)
            {
                var angle = 0d;
                if ((string?)gradient.Attribute("gradientTransform") is { } gt &&
                    Regex.Match(gt, @"rotate\(([-\d.]+)", RegexOptions.CultureInvariant) is { Success: true } m)
                    angle = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                return new OfficePaint.Gradient(stops, NormalizeAngle(angle));
            }
        }
        return new OfficePaint.Solid(DiagramContrast.Parse(css));
    }

    private static double Number(XElement element, string attribute) =>
        element.Attribute(attribute) is { } value ? double.Parse(value.Value, CultureInfo.InvariantCulture) : 0;
}
