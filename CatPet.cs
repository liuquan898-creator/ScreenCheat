using System.Drawing.Drawing2D;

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

    private readonly Bitmap _picture;
    private readonly Bitmap? _blink;
    private readonly SizeF _fitted;
    private readonly CatMotion _motion = new(CatStyle.WholePicture);
    private double _poseTime = double.NaN;
    private CatPose _pose;
    private Size _cachedSize;
    private Bitmap? _cachedPicture, _cachedBlink;

    private CatPet(Bitmap picture, Bitmap? blink)
    {
        _picture = picture;
        _blink = blink;
        _fitted = CatArt.Fit(picture.Size);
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
            CatArt.Eighths((pose.StretchY - 1) * height),
            CatArt.Eighths((pose.StretchX - 1) * width),
            CatArt.Eighths(pose.Shear * pose.StretchY * height),
            CatArt.Eighths(pose.Lift * scale),
            CatArt.Blinking(seconds) ? 16 : (int)MathF.Round(pose.EyesClosed * 16),
            pose.DozeSeconds < 0 ? -1 : (long)(pose.DozeSeconds * CatArt.ZFps)) & int.MaxValue;
    }

    public static bool IsCat(string id) => Choices.Any(choice => choice.Id == id);

    /// <summary>Loads a built-in cat from the exe's resources (Pets\&lt;name&gt;.png for the id "cat:&lt;name&gt;").</summary>
    public static CatPet Load(string id)
    {
        string name = id[IdPrefix.Length..];
        Bitmap picture = CatArt.LoadResource(name + ".png")
            ?? throw new ArgumentOutOfRangeException(nameof(id), id, "no picture for this cat");
        try
        {
            return new CatPet(picture, CatArt.LoadResource(name + ".blink.png"));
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
        float floor = MathF.Round(CatArt.Floor * scale);
        float middle = MathF.Round((pixels.Width - _cachedSize.Width) / 2f) + _cachedSize.Width / 2f;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        CatArt.DrawShadow(g, scale, middle, floor, _fitted.Width, pose.Lift);

        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (var place = new Matrix(pose.StretchX, 0, -pose.Shear * pose.StretchY, pose.StretchY, middle, floor - pose.Lift * scale))
            g.Transform = place;
        var picture = new RectangleF(-_cachedSize.Width / 2f, -_cachedSize.Height, _cachedSize.Width, _cachedSize.Height);
        g.DrawImage(_cachedPicture!, picture);
        float eyesShut = CatArt.Blinking(seconds) ? 1 : pose.EyesClosed;
        if (_cachedBlink is not null && eyesShut > 0)
            CatArt.DrawFaded(g, _cachedBlink, picture, eyesShut);
        g.ResetTransform();

        if (pose.DozeSeconds >= 0)
            CatArt.DrawZs(g, scale, middle / scale, floor / scale, _fitted, pose.DozeSeconds);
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

    /// <summary>Keeps copies of the pictures scaled to their on-screen size for the current scale.</summary>
    private void UpdateCache(float scale)
    {
        Size size = CatArt.ScreenSize(_fitted, scale);
        if (size == _cachedSize && _cachedPicture is not null)
            return;
        _cachedPicture?.Dispose();
        _cachedBlink?.Dispose();
        _cachedPicture = CatArt.Resample(_picture, size);
        _cachedBlink = _blink is null ? null : CatArt.Resample(_blink, size);
        _cachedSize = size;
    }
}
