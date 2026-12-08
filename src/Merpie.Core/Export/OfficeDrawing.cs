using System.Globalization;
using System.Xml.Linq;
using Merpie.Core.Layout;
using Merpie.Core.Model;
using Merpie.Core.Parsing;

namespace Merpie.Core.Export;

internal abstract record OfficeElement(uint Id, string Name);

internal sealed record OfficeGroup(
    uint Id,
    string Name,
    long X,
    long Y,
    long Width,
    long Height,
    IReadOnlyList<OfficeElement> Children) : OfficeElement(Id, Name);

internal abstract record OfficePaint
{
    public sealed record None : OfficePaint;
    public sealed record Solid(ClassColor Color) : OfficePaint;
    public sealed record Gradient(IReadOnlyList<(int Position, ClassColor Color)> Stops, int Angle) : OfficePaint;
}

internal sealed record OfficePathStep(
    string Kind,
    long X = 0,
    long Y = 0,
    long Rx = 0,
    long Ry = 0,
    long StartAngle = 0,
    long SweepAngle = 0,
    long Control1X = 0,
    long Control1Y = 0,
    long Control2X = 0,
    long Control2Y = 0);

internal abstract record OfficeGeometry
{
    public sealed record Preset(string Name) : OfficeGeometry;
    public sealed record Custom(long PathWidth, long PathHeight, IReadOnlyList<OfficePathStep> Steps) : OfficeGeometry;
}

internal sealed record OfficeTextRun(
    string Text,
    string FontFamily,
    double ScaledPointSize,
    ClassColor Color,
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool LineBreakBefore = false);

internal sealed record OfficeText(
    string Alignment,
    IReadOnlyList<OfficeTextRun> Runs,
    long LeftInset = 0,
    long TopInset = 0,
    long RightInset = 0,
    long BottomInset = 0);

internal sealed record OfficeConnection(uint StartId, int StartSite, uint EndId, int EndSite);

internal sealed record OfficeShape(
    uint Id,
    string Name,
    long X,
    long Y,
    long Width,
    long Height,
    OfficeGeometry Geometry,
    OfficePaint Fill,
    OfficePaint Stroke,
    long StrokeWidth,
    bool Dashed = false,
    bool ArrowTail = false,
    bool FlipX = false,
    bool FlipY = false,
    int Rotation = 0,
    OfficeText? Text = null,
    OfficeConnection? Connection = null) : OfficeElement(Id, Name);

internal sealed partial record OfficeDrawing(
    IReadOnlyList<OfficeElement> Elements,
    double Width,
    double Height,
    double Scale)
{
    public const double EmuPerPixel = 9525;

    public static long Emu(double pixels) => checked((long)Math.Round(pixels * EmuPerPixel));

    public static int NormalizeAngle(double degrees) =>
        ((int)Math.Round(degrees * 60000) % 21600000 + 21600000) % 21600000;

    public static OfficeDrawing Build(
        DiagramModel model,
        string? theme,
        double maximumWidth,
        double maximumHeight,
        GanttEvaluationContext? evaluationContext = null)
    {
        if (!WordExporter.Supports(model))
            throw new NotSupportedException($"Native Office export is not supported for '{model?.Kind ?? ""}'. No image replacement was produced.");

        var adapter = DiagramAdapters.ForModel(model);
        if (adapter.TryCreateDrawingScene(model, theme, evaluationContext) is { } scene)
            return FromDrawingScene(scene, maximumWidth, maximumHeight);
        if (model.Sequence is not null)
            return FromSequence(SequenceDiagramLayout.Create(model, themeOverride: theme), maximumWidth, maximumHeight);
        var graph = FromGraph(model, theme, maximumWidth, maximumHeight);
        return graph with { Elements = AssociateNodeLabels(graph.Elements) };
    }

    private static IReadOnlyList<OfficeElement> AssociateNodeLabels(IReadOnlyList<OfficeElement> elements) =>
        elements.Select(AssociateElement).ToArray();

    private static OfficeElement AssociateElement(OfficeElement element)
    {
        if (element is not OfficeGroup group) return element;
        var children = group.Children.Select(AssociateElement).ToList();
        var shapes = children.OfType<OfficeShape>().ToArray();
        var labels = shapes.Where(s => s.Text is not null).ToArray();
        if (labels.Length == 1)
        {
            var label = labels[0];
            var cx = label.X + label.Width / 2;
            var cy = label.Y + label.Height / 2;
            var target = shapes
                .Where(s => s != label && s.Text is null && s.Connection is null &&
                    s.Fill is OfficePaint.Solid &&
                    s.Geometry is not OfficeGeometry.Preset("line") &&
                    cx >= s.X && cx <= s.X + s.Width && cy >= s.Y && cy <= s.Y + s.Height)
                .OrderByDescending(s => (double)s.Width * s.Height)
                .FirstOrDefault();
            if (target is not null)
            {
                var mergedText = label.Text! with
                {
                    LeftInset = Math.Max(0, label.X - target.X),
                    TopInset = Math.Max(0, label.Y - target.Y),
                    RightInset = Math.Max(0, target.X + target.Width - label.X - label.Width),
                    BottomInset = Math.Max(0, target.Y + target.Height - label.Y - label.Height),
                };
                children[children.IndexOf(target)] = target with { Text = mergedText };
                children.Remove(label);
            }
        }
        return group with { Children = children };
    }

    private static OfficeDrawing FromDrawingScene(DrawingScene scene, double maximumWidth, double maximumHeight)
    {
        var width = Math.Max(1, scene.Width);
        var height = Math.Max(1, scene.Height);
        var scale = Math.Min(1, Math.Min(maximumWidth / width, maximumHeight / height));
        var elements = new List<OfficeElement>();
        uint id = 1;

        foreach (var figure in scene.Figures.OrderBy(f => f.Layer))
        {
            var fill = figure.Gradient is { } grad
                ? (OfficePaint)new OfficePaint.Gradient([(0, grad.Start), (100000, grad.End)], NormalizeAngle(grad.Angle))
                : figure.Fill is { } solid ? new OfficePaint.Solid(solid) : new OfficePaint.None();
            var stroke = figure.Stroke is { } line ? (OfficePaint)new OfficePaint.Solid(line) : new OfficePaint.None();
            var dashed = figure.Dashed || figure.DashPattern is { Count: > 0 };
            var sw = Math.Max(0, Emu(figure.StrokeWidth * scale));
            var name = !string.IsNullOrWhiteSpace(figure.Owner.Id) ? $"{figure.Owner.Role} {figure.Owner.Id}".Trim() : "Diagram element " + id;
            var r = figure.Bounds;

            switch (figure.Kind)
            {
                case DrawingFigureKind.Rectangle:
                case DrawingFigureKind.Ellipse:
                    elements.Add(new OfficeShape(id++, name,
                        Emu(r.X * scale), Emu(r.Y * scale), Math.Max(0, Emu(r.Width * scale)), Math.Max(0, Emu(r.Height * scale)),
                        new OfficeGeometry.Preset(figure.Kind == DrawingFigureKind.Ellipse ? "ellipse" : "rect"),
                        fill, stroke, sw, Dashed: dashed));
                    break;
                case DrawingFigureKind.Path:
                    if (BuildPathFigure(id, name, figure.Path, fill, stroke, sw, dashed, scale) is { } pathShape)
                    {
                        id++;
                        elements.Add(pathShape);
                    }
                    break;
                default:
                    var subpaths = figure.Kind == DrawingFigureKind.Polyline && figure.Clip is { } clip
                        ? ClipPolyline(figure.Points, clip)
                        : [figure.Points.ToArray()];
                    if (subpaths.Count == 0 || subpaths.All(s => s.Length < 2)) break;
                    var all = subpaths.SelectMany(s => s).ToArray();
                    var left = all.Min(p => p.X); var top = all.Min(p => p.Y);
                    var pw = Math.Max(1, all.Max(p => p.X) - left); var ph = Math.Max(1, all.Max(p => p.Y) - top);
                    var steps = new List<OfficePathStep>();
                    foreach (var sub in subpaths.Where(s => s.Length >= 2))
                    {
                        for (var i = 0; i < sub.Length; i++)
                            steps.Add(new(i == 0 ? "moveTo" : "lnTo", Emu(sub[i].X - left), Emu(sub[i].Y - top)));
                        if (figure.Kind == DrawingFigureKind.Polygon) steps.Add(new("close"));
                    }
                    elements.Add(new OfficeShape(id++, name,
                        Emu(left * scale), Emu(top * scale), Math.Max(0, Emu(pw * scale)), Math.Max(0, Emu(ph * scale)),
                        new OfficeGeometry.Custom(Emu(pw), Emu(ph), steps),
                        fill, stroke, sw, Dashed: dashed));
                    break;
            }
        }

        foreach (var label in scene.Labels)
        {
            if (string.IsNullOrEmpty(label.Text)) continue;
            var r = label.Bounds;
            var font = CleanFont(label.Font.Family);
            var bold = label.Font.Weight >= 600;
            var run = new OfficeTextRun(label.Text, font, label.Font.Size * scale, label.Color, Bold: bold, Italic: label.Font.Italic);
            var name = !string.IsNullOrWhiteSpace(label.Owner.Id) ? $"{label.Owner.Role} {label.Owner.Id}".Trim() : "Diagram element " + id;
            elements.Add(new OfficeShape(id++, name,
                Emu(r.X * scale), Emu(r.Y * scale),
                Math.Max(Emu(14 * scale), Emu(r.Width * scale)),
                Math.Max(Emu(label.Font.Size * 1.2 * scale), Emu(r.Height * scale)),
                new OfficeGeometry.Preset("rect"),
                new OfficePaint.None(), new OfficePaint.None(), 0,
                Rotation: NormalizeAngle(label.Rotation),
                Text: new OfficeText(label.Alignment, [run])));
        }

        return new(elements, width * scale, height * scale, scale);
    }

    private static OfficeDrawing FromSequence(SequenceLayout layout, double maximumWidth, double maximumHeight)
    {
        var width = Math.Max(1, layout.Width);
        var height = Math.Max(1, layout.Height);
        var scale = Math.Min(1, Math.Min(maximumWidth / width, maximumHeight / height));
        var elements = new List<OfficeElement>();
        uint id = 1;

        foreach (var figure in layout.Figures)
        {
            var fill = figure.Fill is { } f ? (OfficePaint)new OfficePaint.Solid(f) : new OfficePaint.None();
            var stroke = figure.Stroke is { } s ? (OfficePaint)new OfficePaint.Solid(s) : new OfficePaint.None();
            var sw = Math.Max(0, Emu(figure.StrokeWidth * scale));
            var name = !string.IsNullOrWhiteSpace(figure.OwnerId) ? $"{figure.ElementKind} {figure.OwnerId}" : "Diagram element " + id;
            var b = figure.Bounds;
            switch (figure.Kind)
            {
                case SequenceFigureKind.Rectangle:
                case SequenceFigureKind.Ellipse:
                    elements.Add(new OfficeShape(id++, name,
                        Emu(b.X * scale), Emu(b.Y * scale), Math.Max(0, Emu(b.Width * scale)), Math.Max(0, Emu(b.Height * scale)),
                        new OfficeGeometry.Preset(figure.Kind == SequenceFigureKind.Ellipse ? "ellipse" : "rect"),
                        fill, stroke, sw, Dashed: figure.Dashed));
                    break;
                default:
                    if (figure.Points.Count < 2) break;
                    var left = figure.Points.Min(p => p.X); var top = figure.Points.Min(p => p.Y);
                    var pw = Math.Max(1, figure.Points.Max(p => p.X) - left); var ph = Math.Max(1, figure.Points.Max(p => p.Y) - top);
                    var steps = new List<OfficePathStep>();
                    for (var i = 0; i < figure.Points.Count; i++)
                        steps.Add(new(i == 0 ? "moveTo" : "lnTo", Emu(figure.Points[i].X - left), Emu(figure.Points[i].Y - top)));
                    if (figure.Kind == SequenceFigureKind.Polygon) steps.Add(new("close"));
                    elements.Add(new OfficeShape(id++, name,
                        Emu(left * scale), Emu(top * scale), Math.Max(0, Emu(pw * scale)), Math.Max(0, Emu(ph * scale)),
                        new OfficeGeometry.Custom(Emu(pw), Emu(ph), steps),
                        fill, stroke, sw, Dashed: figure.Dashed));
                    break;
            }
        }

        foreach (var label in layout.Labels)
        {
            if (string.IsNullOrEmpty(label.Text)) continue;
            var b = label.Bounds;
            var font = CleanFont(label.Font.Family);
            var bold = label.Font.Weight >= 600;
            var run = new OfficeTextRun(label.Text, font, label.Font.Size * scale, label.Color, Bold: bold);
            var name = !string.IsNullOrWhiteSpace(label.OwnerId) ? $"{label.ElementKind} {label.OwnerId}" : "Diagram element " + id;
            elements.Add(new OfficeShape(id++, name,
                Emu(b.X * scale), Emu(b.Y * scale),
                Math.Max(Emu(14 * scale), Emu(b.Width * scale)),
                Math.Max(Emu(label.Font.Size * 1.2 * scale), Emu(b.Height * scale)),
                new OfficeGeometry.Preset("rect"),
                new OfficePaint.None(), new OfficePaint.None(), 0,
                Text: new OfficeText(label.Alignment, [run])));
        }

        return new(elements, width * scale, height * scale, scale);
    }

    private static OfficeShape? BuildPathFigure(
        uint id, string name, IReadOnlyList<DrawingPathPart> parts,
        OfficePaint fill, OfficePaint stroke, long strokeWidth, bool dashed, double scale)
    {
        var bounds = new List<DiagramPoint>();
        foreach (var part in parts)
        {
            if (part.Kind == DrawingPathKind.Close) continue;
            bounds.Add(part.End);
            if (part.Kind == DrawingPathKind.Cubic) { bounds.Add(part.Control1); bounds.Add(part.Control2); }
        }
        if (bounds.Count == 0) return null;
        var x = bounds.Min(p => p.X); var y = bounds.Min(p => p.Y);
        var width = Math.Max(1, bounds.Max(p => p.X) - x); var height = Math.Max(1, bounds.Max(p => p.Y) - y);
        var steps = parts.Select(part => part.Kind switch
        {
            DrawingPathKind.Move => new OfficePathStep("moveTo", Emu(part.End.X - x), Emu(part.End.Y - y)),
            DrawingPathKind.Line => new OfficePathStep("lnTo", Emu(part.End.X - x), Emu(part.End.Y - y)),
            DrawingPathKind.Cubic => new OfficePathStep("cubicBezTo",
                X: Emu(part.End.X - x), Y: Emu(part.End.Y - y),
                Control1X: Emu(part.Control1.X - x), Control1Y: Emu(part.Control1.Y - y),
                Control2X: Emu(part.Control2.X - x), Control2Y: Emu(part.Control2.Y - y)),
            _ => new OfficePathStep("close"),
        }).ToArray();
        return new OfficeShape(id, name,
            Emu(x * scale), Emu(y * scale), Math.Max(0, Emu(width * scale)), Math.Max(0, Emu(height * scale)),
            new OfficeGeometry.Custom(Emu(width), Emu(height), steps),
            fill, stroke, strokeWidth, Dashed: dashed);
    }

    internal static List<DiagramPoint[]> ClipPolyline(IReadOnlyList<DiagramPoint> points, DiagramRect clip)
    {
        var result = new List<List<DiagramPoint>>();
        for (var i = 0; i < points.Count - 1; i++)
        {
            var a = points[i]; var b = points[i + 1];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            double t0 = 0, t1 = 1;
            bool Test(double p, double q)
            {
                if (p == 0) return q >= 0;
                var r = q / p;
                if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
                else { if (r < t0) return false; if (r < t1) t1 = r; }
                return true;
            }
            if (!Test(-dx, a.X - clip.X) || !Test(dx, clip.X + clip.Width - a.X) ||
                !Test(-dy, a.Y - clip.Y) || !Test(dy, clip.Y + clip.Height - a.Y))
                continue;
            var start = new DiagramPoint(a.X + t0 * dx, a.Y + t0 * dy);
            var end = new DiagramPoint(a.X + t1 * dx, a.Y + t1 * dy);
            if (result.Count > 0 && Math.Abs(result[^1][^1].X - start.X) < 1e-4 && Math.Abs(result[^1][^1].Y - start.Y) < 1e-4)
                result[^1].Add(end);
            else result.Add([start, end]);
        }
        return result.Where(s => s.Count >= 2).Select(s => s.ToArray()).ToList();
    }

    internal static string CleanFont(string? family) =>
        (family ?? "Segoe UI").Split(',')[0].Trim(' ', '\'', '"') is { Length: > 0 } clean ? clean : "Segoe UI";

    internal static XElement BuildShapeProperties(System.Xml.Linq.XNamespace ownerNs, OfficeShape shape)
    {
        System.Xml.Linq.XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        static System.Xml.Linq.XElement Paint(System.Xml.Linq.XNamespace a, OfficePaint paint) => paint switch
        {
            OfficePaint.None => new(a + "noFill"),
            OfficePaint.Solid(var c) => new(a + "solidFill", new System.Xml.Linq.XElement(a + "srgbClr",
                new System.Xml.Linq.XAttribute("val", $"{c.Red:X2}{c.Green:X2}{c.Blue:X2}"),
                c.Alpha == 255 ? null : new System.Xml.Linq.XElement(a + "alpha", new System.Xml.Linq.XAttribute("val", (int)Math.Round(c.Alpha / 255d * 100000))))),
            OfficePaint.Gradient(var stops, var angle) => new(a + "gradFill",
                new System.Xml.Linq.XElement(a + "gsLst", stops.Select(s => new System.Xml.Linq.XElement(a + "gs",
                    new System.Xml.Linq.XAttribute("pos", s.Position),
                    new System.Xml.Linq.XElement(a + "srgbClr", new System.Xml.Linq.XAttribute("val", $"{s.Color.Red:X2}{s.Color.Green:X2}{s.Color.Blue:X2}"),
                        s.Color.Alpha == 255 ? null : new System.Xml.Linq.XElement(a + "alpha", new System.Xml.Linq.XAttribute("val", (int)Math.Round(s.Color.Alpha / 255d * 100000))))))),
                new System.Xml.Linq.XElement(a + "lin", new System.Xml.Linq.XAttribute("ang", angle), new System.Xml.Linq.XAttribute("scaled", true))),
            _ => new(a + "noFill"),
        };

        System.Xml.Linq.XElement Geometry() => shape.Geometry switch
        {
            OfficeGeometry.Preset(var preset) => new(a + "prstGeom", new System.Xml.Linq.XAttribute("prst", preset), new System.Xml.Linq.XElement(a + "avLst")),
            OfficeGeometry.Custom(var pw, var ph, var steps) => new(a + "custGeom",
                new System.Xml.Linq.XElement(a + "avLst"), new System.Xml.Linq.XElement(a + "gdLst"), new System.Xml.Linq.XElement(a + "ahLst"),
                new System.Xml.Linq.XElement(a + "cxnLst",
                    new System.Xml.Linq.XElement(a + "cxn", new System.Xml.Linq.XAttribute("ang", 16200000), new System.Xml.Linq.XElement(a + "pos", new System.Xml.Linq.XAttribute("x", "hc"), new System.Xml.Linq.XAttribute("y", "t"))),
                    new System.Xml.Linq.XElement(a + "cxn", new System.Xml.Linq.XAttribute("ang", 10800000), new System.Xml.Linq.XElement(a + "pos", new System.Xml.Linq.XAttribute("x", "l"), new System.Xml.Linq.XAttribute("y", "vc"))),
                    new System.Xml.Linq.XElement(a + "cxn", new System.Xml.Linq.XAttribute("ang", 5400000), new System.Xml.Linq.XElement(a + "pos", new System.Xml.Linq.XAttribute("x", "hc"), new System.Xml.Linq.XAttribute("y", "b"))),
                    new System.Xml.Linq.XElement(a + "cxn", new System.Xml.Linq.XAttribute("ang", 0), new System.Xml.Linq.XElement(a + "pos", new System.Xml.Linq.XAttribute("x", "r"), new System.Xml.Linq.XAttribute("y", "vc")))),
                new System.Xml.Linq.XElement(a + "rect", new System.Xml.Linq.XAttribute("l", "0"), new System.Xml.Linq.XAttribute("t", "0"), new System.Xml.Linq.XAttribute("r", "r"), new System.Xml.Linq.XAttribute("b", "b")),
                new System.Xml.Linq.XElement(a + "pathLst", new System.Xml.Linq.XElement(a + "path",
                    new System.Xml.Linq.XAttribute("w", pw), new System.Xml.Linq.XAttribute("h", ph),
                    steps.Select(step => step.Kind switch
                    {
                        "close" => new System.Xml.Linq.XElement(a + "close"),
                        "cubicBezTo" => new System.Xml.Linq.XElement(a + "cubicBezTo",
                            new System.Xml.Linq.XElement(a + "pt", new System.Xml.Linq.XAttribute("x", step.Control1X), new System.Xml.Linq.XAttribute("y", step.Control1Y)),
                            new System.Xml.Linq.XElement(a + "pt", new System.Xml.Linq.XAttribute("x", step.Control2X), new System.Xml.Linq.XAttribute("y", step.Control2Y)),
                            new System.Xml.Linq.XElement(a + "pt", new System.Xml.Linq.XAttribute("x", step.X), new System.Xml.Linq.XAttribute("y", step.Y))),
                        "arcTo" => new System.Xml.Linq.XElement(a + "arcTo",
                            new System.Xml.Linq.XAttribute("wR", step.Rx), new System.Xml.Linq.XAttribute("hR", step.Ry),
                            new System.Xml.Linq.XAttribute("stAng", step.StartAngle), new System.Xml.Linq.XAttribute("swAng", step.SweepAngle)),
                        _ => new System.Xml.Linq.XElement(a + step.Kind,
                            new System.Xml.Linq.XElement(a + "pt", new System.Xml.Linq.XAttribute("x", step.X), new System.Xml.Linq.XAttribute("y", step.Y))),
                    })))),
            _ => throw new InvalidOperationException(),
        };

        var ln = new System.Xml.Linq.XElement(a + "ln", new System.Xml.Linq.XAttribute("w", shape.StrokeWidth), Paint(a, shape.Stroke));
        if (shape.Dashed) ln.Add(new System.Xml.Linq.XElement(a + "prstDash", new System.Xml.Linq.XAttribute("val", "dash")));
        if (shape.ArrowTail) ln.Add(new System.Xml.Linq.XElement(a + "tailEnd", new System.Xml.Linq.XAttribute("type", "triangle")));
        return new System.Xml.Linq.XElement(ownerNs + "spPr",
            new System.Xml.Linq.XElement(a + "xfrm",
                shape.Rotation != 0 ? new System.Xml.Linq.XAttribute("rot", shape.Rotation) : null,
                shape.FlipX ? new System.Xml.Linq.XAttribute("flipH", true) : null,
                shape.FlipY ? new System.Xml.Linq.XAttribute("flipV", true) : null,
                new System.Xml.Linq.XElement(a + "off", new System.Xml.Linq.XAttribute("x", shape.X), new System.Xml.Linq.XAttribute("y", shape.Y)),
                new System.Xml.Linq.XElement(a + "ext", new System.Xml.Linq.XAttribute("cx", shape.Width), new System.Xml.Linq.XAttribute("cy", shape.Height))),
            Geometry(),
            Paint(a, shape.Fill),
            ln);
    }
}
