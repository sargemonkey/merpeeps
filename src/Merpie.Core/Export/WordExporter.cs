using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Merpie.Core.Model;

namespace Merpie.Core.Export;

public sealed record WordExportResult(byte[] Document, IReadOnlyList<string> Warnings);

public static class WordExporter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace Wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private static readonly XNamespace Wpc = "http://schemas.microsoft.com/office/word/2010/wordprocessingCanvas";
    private static readonly XNamespace Wpg = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    public static bool Supports(DiagramModel model)
    {
        if (model is null) return false;
        try { Parsing.DiagramAdapters.ForModel(model); return true; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    public static WordExportResult Export(DiagramModel model, string? theme = null,
        GanttEvaluationContext? evaluationContext = null)
    {
        var drawing = OfficeDrawing.Build(model, theme, 720, 960, evaluationContext);
        var backdrops = new List<(long X, long Y, long W, long H, ClassColor Fill)>();
        var canvas = new XElement(Wpc + "wpc", drawing.Elements.Select(e => RenderElement(e, 0, 0, topLevel: true, backdrops)));
        var inline = new XElement(Wp + "inline",
            new XElement(Wp + "extent", new XAttribute("cx", OfficeDrawing.Emu(drawing.Width)), new XAttribute("cy", OfficeDrawing.Emu(drawing.Height))),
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
        return new(output.ToArray(), drawing.Scale < .7 ? ["The diagram is scaled to fit one page; check text readability in Word."] : []);
    }

    private static XElement RenderElement(OfficeElement element, long ox, long oy, bool topLevel,
        List<(long X, long Y, long W, long H, ClassColor Fill)> backdrops)
    {
        if (element is OfficeGroup group)
        {
            var gx = ox + group.X; var gy = oy + group.Y;
            return new XElement(Wpg + (topLevel ? "wgp" : "grpSp"),
                new XElement(Wpg + "cNvPr", new XAttribute("id", group.Id), new XAttribute("name", group.Name)),
                new XElement(Wpg + "cNvGrpSpPr"),
                new XElement(Wpg + "grpSpPr", new XElement(A + "xfrm",
                    new XElement(A + "off", new XAttribute("x", group.X), new XAttribute("y", group.Y)),
                    new XElement(A + "ext", new XAttribute("cx", group.Width), new XAttribute("cy", group.Height)),
                    new XElement(A + "chOff", new XAttribute("x", 0), new XAttribute("y", 0)),
                    new XElement(A + "chExt", new XAttribute("cx", group.Width), new XAttribute("cy", group.Height)))),
                group.Children.Select(c => RenderElement(c, gx, gy, topLevel: false, backdrops)));
        }

        var shape = (OfficeShape)element;
        var ax = ox + shape.X; var ay = oy + shape.Y;
        ClassColor? surface = null;
        var effectiveShape = shape;
        if (shape.Text is null)
        {
            if (shape.Fill is OfficePaint.Solid(var solid)) backdrops.Add((ax, ay, shape.Width, shape.Height, solid));
            else if (shape.Fill is OfficePaint.Gradient(var stops, _) && stops.Count > 0) backdrops.Add((ax, ay, shape.Width, shape.Height, stops[0].Color));
        }
        else if (shape.Fill is OfficePaint.Solid(var ownFill))
            surface = ownFill;
        else if (shape.Fill is OfficePaint.None)
        {
            var mx = ax + shape.Width / 2; var my = ay + shape.Height / 2;
            var composited = new ClassColor(255, 255, 255);
            foreach (var backdrop in backdrops)
                if (mx >= backdrop.X && mx <= backdrop.X + backdrop.W && my >= backdrop.Y && my <= backdrop.Y + backdrop.H)
                    composited = DiagramContrast.Composite(backdrop.Fill, composited);
            surface = composited;
            effectiveShape = shape with { Fill = new OfficePaint.Solid(composited with { Alpha = 255 }) };
        }

        var nonVisual = shape.Connection is { } conn
            ? new XElement(Wps + "cNvCnPr",
                new XElement(A + "stCxn", new XAttribute("id", conn.StartId), new XAttribute("idx", conn.StartSite)),
                new XElement(A + "endCxn", new XAttribute("id", conn.EndId), new XAttribute("idx", conn.EndSite)))
            : new XElement(Wps + "cNvSpPr", shape.Text is not null && shape.Fill is OfficePaint.None ? new XAttribute("txBox", true) : null);

        var wsp = new XElement(Wps + "wsp",
            new XElement(Wps + "cNvPr", new XAttribute("id", effectiveShape.Id), new XAttribute("name", effectiveShape.Name)),
            nonVisual,
            OfficeDrawing.BuildShapeProperties(Wps, effectiveShape));

        if (effectiveShape.Text is { } text)
        {
            var jc = text.Alignment == "center" ? "center" : text.Alignment == "right" ? "right" : "left";
            var paragraph = new XElement(W + "p",
                new XElement(W + "pPr", new XElement(W + "spacing", new XAttribute(W + "before", 0), new XAttribute(W + "after", 0)),
                    new XElement(W + "jc", new XAttribute(W + "val", jc))));
            foreach (var run in text.Runs)
            {
                var rPr = new XElement(W + "rPr",
                    new XElement(W + "rFonts", new XAttribute(W + "ascii", run.FontFamily), new XAttribute(W + "hAnsi", run.FontFamily)));
                if (run.Bold) rPr.Add(new XElement(W + "b"));
                if (run.Italic) rPr.Add(new XElement(W + "i"));
                var colorVal = $"{run.Color.Red:X2}{run.Color.Green:X2}{run.Color.Blue:X2}";
                if (surface is { } s)
                {
                    var spread = Math.Max(run.Color.Red, Math.Max(run.Color.Green, run.Color.Blue)) - Math.Min(run.Color.Red, Math.Min(run.Color.Green, run.Color.Blue));
                    if (spread <= 24)
                    {
                        var autoInk = DiagramContrast.Ratio(new(0, 0, 0), s) >= DiagramContrast.Ratio(new(255, 255, 255), s)
                            ? new ClassColor(0, 0, 0) : new ClassColor(255, 255, 255);
                        if (DiagramContrast.Ratio(autoInk, s) >= 4.5) colorVal = "auto";
                    }
                }
                rPr.Add(new XElement(W + "color", new XAttribute(W + "val", colorVal)),
                    new XElement(W + "sz", new XAttribute(W + "val", Math.Max(1, (int)Math.Round(run.ScaledPointSize * 1.5)))));
                if (run.Underline) rPr.Add(new XElement(W + "u", new XAttribute(W + "val", "single")));
                var wRun = new XElement(W + "r", rPr);
                if (run.LineBreakBefore) wRun.Add(new XElement(W + "br"));
                var lines = run.Text.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i > 0) wRun.Add(new XElement(W + "br"));
                    wRun.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), lines[i]));
                }
                paragraph.Add(wRun);
            }
            wsp.Add(new XElement(Wps + "txbx", new XElement(W + "txbxContent", paragraph)));
        }

        var t = effectiveShape.Text;
        wsp.Add(new XElement(Wps + "bodyPr", new XAttribute("wrap", "none"),
            new XAttribute("lIns", t?.LeftInset ?? 0), new XAttribute("tIns", t?.TopInset ?? 0),
            new XAttribute("rIns", t?.RightInset ?? 0), new XAttribute("bIns", t?.BottomInset ?? 0),
            new XAttribute("anchor", "ctr"), new XElement(A + "noAutofit")));
        return wsp;
    }

    private static void Write(ZipArchive zip, string path, string contents)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(contents);
    }
}
