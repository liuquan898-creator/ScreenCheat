using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ScreenCheat;

/// <summary>
/// A built-in cat, drawn from a picture embedded from Pets\ (made with Seedream). It sits on a soft
/// shadow and moves as <see cref="CatMotion"/> says: breathing, reacting to typing, clicks and the
/// cursor, dozing off when left alone. If there is a "&lt;id&gt;.blink.png" it also blinks and shuts its
/// eyes to doze: that picture is the same size, transparent except around the eyes, and drawn on top.
/// </summary>
internal sealed class CatPet : IPetAnimation, IReactivePet
{
    /// <summary>
    /// Prefix of the cats' ids. ':' can't appear in a Windows file name, so a picture or frame
    /// folder in the pets folder (whose id is its name) can never shadow a cat.
    /// </summary>
    public const string IdPrefix = "cat:";

    public static readonly IReadOnlyList<PetChoice> Choices =
    [
        new(IdPrefix + "hoodie", "黑猫卫衣"),
        new(IdPrefix + "laptop", "橘猫敲电脑"),
        new(IdPrefix + "box", "纸箱奶牛猫"),
        new(IdPrefix + "ragdoll", "布偶猫抱鱼"),
        new(IdPrefix + "headphones", "三花听歌"),
        new(IdPrefix + "shades", "墨镜英短"),
    ];

    private const string ResourcePrefix = "Pets.";

    // The same box as the hacker, so switching keeps the pet's size and corner. The picture is
    // fitted inside FitWidth × FitHeight, centred, standing on Floor (logical pixels).
    private const float FitWidth = 140, FitHeight = 125, Floor = 132;
    private const double BlinkPeriod = 4.3, BlinkLength = 0.14, SecondBlinkStart = 0.3;

    // While it dozes, a "z" rises from beside its head every ZEvery seconds and fades over ZLife.
    private const double ZDelay = 1.2, ZEvery = 1.5, ZLife = 3.0, ZFps = 12;

    private static readonly FontFamily ZFont = new("Segoe UI");

    private readonly Bitmap _picture;
    private readonly Bitmap? _blink;
    private readonly SizeF _fitted;
    private readonly CatMotion _motion = new();
    private double _poseTime = double.NaN;
    private CatPose _pose;
    private Size _cachedSize;
    private Bitmap? _cachedPicture, _cachedBlink;

    private CatPet(Bitmap picture, Bitmap? blink)
    {
        _picture = picture;
        _blink = blink;
        float fit = Math.Min(FitWidth / picture.Width, FitHeight / picture.Height);
        _fitted = new SizeF(picture.Width * fit, picture.Height * fit);
    }

    public Size Size => new(PetArt.Width, PetArt.Height);

    // The timer runs in 15.6 ms steps: 30 ms gives ~32 fps, 15 ms ~64 fps while it bounces.
    public int FrameInterval => _motion.Lively ? 15 : 30;

    /// <summary>
    /// What shows on screen at <paramref name="seconds"/>: the picture's edges to an eighth of a
    /// pixel, the eyes, the "z"s at 12 fps. The window skips drawing a frame that would come out the
    /// same, which during a breath is most of them and during the pause all of them.
    /// </summary>
    public int FrameAt(double seconds)
    {
        if (_cachedPicture is null)
            return -1; // not drawn yet, so the size is not known
        CatPose pose = PoseAt(seconds);
        float height = _cachedSize.Height, width = _cachedSize.Width, scale = height / _fitted.Height;
        return HashCode.Combine(
            Eighths((pose.StretchY - 1) * height),
            Eighths((pose.StretchX - 1) * width),
            Eighths(pose.Shear * pose.StretchY * height),
            Eighths(pose.Lift * scale),
            Blinking(seconds) ? 16 : (int)MathF.Round(pose.EyesClosed * 16),
            pose.DozeSeconds < 0 ? -1 : (long)(pose.DozeSeconds * ZFps)) & int.MaxValue;
    }

    public static bool IsCat(string id) => Choices.Any(choice => choice.Id == id);

    /// <summary>Loads a built-in cat from the exe's resources (Pets\&lt;name&gt;.png for the id "cat:&lt;name&gt;").</summary>
    public static CatPet Load(string id)
    {
        string name = id[IdPrefix.Length..];
        Bitmap picture = LoadResource(ResourcePrefix + name + ".png")
            ?? throw new ArgumentOutOfRangeException(nameof(id), id, "no picture for this cat");
        try
        {
            return new CatPet(picture, LoadResource(ResourcePrefix + name + ".blink.png"));
        }
        catch
        {
            picture.Dispose();
            throw;
        }
    }

    public void Notice(PetStimulus stimulus, double seconds) => _motion.Notice(stimulus, seconds);

    public void Watch(PointF cursor, double seconds) => _motion.Watch(cursor.X - PetArt.Width / 2f, seconds);

    public void Draw(Graphics g, float scale, Size pixels, double seconds)
    {
        UpdateCache(scale);
        CatPose pose = PoseAt(seconds);

        // Device pixels, with the picture's resting place on whole pixels: at rest, and all through a
        // breath (which only stretches it upward from the feet), each column of the picture lands on
        // one column of the screen, so outlines and whiskers do not shimmer from frame to frame.
        float floor = MathF.Round(Floor * scale);
        float middle = MathF.Round((pixels.Width - _cachedSize.Width) / 2f) + _cachedSize.Width / 2f;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        DrawShadow(g, scale, middle, floor, pose.Lift);

        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (var place = new Matrix(pose.StretchX, 0, -pose.Shear * pose.StretchY, pose.StretchY, middle, floor - pose.Lift * scale))
            g.Transform = place;
        var picture = new RectangleF(-_cachedSize.Width / 2f, -_cachedSize.Height, _cachedSize.Width, _cachedSize.Height);
        g.DrawImage(_cachedPicture!, picture);
        float eyesShut = Blinking(seconds) ? 1 : pose.EyesClosed;
        if (_cachedBlink is not null && eyesShut > 0)
            DrawFaded(g, _cachedBlink, picture, eyesShut);
        g.ResetTransform();

        if (pose.DozeSeconds >= 0)
            DrawZs(g, scale, middle / scale, floor / scale, pose.DozeSeconds);
    }

    public void Dispose()
    {
        _cachedPicture?.Dispose();
        _cachedBlink?.Dispose();
        _picture.Dispose();
        _blink?.Dispose();
    }

    /// <summary>The pose at <paramref name="seconds"/>: the motion advances once for each new time.</summary>
    private CatPose PoseAt(double seconds)
    {
        if (seconds != _poseTime)
        {
            _pose = _motion.Advance(seconds);
            _poseTime = seconds;
        }
        return _pose;
    }

    private static int Eighths(float pixels) => (int)MathF.Round(pixels * 8);

    /// <summary>A blink every few seconds; every third one is a double blink.</summary>
    private static bool Blinking(double seconds)
    {
        double cycle = seconds % BlinkPeriod;
        if (cycle < BlinkLength)
            return true;
        bool twice = (long)(seconds / BlinkPeriod) % 3 == 2;
        return twice && cycle >= SecondBlinkStart && cycle < SecondBlinkStart + BlinkLength;
    }

    /// <summary>The shadow under the feet; it shrinks and fades while the cat is in the air.</summary>
    private void DrawShadow(Graphics g, float scale, float middle, float floor, float lift)
    {
        float away = 1 - 0.3f * Math.Min(1, lift / 5);
        float width = _fitted.Width * 0.62f * away * scale, height = 10 * away * scale;
        using var shadow = new SolidBrush(Color.FromArgb((int)(55 * away), 0, 0, 0));
        g.FillEllipse(shadow, middle - width / 2, floor - scale - height / 2, width, height);
    }

    /// <summary>Draws <paramref name="picture"/> into <paramref name="dest"/> at <paramref name="opacity"/> (0 to 1).</summary>
    private static void DrawFaded(Graphics g, Bitmap picture, RectangleF dest, float opacity)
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

    /// <summary>The "z"s of a doze, rising and drifting right from beside the head (logical pixels).</summary>
    private void DrawZs(Graphics g, float scale, float middle, float floor, double dozing)
    {
        double since = dozing - ZDelay;
        if (since < 0)
            return;
        g.ScaleTransform(scale, scale);
        float startX = middle + _fitted.Width * 0.28f, startY = floor - _fitted.Height * 0.8f;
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

    /// <summary>Keeps copies of the pictures scaled to their on-screen size for the current scale.</summary>
    private void UpdateCache(float scale)
    {
        var size = new Size(Math.Max(1, (int)Math.Round(_fitted.Width * scale)), Math.Max(1, (int)Math.Round(_fitted.Height * scale)));
        if (size == _cachedSize && _cachedPicture is not null)
            return;
        _cachedPicture?.Dispose();
        _cachedBlink?.Dispose();
        _cachedPicture = Resample(_picture, size);
        _cachedBlink = _blink is null ? null : Resample(_blink, size);
        _cachedSize = size;
    }

    /// <summary>The embedded picture as a premultiplied bitmap, or null if there is no such resource.</summary>
    private static Bitmap? LoadResource(string name)
    {
        using Stream? stream = typeof(CatPet).Assembly.GetManifestResourceStream(name);
        if (stream is null)
            return null;
        using var decoded = new Bitmap(stream);
        return Resample(decoded, decoded.Size);
    }

    private static Bitmap Resample(Bitmap source, Size size)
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
}
