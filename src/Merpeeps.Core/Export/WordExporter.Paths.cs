using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Merpeeps.Core.Model;

namespace Merpeeps.Core.Export;

public static partial class WordExporter
{
    private sealed record PathStep(string Kind, DiagramPoint Point, double Rx = 0, double Ry = 0, double Start = 0, double Sweep = 0);

    private static XElement PathShape(uint id, string data, double dx, double dy, IReadOnlyDictionary<string, string> style, double scale)
    {
        var tokenPattern = @"[A-Za-z]|[-+]?(?:\d*\.?\d+)(?:[eE][-+]?\d+)?";
        var tokens = Regex.Matches(data, tokenPattern, RegexOptions.CultureInvariant).Select(m => m.Value).ToArray();
        var steps = new List<PathStep>();
        var bounds = new List<DiagramPoint>();
        var current = new DiagramPoint(0, 0); var start = current;
        var index = 0; var command = "";
        double Read()
        {
            if (index >= tokens.Length || !double.TryParse(tokens[index++], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                throw new NotSupportedException("Malformed diagram path cannot be exported to Word.");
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
                case "A":
                    var rx = Math.Abs(Read()); var ry = Math.Abs(Read()); var rotation = Read(); var large = Read(); var sweep = Read();
                    var end = new DiagramPoint(Read() + dx, Read() + dy);
                    if (rotation != 0 || rx == 0 || ry == 0 || large is not (0 or 1) || sweep is not (0 or 1))
                        throw new NotSupportedException("Native Word export cannot represent this arc.");
                    var halfX = (current.X - end.X) / 2; var halfY = (current.Y - end.Y) / 2;
                    var radiusScale = Math.Sqrt(halfX * halfX / (rx * rx) + halfY * halfY / (ry * ry));
                    if (radiusScale > 1) { rx *= radiusScale; ry *= radiusScale; }
                    var denominator = rx * rx * halfY * halfY + ry * ry * halfX * halfX;
                    if (denominator == 0) throw new NotSupportedException("A zero-length arc cannot be exported to Word.");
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
                    steps.Add(new("close", current)); current = start; command = "";
                    break;
                default: throw new NotSupportedException($"Native Word export cannot represent path command '{command}'.");
            }
        }
        if (bounds.Count == 0) throw new NotSupportedException("An empty diagram path cannot be exported to Word.");
        var x = bounds.Min(p => p.X); var y = bounds.Min(p => p.Y);
        var width = Math.Max(1, bounds.Max(p => p.X) - x); var height = Math.Max(1, bounds.Max(p => p.Y) - y);
        var path = new XElement(A + "path", new XAttribute("w", Emu(width)), new XAttribute("h", Emu(height)));
        foreach (var step in steps)
            path.Add(step.Kind switch
            {
                "close" => new XElement(A + "close"),
                "arcTo" => new XElement(A + "arcTo", new XAttribute("wR", Emu(step.Rx)), new XAttribute("hR", Emu(step.Ry)),
                    new XAttribute("stAng", (long)Math.Round(step.Start * 180 / Math.PI * 60000)),
                    new XAttribute("swAng", (long)Math.Round(step.Sweep * 180 / Math.PI * 60000))),
                _ => new XElement(A + step.Kind, new XElement(A + "pt",
                    new XAttribute("x", Emu(step.Point.X - x)), new XAttribute("y", Emu(step.Point.Y - y)))),
            });
        return Shape(id, x, y, width, height, style, "custom", null, scale, customGeometry: CustomGeometry(path));
    }
}
