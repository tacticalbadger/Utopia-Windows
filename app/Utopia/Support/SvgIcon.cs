using System.Globalization;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;

namespace Utopia.Support;

/// <summary>
/// The picture an extension gives its tab. Most are small SVG files, which
/// Windows' own picture reader does not take, so the plain shapes icons are
/// made of are drawn here: paths, circles, rectangles and lines, with their
/// fills, strokes and places. Masks, text and gradients are left out.
/// </summary>
internal static class SvgIcon
{
    private const long LargestFile = 2 * 1024 * 1024;

    /// <summary>A picture file, or null when it is missing or is not one that can be drawn.</summary>
    /// <param name="ink">What a shape that names no colour of its own is drawn in.</param>
    public static ImageSource? Load(string path, Color ink)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > LargestFile) return null;
            if (file.Extension.Equals(".svg", StringComparison.OrdinalIgnoreCase)) return Parse(File.ReadAllText(path), ink);
            var picture = new BitmapImage();
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.DecodePixelWidth = 52;
            picture.UriSource = new Uri(path);
            picture.EndInit();
            picture.Freeze();
            return picture;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or InvalidOperationException or FormatException or XmlException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>The picture an SVG document describes. Throws what its parts throw when they cannot be read.</summary>
    public static ImageSource? Parse(string text, Color ink)
    {
        // No document type, so nothing in the file can name another file.
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        if (XDocument.Load(reader).Root is not { } root || root.Name.LocalName != "svg") return null;
        var group = new DrawingGroup();
        var box = Numbers(root.Attribute("viewBox")?.Value);
        var frame = box.Length == 4 && box[2] > 0 && box[3] > 0
            ? new Rect(box[0], box[1], box[2], box[3])
            : new Rect(0, 0, Number(root, "width", 16), Number(root, "height", 16));
        if (frame.Width <= 0 || frame.Height <= 0) return null;
        // The whole of the frame counts, so that a mark in its corner stays there.
        var side = Math.Max(frame.Width, frame.Height);
        var square = new Rect(frame.X - (side - frame.Width) / 2, frame.Y - (side - frame.Height) / 2, side, side);
        group.Children.Add(new GeometryDrawing(System.Windows.Media.Brushes.Transparent, null, new RectangleGeometry(square)));
        group.ClipGeometry = new RectangleGeometry(square);
        Draw(root, group, new Style(Colors.Black, null, 1, false, ink), depth: 0);
        group.Freeze();
        var picture = new DrawingImage(group);
        picture.Freeze();
        return picture;
    }

    private sealed record Style(Color? Fill, Color? Stroke, double Width, bool EvenOdd, Color Ink);

    private static void Draw(XElement parent, DrawingGroup into, Style inherited, int depth)
    {
        if (depth > 24) return;
        var style = Styled(parent, inherited);
        foreach (var element in parent.Elements())
        {
            var name = element.Name.LocalName;
            if (Own(element, "display") == "none") continue;
            if (name is "g" or "svg" or "a")
            {
                var inner = new DrawingGroup();
                Place(element, inner);
                Draw(element, inner, style, depth + 1);
                into.Children.Add(inner);
                continue;
            }
            var own = Styled(element, style);
            if (Shape(element, name, own.EvenOdd) is not { } shape) continue;
            var pen = own.Stroke is { } stroke && own.Width > 0 ? new Pen(new SolidColorBrush(stroke), own.Width)
            {
                StartLineCap = Own(element, "stroke-linecap") == "round" ? PenLineCap.Round : PenLineCap.Flat,
                EndLineCap = Own(element, "stroke-linecap") == "round" ? PenLineCap.Round : PenLineCap.Flat,
                LineJoin = Own(element, "stroke-linejoin") == "round" ? PenLineJoin.Round : PenLineJoin.Miter,
            } : null;
            var drawn = new DrawingGroup();
            Place(element, drawn);
            drawn.Children.Add(new GeometryDrawing(own.Fill is { } fill ? new SolidColorBrush(fill) : null, pen, shape));
            into.Children.Add(drawn);
        }
    }

    private static Geometry? Shape(XElement element, string name, bool evenOdd)
    {
        switch (name)
        {
            case "path":
                if (element.Attribute("d")?.Value is not { Length: > 0 } data) return null;
                // Windows' own notation for a path is SVG's; F1 says which of the two rules fills it.
                return Geometry.Parse((evenOdd ? "F0 " : "F1 ") + data);
            case "circle":
                var r = Number(element, "r");
                return r > 0 ? new EllipseGeometry(new Point(Number(element, "cx"), Number(element, "cy")), r, r) : null;
            case "ellipse":
                return new EllipseGeometry(new Point(Number(element, "cx"), Number(element, "cy")), Number(element, "rx"), Number(element, "ry"));
            case "rect":
                var (width, height) = (Number(element, "width"), Number(element, "height"));
                if (width <= 0 || height <= 0) return null;
                var rx = Number(element, "rx", Number(element, "ry"));
                return new RectangleGeometry(new Rect(Number(element, "x"), Number(element, "y"), width, height), rx, Number(element, "ry", rx));
            case "line":
                return new LineGeometry(new Point(Number(element, "x1"), Number(element, "y1")), new Point(Number(element, "x2"), Number(element, "y2")));
            case "polygon" or "polyline":
                var at = Numbers(element.Attribute("points")?.Value);
                if (at.Length < 4) return null;
                var points = Enumerable.Range(0, at.Length / 2).Select(i => new Point(at[i * 2], at[i * 2 + 1])).ToList();
                var figure = new PathFigure(points[0], [new PolyLineSegment(points.Skip(1), isStroked: true)], closed: name == "polygon");
                return new PathGeometry([figure], evenOdd ? FillRule.EvenOdd : FillRule.Nonzero, null);
            default:
                return null;
        }
    }

    /// <summary>An attribute, or the same thing said in the element's "style".</summary>
    private static string? Own(XElement element, string name)
    {
        foreach (var part in (element.Attribute("style")?.Value ?? "").Split(';'))
        {
            var colon = part.IndexOf(':');
            if (colon > 0 && part[..colon].Trim() == name) return part[(colon + 1)..].Trim();
        }
        return element.Attribute(name)?.Value.Trim();
    }

    private static Style Styled(XElement element, Style outer)
    {
        var opacity = Fraction(Own(element, "opacity"));
        Color? Paint(string name, Color? inherited)
        {
            var color = Own(element, name) is { } text ? Read(text, outer.Ink, inherited) : inherited;
            var strength = opacity * Fraction(Own(element, name + "-opacity"));
            return color is { } c && strength < 1 ? c.WithAlpha(c.A / 255.0 * strength) : color;
        }
        return outer with
        {
            Fill = Paint("fill", outer.Fill),
            Stroke = Paint("stroke", outer.Stroke),
            Width = Own(element, "stroke-width") is { } width && Length(width) is { } wide ? wide : outer.Width,
            EvenOdd = Own(element, "fill-rule") is { } rule ? rule == "evenodd" : outer.EvenOdd,
        };
    }

    private static Color? Read(string text, Color ink, Color? inherited)
    {
        if (text is "none" or "transparent") return null;
        if (text == "inherit") return inherited;
        // A gradient is another part of the file; the shape is still worth showing.
        if (text == "currentColor" || text.StartsWith("url(", StringComparison.Ordinal)) return ink;
        if (text.StartsWith('#')) return ColorExtensions.Hex(text) ?? ink;
        if (text.StartsWith("rgb", StringComparison.Ordinal))
        {
            var parts = Numbers(text[(text.IndexOf('(') + 1)..].TrimEnd(')'));
            if (parts.Length < 3) return ink;
            byte Part(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
            return Color.FromArgb(parts.Length > 3 ? Part(parts[3] * 255) : (byte)255, Part(parts[0]), Part(parts[1]), Part(parts[2]));
        }
        try { return ColorConverter.ConvertFromString(text) as Color? ?? ink; }
        catch (FormatException) { return ink; }
    }

    /// <summary>Puts a group where its "transform" says. One written in a way not known here is left where it is.</summary>
    private static void Place(XElement element, DrawingGroup group)
    {
        if (element.Attribute("transform")?.Value is not { } text) return;
        var matrix = Matrix.Identity;
        foreach (var part in text.Split(')', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var open = part.IndexOf('(');
            if (open < 0) return;
            var n = Numbers(part[(open + 1)..]);
            var step = Matrix.Identity;
            switch (part[..open].Trim(' ', ','), n.Length)
            {
                case ("translate", 1 or 2): step.Translate(n[0], n.Length > 1 ? n[1] : 0); break;
                case ("scale", 1 or 2): step.Scale(n[0], n.Length > 1 ? n[1] : n[0]); break;
                case ("rotate", 1): step.Rotate(n[0]); break;
                case ("rotate", 3): step.RotateAt(n[0], n[1], n[2]); break;
                case ("matrix", 6): step = new Matrix(n[0], n[1], n[2], n[3], n[4], n[5]); break;
                default: return;
            }
            // The last one written is the first one done.
            matrix = step * matrix;
        }
        group.Transform = new MatrixTransform(matrix);
    }

    private static double Number(XElement element, string name, double missing = 0) => Length(element.Attribute(name)?.Value) ?? missing;

    private static double? Length(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.EndsWith("px", StringComparison.Ordinal)) trimmed = trimmed[..^2];
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
    }

    private static double Fraction(string? text) => Length(text) is { } value ? Math.Clamp(value, 0, 1) : 1;

    private static double[] Numbers(string? text) =>
        [.. (text ?? "").Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(Length).OfType<double>()];
}
