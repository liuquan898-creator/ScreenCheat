using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ScreenCheat;

/// <summary>
/// A built-in cat, drawn from a picture embedded from Pets\ (made with Seedream). It breathes (a
/// slight stretch from the feet up) and sits on a soft shadow. If there is a "&lt;id&gt;.blink.png" it
/// also blinks: that picture is the same size, transparent except around the eyes, and drawn on top.
/// </summary>
internal sealed class CatPet : IPetAnimation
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
    private const float BreathPeriod = 3.2f, BreathStretch = 0.018f, BreathSquash = 0.008f;
    private const float BlinkPeriod = 4.3f, BlinkLength = 0.14f, SecondBlinkStart = 0.3f;

    private readonly Bitmap _picture;
    private readonly Bitmap? _blink;
    private readonly SizeF _fitted;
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

    public int FrameInterval => 66; // ~15 fps, like the hacker

    public int FrameAt(float seconds) => -1; // the breathing changes every tick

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

    public void Draw(Graphics g, float scale, Size pixels, float seconds)
    {
        UpdateCache(scale);
        g.ScaleTransform(scale, scale);

        float breath = MathF.Sin(seconds * MathF.Tau / BreathPeriod);
        float width = _fitted.Width * (1 - BreathSquash * breath);
        float height = _fitted.Height * (1 + BreathStretch * breath);
        var dest = new RectangleF((PetArt.Width - width) / 2, Floor - height, width, height);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        float shadowWidth = _fitted.Width * 0.62f;
        using (var shadow = new SolidBrush(Color.FromArgb(55, 0, 0, 0)))
            g.FillEllipse(shadow, (PetArt.Width - shadowWidth) / 2, Floor - 6, shadowWidth, 10);

        // The cached copies are already at screen size, so the breathing only stretches them by a
        // percent or two: bilinear is enough there and much cheaper than bicubic every frame.
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(_cachedPicture!, dest);
        if (_cachedBlink is not null && Blinking(seconds))
            g.DrawImage(_cachedBlink, dest);
    }

    public void Dispose()
    {
        _cachedPicture?.Dispose();
        _cachedBlink?.Dispose();
        _picture.Dispose();
        _blink?.Dispose();
    }

    /// <summary>A blink every few seconds; every third one is a double blink.</summary>
    private static bool Blinking(float seconds)
    {
        float cycle = seconds % BlinkPeriod;
        if (cycle < BlinkLength)
            return true;
        bool twice = (int)(seconds / BlinkPeriod) % 3 == 2;
        return twice && cycle >= SecondBlinkStart && cycle < SecondBlinkStart + BlinkLength;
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
