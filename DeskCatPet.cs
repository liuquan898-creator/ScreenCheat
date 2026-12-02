using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ScreenCheat;

/// <summary>Where the desk cat's paws are in one frame.</summary>
/// <param name="Typing">The keyboard paw is up, between two keys.</param>
/// <param name="Mouse">How far the mouse paw has moved the mouse, in logical pixels (right and down are positive).</param>
internal readonly record struct DeskPose(bool Typing, PointF Mouse);

/// <summary>
/// The desk cat's paws. The one on the keyboard lifts for a moment at each key, so typing makes it
/// tap. The one on the mouse moves the mouse along with the real one: each cursor movement slides it
/// the same way by a share of the distance, a couple of pixels at most, while it keeps drifting back
/// to where it started (so a slow, steady drag holds it a little off centre and a quick flick moves
/// it further), and it dips at each click.
/// </summary>
internal sealed class DeskPaws
{
    private const double TapTime = 0.07;
    private const float Follow = 0.03f;           // mouse travel per logical pixel the cursor moves
    private const float ReachX = 1.7f, ReachY = 1.2f; // the most it travels, logical pixels: the pad's edges are close
    private const float Recentre = 0.35f;         // seconds: how fast it drifts back to the middle
    private const float DipFrequency = 7f, DipDamping = 0.55f, ClickKick = 100f; // a click dips it ~1.2 px
    private const double MaxStep = 0.1, SpringStep = 0.004;
    private const float Settled = 0.02f;

    private double _time = double.NaN, _keyAt = double.NegativeInfinity;
    private bool _typing, _haveCursor;
    private PointF _cursor;
    private float _travelX, _travelY; // up to twice the reach; shown through a soft limit
    private float _dip, _dipVelocity;

    /// <summary>True while a paw is moving: worth drawing at a higher frame rate.</summary>
    public bool Lively =>
        _typing || MathF.Abs(_travelX) > Settled || MathF.Abs(_travelY) > Settled
        || MathF.Abs(_dip) > Settled || MathF.Abs(_dipVelocity) > Settled * 10;

    public void Key(double seconds) => _keyAt = seconds;

    public void Click() => _dipVelocity += ClickKick;

    /// <summary>The window has just been shown or rescaled: the last cursor position no longer compares, and the mouse starts in the middle.</summary>
    public void Reset()
    {
        _haveCursor = false;
        _travelX = _travelY = 0;
    }

    /// <summary>The cursor is at <paramref name="cursor"/> (logical pixels from the pet's top-left).</summary>
    public void Cursor(PointF cursor)
    {
        if (_haveCursor)
        {
            // Bounded, so after a jump across the screen it starts back within a fraction of a second.
            _travelX = Math.Clamp(_travelX + (cursor.X - _cursor.X) * Follow, -2 * ReachX, 2 * ReachX);
            _travelY = Math.Clamp(_travelY + (cursor.Y - _cursor.Y) * Follow, -2 * ReachY, 2 * ReachY);
        }
        _cursor = cursor;
        _haveCursor = true;
    }

    public DeskPose Advance(double seconds)
    {
        if (double.IsNaN(_time))
            _time = seconds;
        double step = Math.Clamp(seconds - _time, 0, MaxStep);
        _time = seconds;

        float back = MathF.Exp(-(float)step / Recentre);
        _travelX *= back;
        _travelY *= back;
        for (double left = step; left > 0; left -= SpringStep)
        {
            float h = (float)Math.Min(SpringStep, left);
            float w = MathF.Tau * DipFrequency;
            _dipVelocity += (-w * w * _dip - 2 * DipDamping * w * _dipVelocity) * h;
            _dip += _dipVelocity * h;
        }
        _typing = seconds - _keyAt < TapTime;
        return new DeskPose(_typing, new PointF(Limit(_travelX, ReachX), Limit(_travelY, ReachY) + _dip));
    }

    /// <summary>Follows <paramref name="x"/> while small, and eases towards ±<paramref name="reach"/> rather than hitting it.</summary>
    private static float Limit(float x, float reach) => reach * MathF.Tanh(x / reach);
}

/// <summary>
/// Where things are in a desk cat's picture, as fractions of its width and height.
/// <paramref name="SeamLeft"/>–<paramref name="SeamRight"/> is the back edge of the desk: below it
/// nothing breathes. The mouse and the paw on it move inside <paramref name="MouseInner"/> around
/// <paramref name="MouseCentre"/>; out to <paramref name="MouseOuter"/> the move fades out, so the
/// arm bends and the pad, desk and keyboard stay put. Each ellipse has its own radius left, right,
/// up and down: the keyboard's end is close on the left, the arm goes up, the pad's edge is below.
/// </summary>
/// <param name="Name">The pictures are Pets\&lt;Name&gt;.png, .type.png and .blink.png.</param>
internal sealed record DeskRig(string Name, PointF SeamLeft, PointF SeamRight, PointF MouseCentre, Reach MouseInner, Reach MouseOuter);

/// <summary>
/// A cat at a little desk, with a keyboard under one paw and a mouse under the other: it types when
/// you type and moves its mouse when you move yours (<see cref="DeskPaws"/>). Drawn from three
/// pictures embedded from Pets\: &lt;name&gt;.png, &lt;name&gt;.type.png (the keyboard paw lifted) and
/// &lt;name&gt;.blink.png (eyes shut); the last two are transparent except where they differ. It breathes
/// and dozes like the other cats (<see cref="CatMotion"/>), but only above the desk: the desk and
/// everything on it stay still, so it does not squash, lean or hop either.
/// </summary>
internal sealed class DeskCatPet : IPetAnimation, IReactivePet
{
    public const string BlackId = CatPet.IdPrefix + "desk";

    /// <summary>The orange cat used to hug a pink laptop; it kept its id, so whoever picked it gets this one.</summary>
    public const string OrangeId = CatPet.IdPrefix + "laptop";

    public static readonly IReadOnlyList<PetChoice> Choices = [new(BlackId, "黑猫桌前"), new(OrangeId, "橘猫敲电脑")];

    private static readonly Dictionary<string, DeskRig> Rigs = new()
    {
        [BlackId] = new("desk", new(0.1879f, 0.6499f), new(0.91f, 0.7434f), new(0.6257f, 0.725f),
            new Reach(Left: 0.062f, Right: 0.071f, Up: 0.055f, Down: 0.058f),
            new Reach(Left: 0.09f, Right: 0.131f, Up: 0.115f, Down: 0.09f)),
        [OrangeId] = new("laptop", new(0.0829f, 0.6302f), new(0.8849f, 0.695f), new(0.5872f, 0.6814f),
            new Reach(Left: 0.0608f, Right: 0.0608f, Up: 0.0616f, Down: 0.0616f),
            new Reach(Left: 0.0882f, Right: 0.152f, Up: 0.1328f, Down: 0.0972f)),
    };

    private readonly DeskRig _rig;
    private readonly Bitmap _picture, _typing, _blink; // _typing is the whole picture with the paw up
    private readonly SizeF _fitted;
    private readonly CatMotion _motion = new(CatStyle.BreathOnly);
    private readonly DeskPaws _paws = new();
    private double _poseTime = double.NaN;
    private CatPose _pose;
    private DeskPose _paw;
    private Size _cachedSize;
    private Bitmap? _cachedPicture, _cachedTyping, _cachedBlink, _moved;

    private DeskCatPet(DeskRig rig, Bitmap picture, Bitmap typing, Bitmap blink)
    {
        _rig = rig;
        _picture = picture;
        _typing = typing;
        _blink = blink;
        _fitted = CatArt.Fit(picture.Size);
    }

    public Size Size => new(PetArt.Width, PetArt.Height);

    public int FrameInterval => _motion.Lively || _paws.Lively ? 15 : 30;

    public static bool IsDeskCat(string id) => Rigs.ContainsKey(id);

    public static DeskCatPet Load(string id)
    {
        DeskRig rig = Rigs[id];
        Bitmap? picture = null, typing = null, blink = null;
        try
        {
            picture = Required(rig.Name + ".png");
            blink = Required(rig.Name + ".blink.png");
            using Bitmap pawUp = Required(rig.Name + ".type.png");
            typing = new Bitmap(picture.Width, picture.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(typing))
            {
                // Pixel for pixel, whatever resolution the PNGs claim.
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                var all = new Rectangle(0, 0, picture.Width, picture.Height);
                g.DrawImage(picture, all);
                g.DrawImage(pawUp, all);
            }
            return new DeskCatPet(rig, picture, typing, blink);
        }
        catch
        {
            picture?.Dispose();
            typing?.Dispose();
            blink?.Dispose();
            throw;
        }
    }

    /// <summary>What shows on screen: the breath to an eighth of a pixel, eyes, "z"s at 12 fps, the paws. Unchanged frames are not drawn again.</summary>
    public int FrameAt(double seconds)
    {
        if (_cachedPicture is null)
            return -1;
        (CatPose pose, DeskPose paw) = PoseAt(seconds);
        float scale = _cachedSize.Height / _fitted.Height;
        return HashCode.Combine(
            CatArt.Eighths((pose.StretchY - 1) * _cachedSize.Height),
            CatArt.Blinking(seconds) ? 16 : (int)MathF.Round(pose.EyesClosed * 16),
            pose.DozeSeconds < 0 ? -1 : (long)(pose.DozeSeconds * CatArt.ZFps),
            paw.Typing,
            CatArt.Eighths(paw.Mouse.X * scale),
            CatArt.Eighths(paw.Mouse.Y * scale)) & int.MaxValue;
    }

    public void Notice(PetStimulus stimulus, double seconds)
    {
        _motion.Notice(stimulus, seconds);
        switch (stimulus)
        {
            case PetStimulus.Shown:
                _paws.Reset();
                break;
            case PetStimulus.Key:
                _paws.Key(seconds);
                break;
            case PetStimulus.Click:
                _paws.Click();
                break;
        }
    }

    public void Watch(PointF cursor, double seconds)
    {
        _motion.Watch(cursor.X - PetArt.Width / 2f, seconds);
        _paws.Cursor(cursor);
    }

    public void Draw(Graphics g, float scale, Size pixels, double seconds)
    {
        UpdateCache(scale);
        (CatPose pose, DeskPose paw) = PoseAt(seconds);

        // Device pixels, the picture on whole pixels, as for the other cats.
        int width = _cachedSize.Width, height = _cachedSize.Height;
        int left = (int)MathF.Round((pixels.Width - width) / 2f);
        int floor = (int)MathF.Round(CatArt.Floor * scale), top = floor - height;
        var picture = new Rectangle(left, top, width, height);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        CatArt.DrawShadow(g, scale, left + width / 2f, floor, _fitted.Width, 0);

        Bitmap posed = paw.Typing ? _cachedTyping! : _cachedPicture!;
        float dx = paw.Mouse.X * scale, dy = paw.Mouse.Y * scale;
        if (MathF.Abs(dx) >= 1 / 16f || MathF.Abs(dy) >= 1 / 16f)
            posed = MoveMouse(posed, dx, dy);

        // The desk's back edge in device pixels; above it the cat breathes, stretching away from it.
        float seamX = left + _rig.SeamLeft.X * width, seamY = top + _rig.SeamLeft.Y * height;
        float slope = (_rig.SeamRight.Y - _rig.SeamLeft.Y) * height / ((_rig.SeamRight.X - _rig.SeamLeft.X) * width);
        using var outline = new GraphicsPath();
        outline.AddPolygon([new PointF(0, 0), new PointF(pixels.Width, 0),
            new PointF(pixels.Width, seamY + slope * (pixels.Width - seamX)), new PointF(0, seamY - slope * seamX)]);
        using var above = new Region(outline);

        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.SetClip(above, CombineMode.Exclude);
        g.DrawImage(posed, picture);

        // y' = y + k (y − seam(x)): the seam stays put, the head rises by k times its height above it.
        float k = pose.StretchY - 1;
        g.SetClip(above, CombineMode.Replace);
        using (var breathe = new Matrix(1, -k * slope, 0, 1 + k, 0, -k * (seamY - slope * seamX)))
            g.Transform = breathe;
        g.DrawImage(posed, picture);
        float eyesShut = CatArt.Blinking(seconds) ? 1 : pose.EyesClosed;
        if (eyesShut > 0)
            CatArt.DrawFaded(g, _cachedBlink!, picture, eyesShut);
        g.ResetTransform();
        g.ResetClip();

        if (pose.DozeSeconds >= 0)
            CatArt.DrawZs(g, scale, (left + width / 2f) / scale, floor / scale, _fitted, pose.DozeSeconds);
    }

    public void Dispose()
    {
        DisposeCache();
        _picture.Dispose();
        _typing.Dispose();
        _blink.Dispose();
    }

    private static Bitmap Required(string file) =>
        CatArt.LoadResource(file) ?? throw new InvalidOperationException($"Pets\\{file} is not embedded");

    private (CatPose, DeskPose) PoseAt(double seconds)
    {
        if (seconds != _poseTime)
        {
            _pose = _motion.Advance(seconds);
            _paw = _paws.Advance(seconds);
            _poseTime = seconds;
        }
        return (_pose, _paw);
    }

    /// <summary>
    /// <paramref name="source"/> with the mouse and the paw on it moved by (<paramref name="dx"/>,
    /// <paramref name="dy"/>) device pixels. Each pixel shows the source pixel the move came from,
    /// taken by a share of the move: 1 inside the inner ellipse, easing to 0 at the outer one, 0
    /// beyond it.
    /// </summary>
    private unsafe Bitmap MoveMouse(Bitmap source, float dx, float dy)
    {
        int width = _cachedSize.Width, height = _cachedSize.Height;
        _moved ??= new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        var all = new Rectangle(0, 0, width, height);
        BitmapData from = source.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        BitmapData to = _moved.LockBits(all, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            byte* src = (byte*)from.Scan0, dst = (byte*)to.Scan0;
            for (int y = 0; y < height; y++)
                Buffer.MemoryCopy(src + y * from.Stride, dst + y * to.Stride, to.Stride, width * 4);

            float cx = _rig.MouseCentre.X * width, cy = _rig.MouseCentre.Y * height;
            Reach inner = _rig.MouseInner.Scaled(width, height), outer = _rig.MouseOuter.Scaled(width, height);
            int x0 = Math.Max(0, (int)(cx - outer.Left)), x1 = Math.Min(width - 1, (int)(cx + outer.Right) + 1);
            int y0 = Math.Max(0, (int)(cy - outer.Up)), y1 = Math.Min(height - 1, (int)(cy + outer.Down) + 1);
            for (int y = y0; y <= y1; y++)
            {
                uint* row = (uint*)(dst + y * to.Stride);
                float v = y - cy;
                for (int x = x0; x <= x1; x++)
                {
                    float u = x - cx;
                    float qOuter = outer.Distance(u, v);
                    if (qOuter >= 1)
                        continue;
                    float qInner = inner.Distance(u, v);
                    // How far between the two ellipses along the line from the centre: 0 on the inner one, 1 on the outer.
                    float t = qInner <= 1 ? 0 : (qInner - 1) * qOuter / (qInner - qOuter);
                    float share = (1 + MathF.Cos(MathF.PI * t)) / 2;
                    row[x] = Sample(src, from.Stride, width, height, x - dx * share, y - dy * share);
                }
            }
        }
        finally
        {
            _moved.UnlockBits(to);
            source.UnlockBits(from);
        }
        return _moved;
    }

    /// <summary>Bilinear sample of a premultiplied 32-bit picture at (<paramref name="x"/>, <paramref name="y"/>), edges clamped.</summary>
    private static unsafe uint Sample(byte* pixels, int stride, int width, int height, float x, float y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int ix = Math.Min((int)x, width - 2), iy = Math.Min((int)y, height - 2);
        float fx = x - ix, fy = y - iy;
        byte* a = pixels + iy * stride + ix * 4, b = a + stride;
        uint result = 0;
        for (int channel = 0; channel < 4; channel++)
        {
            float top = a[channel] + (a[channel + 4] - a[channel]) * fx;
            float bottom = b[channel] + (b[channel + 4] - b[channel]) * fx;
            result |= (uint)(int)(top + (bottom - top) * fy + 0.5f) << (channel * 8);
        }
        return result;
    }

    /// <summary>Keeps copies of the pictures scaled to their on-screen size for the current scale.</summary>
    private void UpdateCache(float scale)
    {
        Size size = CatArt.ScreenSize(_fitted, scale);
        if (size == _cachedSize && _cachedPicture is not null)
            return;
        // A new scale: cursor positions, in logical pixels, are now measured differently.
        _paws.Reset();
        DisposeCache();
        _cachedPicture = CatArt.Resample(_picture, size);
        _cachedTyping = CatArt.Resample(_typing, size);
        _cachedBlink = CatArt.Resample(_blink, size);
        _cachedSize = size;
    }

    private void DisposeCache()
    {
        _cachedPicture?.Dispose();
        _cachedTyping?.Dispose();
        _cachedBlink?.Dispose();
        _moved?.Dispose();
        _cachedPicture = _cachedTyping = _cachedBlink = _moved = null;
    }
}

/// <summary>An ellipse with its own radius on each side of its centre.</summary>
internal readonly record struct Reach(float Left, float Right, float Up, float Down)
{
    /// <summary>The radii in pixels of a <paramref name="width"/> × <paramref name="height"/> picture, from fractions of it.</summary>
    public Reach Scaled(int width, int height) => new(Left * width, Right * width, Up * height, Down * height);

    /// <summary>How far (<paramref name="u"/>, <paramref name="v"/>) from the centre is, where 1 is on the ellipse.</summary>
    public float Distance(float u, float v)
    {
        float a = u < 0 ? Left : Right, b = v < 0 ? Up : Down;
        return MathF.Sqrt(u * u / (a * a) + v * v / (b * b));
    }
}
