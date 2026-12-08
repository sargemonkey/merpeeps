using System.Globalization;
using System.Xml.Linq;

namespace Merpie.Core.Export;

public static partial class PowerPointExporter
{
    private readonly record struct RoutePoint(long X, long Y);

    private static bool TryPresetConnector(XElement properties)
    {
        var geometry = properties.Element(A + "custGeom");
        if (geometry is null) return true;
        var paths = geometry.Element(A + "pathLst")?.Elements(A + "path").ToArray();
        var transform = properties.Element(A + "xfrm");
        if (paths is not { Length: 1 } || transform is null || transform.HasAttributes) return false;
        var path = paths[0];
        if (path.Elements().Any(e => e.Name != A + "moveTo" && e.Name != A + "lnTo") ||
            path.Elements(A + "moveTo").Count() != 1 || path.Elements().FirstOrDefault()?.Name != A + "moveTo")
            return false;
        var pathWidth = Value(path, "w"); var pathHeight = Value(path, "h");
        if (pathWidth <= 0 || pathHeight <= 0) return false;
        var originalX = Value(transform.Element(A + "off")!, "x"); var originalY = Value(transform.Element(A + "off")!, "y");
        var originalWidth = Value(transform.Element(A + "ext")!, "cx"); var originalHeight = Value(transform.Element(A + "ext")!, "cy");
        var points = new List<RoutePoint>();
        foreach (var command in path.Elements())
        {
            var point = command.Element(A + "pt")!;
            var next = new RoutePoint(originalX + (long)Math.Round(Value(point, "x") * (double)originalWidth / pathWidth),
                originalY + (long)Math.Round(Value(point, "y") * (double)originalHeight / pathHeight));
            if (points.Count == 0 || points[^1] != next) points.Add(next);
        }
        for (var i = points.Count - 2; i > 0; i--)
        {
            var before = points[i - 1]; var point = points[i]; var after = points[i + 1];
            if ((before.X == point.X && point.X == after.X && Between(point.Y, before.Y, after.Y)) ||
                (before.Y == point.Y && point.Y == after.Y && Between(point.X, before.X, after.X)))
                points.RemoveAt(i);
        }
        if (points.Count < 2) return false;
        var start = points[0]; var end = points[^1];
        var dx = end.X - start.X; var dy = end.Y - start.Y;
        var horizontalFirst = true;
        var adjustments = new List<int>();
        if (points.Count > 2)
        {
            if (points.Count > 6 || dx == 0 || dy == 0) return false;
            horizontalFirst = points[1].Y == start.Y;
            for (var i = 1; i < points.Count; i++)
            {
                var horizontal = points[i].Y == points[i - 1].Y;
                var vertical = points[i].X == points[i - 1].X;
                if (horizontal == vertical || horizontal != (i % 2 == 1 ? horizontalFirst : !horizontalFirst))
                    return false;
            }
            for (var i = 1; i < points.Count - 2; i++)
            {
                var useX = i % 2 == 1 ? horizontalFirst : !horizontalFirst;
                var fraction = useX ? (points[i].X - start.X) / (double)dx : (points[i].Y - start.Y) / (double)dy;
                var adjustment = Math.Round(fraction * 100000);
                if (adjustment < int.MinValue || adjustment > int.MaxValue) return false;
                adjustments.Add((int)adjustment);
            }
            var values = adjustments.Select(value => value / 100000d).ToArray();
            var canonical = points.Count switch
            {
                3 => new[] { (0d, 0d), (1d, 0d), (1d, 1d) },
                4 => [(0d, 0d), (values[0], 0d), (values[0], 1d), (1d, 1d)],
                5 => [(0d, 0d), (values[0], 0d), (values[0], values[1]), (1d, values[1]), (1d, 1d)],
                _ => [(0d, 0d), (values[0], 0d), (values[0], values[1]), (values[2], values[1]), (values[2], 1d), (1d, 1d)],
            };
            // Preset adjustments have integer precision. Keep the output route within 0.01 pixel.
            for (var i = 0; i < canonical.Length; i++)
            {
                var (u, v) = canonical[i];
                var x = start.X + dx * (horizontalFirst ? u : v);
                var y = start.Y + dy * (horizontalFirst ? v : u);
                if (Math.Abs(points[i].X - x) > 94 || Math.Abs(points[i].Y - y) > 94) return false;
            }
        }
        var width = Math.Abs(dx); var height = Math.Abs(dy);
        var newTransform = horizontalFirst
            ? new XElement(A + "xfrm", dx < 0 ? new XAttribute("flipH", true) : null, dy < 0 ? new XAttribute("flipV", true) : null,
                Point("off", Math.Min(start.X, end.X), Math.Min(start.Y, end.Y)), Extent("ext", width, height))
            : new XElement(A + "xfrm", new XAttribute("rot", 5400000),
                dy < 0 ? new XAttribute("flipH", true) : null, dx > 0 ? new XAttribute("flipV", true) : null,
                Point("off", (long)Math.Round((start.X + (double)end.X - height) / 2),
                    (long)Math.Round((start.Y + (double)end.Y - width) / 2)),
                Extent("ext", height, width));
        var preset = new XElement(A + "prstGeom", new XAttribute("prst", points.Count == 2 ? "line" : "bentConnector" + (points.Count - 1)),
            new XElement(A + "avLst", adjustments.Select((value, index) => new XElement(A + "gd",
                new XAttribute("name", "adj" + (index + 1)), new XAttribute("fmla", "val " + value.ToString(CultureInfo.InvariantCulture))))));
        transform.ReplaceWith(newTransform);
        geometry.ReplaceWith(preset);
        return true;
    }

    private static long Value(XElement element, string attribute) =>
        long.Parse(element.Attribute(attribute)!.Value, CultureInfo.InvariantCulture);
    private static bool Between(long value, long first, long last) => value >= Math.Min(first, last) && value <= Math.Max(first, last);
}
