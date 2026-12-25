using System.Drawing.Drawing2D;
using System.Drawing.Text;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

internal enum MarkTool { None, Rectangle, Arrow, Text, Mosaic, Pen }

/// <summary>One annotation on a screenshot, in snapshot (window) coordinates.</summary>
internal sealed class Mark
{
    public Mark(MarkTool tool, Color color, float size, Point start)
    {
        Tool = tool;
        Color = color;
        Size = size;
        Points.Add(start);
        if (tool is MarkTool.Rectangle or MarkTool.Arrow)
            Points.Add(start);
    }

    public MarkTool Tool { get; }

    public Color Color { get; set; }

    /// <summary>Line width (rectangle, arrow, pen), font size in pixels (text) or brush diameter (mosaic).</summary>
    public float Size { get; set; }

    /// <summary>Rectangle and arrow: start and end. Mosaic and pen: the brush path. Text: top-left corner.</summary>
    public List<Point> Points { get; } = [];

    /// <summary>Text marks only; lines separated by '\n'.</summary>
    public string Text { get; set; } = "";
}

/// <summary>
/// Draws marks. The live view and the copied picture both go through here, so what the user sees
/// is exactly what they get.
/// </summary>
internal sealed class MarkPainter : IDisposable
{
    /// <summary>Mosaic cell size, in physical pixels.</summary>
    public const int MosaicBlock = 12;

    private static readonly StringFormat TextFormat = CreateTextFormat();

    private readonly DibBitmap _snapshot;
    private readonly Bitmap _measureSurface = new(1, 1);
    private readonly Graphics _measure;
    private DibBitmap? _pixelated; // the snapshot shrunk to one pixel per mosaic cell, made on first use

    public MarkPainter(DibBitmap snapshot)
    {
        _snapshot = snapshot;
        _measure = Graphics.FromImage(_measureSurface);
        _measure.TextRenderingHint = TextRenderingHint.AntiAlias;
    }

    public void Dispose()
    {
        _measure.Dispose();
        _measureSurface.Dispose();
        _pixelated?.Dispose();
    }

    public void Draw(Graphics g, Mark mark)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        switch (mark.Tool)
        {
            case MarkTool.Rectangle:
                using (var pen = new Pen(mark.Color, mark.Size) { LineJoin = LineJoin.Miter })
                    g.DrawRectangle(pen, Span(mark.Points[0], mark.Points[1]));
                break;
            case MarkTool.Arrow:
                DrawArrow(g, mark);
                break;
            case MarkTool.Text:
                DrawText(g, mark);
                break;
            case MarkTool.Mosaic:
                DrawMosaic(g, mark);
                break;
            case MarkTool.Pen:
                DrawPen(g, mark);
                break;
        }
    }

    /// <summary>Everything the mark can paint on, for repainting.</summary>
    public Rectangle Bounds(Mark mark)
    {
        switch (mark.Tool)
        {
            case MarkTool.Rectangle:
            case MarkTool.Arrow:
                int reach = (int)Math.Ceiling(mark.Tool == MarkTool.Arrow ? HeadLength(mark.Size) : mark.Size) + 2;
                return Rectangle.Inflate(Span(mark.Points[0], mark.Points[1]), reach, reach);
            case MarkTool.Text:
                SizeF size = MeasureText(mark, out _);
                int pad = (int)Math.Ceiling(mark.Size * 0.3f) + 3;
                return Rectangle.Inflate(new Rectangle(mark.Points[0], Size.Ceiling(size)), pad, pad);
            case MarkTool.Pen:
                return PenBounds(mark.Points, mark.Size);
            default:
                return MosaicBounds(mark.Points, mark.Size);
        }
    }

    /// <summary>Repaint area for a pen stroke, or for its last segment.</summary>
    public static Rectangle PenBounds(IReadOnlyList<Point> points, float size)
    {
        int left = points.Min(p => p.X), right = points.Max(p => p.X), top = points.Min(p => p.Y), bottom = points.Max(p => p.Y);
        int reach = (int)Math.Ceiling(size / 2) + 2;
        return Rectangle.FromLTRB(left - reach, top - reach, right + reach + 1, bottom + reach + 1);
    }

    /// <summary>Repaint area for the last segment of a mosaic stroke.</summary>
    public static Rectangle MosaicBounds(IReadOnlyList<Point> points, float size)
    {
        int left = points.Min(p => p.X), right = points.Max(p => p.X), top = points.Min(p => p.Y), bottom = points.Max(p => p.Y);
        int reach = (int)Math.Ceiling(size / 2) + MosaicBlock + 2;
        return Rectangle.FromLTRB(left - reach, top - reach, right + reach + 1, bottom + reach + 1);
    }

    /// <summary>Where the caret goes after the last character, and its height.</summary>
    public Point Caret(Mark text, out int height)
    {
        using Font font = FontFor(text);
        float lineHeight = font.GetHeight(_measure);
        string[] lines = text.Text.Split('\n');
        float width = _measure.MeasureString(lines[^1], font, PointF.Empty, TextFormat).Width;
        height = (int)Math.Ceiling(lineHeight);
        return new Point(text.Points[0].X + (int)Math.Round(width), text.Points[0].Y + (int)Math.Round(lineHeight * (lines.Length - 1)));
    }

    public float LineHeight(float fontSize)
    {
        using var font = new Font(TextFontFamily, fontSize, GraphicsUnit.Pixel);
        return font.GetHeight(_measure);
    }

    /// <summary>Builds the shrunken snapshot the mosaic brush paints with. Cheap to call again.</summary>
    public void PreparePixelation()
    {
        if (_pixelated is not null)
            return;
        Size full = _snapshot.Size;
        var small = new Size((full.Width + MosaicBlock - 1) / MosaicBlock, (full.Height + MosaicBlock - 1) / MosaicBlock);
        _pixelated = new DibBitmap(small);
        // HALFTONE averages each cell instead of picking one pixel, like a real mosaic.
        SetStretchBltMode(_pixelated.Dc, HALFTONE);
        SetBrushOrgEx(_pixelated.Dc, 0, 0, IntPtr.Zero);
        StretchBlt(_pixelated.Dc, 0, 0, small.Width, small.Height, _snapshot.Dc, 0, 0, full.Width, full.Height, SRCCOPY);
    }

    private const string TextFontFamily = "Microsoft YaHei UI";

    private static Font FontFor(Mark mark) => new(TextFontFamily, mark.Size, GraphicsUnit.Pixel);

    private SizeF MeasureText(Mark mark, out float lineHeight)
    {
        using Font font = FontFor(mark);
        lineHeight = font.GetHeight(_measure);
        string[] lines = mark.Text.Split('\n');
        float width = 0;
        foreach (string line in lines)
            width = Math.Max(width, _measure.MeasureString(line, font, PointF.Empty, TextFormat).Width);
        return new SizeF(Math.Max(width, 1), lineHeight * lines.Length);
    }

    private void DrawText(Graphics g, Mark mark)
    {
        if (mark.Text.Length == 0)
            return;
        using Font font = FontFor(mark);
        using var brush = new SolidBrush(mark.Color);
        float lineHeight = font.GetHeight(_measure);
        TextRenderingHint hint = g.TextRenderingHint;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        string[] lines = mark.Text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
            g.DrawString(lines[i], font, brush, new PointF(mark.Points[0].X, mark.Points[0].Y + i * lineHeight), TextFormat);
        g.TextRenderingHint = hint;
    }

    private static float HeadLength(float width) => Math.Max(12f, width * 4f);

    private static void DrawArrow(Graphics g, Mark mark)
    {
        PointF a = mark.Points[0], b = mark.Points[1];
        float dx = b.X - a.X, dy = b.Y - a.Y, length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 1)
            return;
        var u = new PointF(dx / length, dy / length);
        var n = new PointF(-u.Y, u.X);
        float head = Math.Min(HeadLength(mark.Size), length);
        float halfWidth = head * 0.4f;
        var headBase = new PointF(b.X - u.X * head, b.Y - u.Y * head);

        using var brush = new SolidBrush(mark.Color);
        if (length > head)
        {
            using var pen = new Pen(mark.Color, mark.Size) { StartCap = LineCap.Round };
            // Into the head a little, so no seam shows between shaft and head.
            g.DrawLine(pen, a, new PointF(headBase.X + u.X * head * 0.3f, headBase.Y + u.Y * head * 0.3f));
        }
        g.FillPolygon(brush, new[]
        {
            b,
            new PointF(headBase.X + n.X * halfWidth, headBase.Y + n.Y * halfWidth),
            new PointF(headBase.X - n.X * halfWidth, headBase.Y - n.Y * halfWidth),
        });
    }

    /// <summary>A freehand line through the dragged path; a click without moving leaves a dot.</summary>
    private static void DrawPen(Graphics g, Mark mark)
    {
        if (mark.Points.Count == 1 || mark.Points.All(p => p == mark.Points[0]))
        {
            Point p = mark.Points[0];
            using var dot = new SolidBrush(mark.Color);
            g.FillEllipse(dot, p.X - mark.Size / 2, p.Y - mark.Size / 2, mark.Size, mark.Size);
            return;
        }
        using var pen = new Pen(mark.Color, mark.Size) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, mark.Points.ToArray());
    }

    private void DrawMosaic(Graphics g, Mark mark)
    {
        PreparePixelation();
        DibBitmap small = _pixelated!;
        using GraphicsPath stroke = new() { FillMode = FillMode.Winding };
        if (mark.Points.Count == 1 || mark.Points.All(p => p == mark.Points[0]))
        {
            Point p = mark.Points[0];
            stroke.AddEllipse(p.X - mark.Size / 2, p.Y - mark.Size / 2, mark.Size, mark.Size);
        }
        else
        {
            stroke.AddLines(mark.Points.Select(p => (PointF)p).ToArray());
            using var pen = new Pen(Color.Black, mark.Size) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            stroke.Widen(pen);
        }

        // Paint the cells under the stroke, enlarged without smoothing, through the stroke's outline.
        RectangleF bounds = stroke.GetBounds();
        float sx = _snapshot.Size.Width / (float)small.Size.Width, sy = _snapshot.Size.Height / (float)small.Size.Height;
        int c0 = Math.Clamp((int)Math.Floor(bounds.Left / sx), 0, small.Size.Width);
        int c1 = Math.Clamp((int)Math.Ceiling(bounds.Right / sx), 0, small.Size.Width);
        int r0 = Math.Clamp((int)Math.Floor(bounds.Top / sy), 0, small.Size.Height);
        int r1 = Math.Clamp((int)Math.Ceiling(bounds.Bottom / sy), 0, small.Size.Height);
        if (c1 <= c0 || r1 <= r0)
            return;

        GraphicsState state = g.Save();
        g.SetClip(stroke, CombineMode.Intersect);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(small.Bitmap, new RectangleF(c0 * sx, r0 * sy, (c1 - c0) * sx, (r1 - r0) * sy),
            new RectangleF(c0, r0, c1 - c0, r1 - r0), GraphicsUnit.Pixel);
        g.Restore(state);
    }

    private static Rectangle Span(Point a, Point b) =>
        Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    private static StringFormat CreateTextFormat()
    {
        var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        return format;
    }
}
