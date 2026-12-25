using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ScreenCheat;

/// <summary>What the built-in cats (<see cref="CatPet"/>, <see cref="DeskCatPet"/>) draw alike: pictures, shadow, blinks, the "z"s of a doze.</summary>
internal static class CatArt
{
    // The same box as the hacker, so switching keeps the pet's size and corner. A picture is
    // fitted inside FitWidth × FitHeight, centred, standing on Floor (logical pixels).
    public const float FitWidth = 140, FitHeight = 125, Floor = 132;

    // While it dozes, a "z" rises from beside its head every ZEvery seconds and fades over ZLife.
    public const double ZFps = 12;
    private const double ZDelay = 1.2, ZEvery = 1.5, ZLife = 3.0;

    private const double BlinkPeriod = 4.3, BlinkLength = 0.14, SecondBlinkStart = 0.3;
    private const string ResourcePrefix = "Pets.";

    private static readonly FontFamily ZFont = new("Segoe UI");

    /// <summary>The logical size a picture of <paramref name="picture"/> pixels is shown at.</summary>
    public static SizeF Fit(Size picture)
    {
        float fit = Math.Min(FitWidth / picture.Width, FitHeight / picture.Height);
        return new SizeF(picture.Width * fit, picture.Height * fit);
    }

    /// <summary>The on-screen pixel size of a picture fitted to <paramref name="fitted"/> at <paramref name="scale"/>.</summary>
    public static Size ScreenSize(SizeF fitted, float scale) =>
        new(Math.Max(1, (int)Math.Round(fitted.Width * scale)), Math.Max(1, (int)Math.Round(fitted.Height * scale)));

    /// <summary>The embedded Pets\&lt;file&gt; as a premultiplied bitmap, or null if there is no such resource.</summary>
    public static Bitmap? LoadResource(string file)
    {
        using Stream? stream = typeof(CatArt).Assembly.GetManifestResourceStream(ResourcePrefix + file);
        if (stream is null)
            return null;
        using var decoded = new Bitmap(stream);
        return Resample(decoded, decoded.Size);
    }

    public static Bitmap Resample(Bitmap source, Size size)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        try
        {
            using Graphics g = Graphics.FromImage(result);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY); // no faint halo along the picture's border
            g.DrawImage(source, new Rectangle(Point.Empty, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public static int Eighths(float pixels) => (int)MathF.Round(pixels * 8);

    /// <summary>A blink every few seconds; every third one is a double blink.</summary>
    public static bool Blinking(double seconds)
    {
        double cycle = seconds % BlinkPeriod;
        if (cycle < BlinkLength)
            return true;
        bool twice = (long)(seconds / BlinkPeriod) % 3 == 2;
        return twice && cycle >= SecondBlinkStart && cycle < SecondBlinkStart + BlinkLength;
    }

    /// <summary>The shadow under the feet (device pixels); it shrinks and fades while the cat is <paramref name="lift"/> logical pixels in the air.</summary>
    public static void DrawShadow(Graphics g, float scale, float middle, float floor, float fittedWidth, float lift)
    {
        float away = 1 - 0.3f * Math.Min(1, lift / 5);
        float width = fittedWidth * 0.62f * away * scale, height = 10 * away * scale;
        using var shadow = new SolidBrush(Color.FromArgb((int)(55 * away), 0, 0, 0));
        g.FillEllipse(shadow, middle - width / 2, floor - scale - height / 2, width, height);
    }

    /// <summary>Draws <paramref name="picture"/> into <paramref name="dest"/> at <paramref name="opacity"/> (0 to 1).</summary>
    public static void DrawFaded(Graphics g, Bitmap picture, RectangleF dest, float opacity)
    {
        if (opacity >= 1)
        {
            g.DrawImage(picture, dest);
            return;
        }
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
        PointF[] corners = [dest.Location, new(dest.Right, dest.Top), new(dest.Left, dest.Bottom)];
        g.DrawImage(picture, corners, new RectangleF(0, 0, picture.Width, picture.Height), GraphicsUnit.Pixel, attributes);
    }

    /// <summary>
    /// The "z"s of a doze, rising and drifting right from beside the head of a picture of
    /// <paramref name="fitted"/> size standing on <paramref name="floor"/> (logical pixels).
    /// </summary>
    public static void DrawZs(Graphics g, float scale, float middle, float floor, SizeF fitted, double dozing)
    {
        double since = dozing - ZDelay;
        if (since < 0)
            return;
        g.ScaleTransform(scale, scale);
        float startX = middle + fitted.Width * 0.28f, startY = floor - fitted.Height * 0.8f;
        long newest = (long)(since / ZEvery);
        for (long i = Math.Max(0, newest - (long)(ZLife / ZEvery)); i <= newest; i++)
        {
            double age = since - i * ZEvery;
            if (age >= ZLife)
                continue;
            float u = (float)(age / ZLife);
            float opacity = Math.Min(1, (float)age / 0.4f) * Math.Min(1, (1 - u) / 0.35f);
            DrawZ(g, startX + 10 * u + 1.5f * MathF.Sin(u * 7), startY - 20 * u, 7 + 5 * u, opacity);
        }
        g.ResetTransform();
    }

    private static void DrawZ(Graphics g, float x, float y, float size, float opacity)
    {
        using var path = new GraphicsPath();
        using var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        path.AddString("z", ZFont, (int)FontStyle.Bold, size, new RectangleF(x - size, y - size, size * 2, size * 2), format);
        using (var outline = new Pen(Color.FromArgb((int)(200 * opacity), 50, 52, 70), 1.6f) { LineJoin = LineJoin.Round })
            g.DrawPath(outline, path);
        using (var fill = new SolidBrush(Color.FromArgb((int)(240 * opacity), 255, 255, 255)))
            g.FillPath(fill, path);
    }
}
