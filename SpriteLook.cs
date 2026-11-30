using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ScreenCheat;

/// <summary>
/// A pet drawn from a picture. It breathes (a slight stretch from the feet up), sits on a soft
/// shadow, and blinks if it comes with a closed-eye overlay: a picture of the same size that
/// is drawn over it, transparent except where it closes the eyes.
/// </summary>
internal sealed class SpriteLook : IPetLook
{
    // The picture is fitted into this box, centred, standing on Floor (logical units).
    private const float BoxWidth = 140, BoxHeight = 125, Floor = 132;
    private const float BreathPeriod = 3.2f, BreathStretch = 0.018f, BreathSquash = 0.008f;
    private const float BlinkPeriod = 4.3f, BlinkLength = 0.14f, SecondBlinkStart = 0.3f;

    private readonly Bitmap _picture;
    private readonly Bitmap? _blink;
    private readonly SizeF _size;
    private Size _cachedSize;
    private Bitmap? _cachedPicture, _cachedBlink;

    /// <param name="picture">Premultiplied, cropped to the opaque area. The look takes ownership.</param>
    /// <param name="blink">Closed-eye overlay of the same size as <paramref name="picture"/>, or null. The look takes ownership.</param>
    public SpriteLook(Bitmap picture, Bitmap? blink)
    {
        if (blink is not null && blink.Size != picture.Size)
            throw new ArgumentException("The blink overlay must be the size of the picture.", nameof(blink));
        _picture = picture;
        _blink = blink;
        float fit = Math.Min(BoxWidth / picture.Width, BoxHeight / picture.Height);
        _size = new SizeF(picture.Width * fit, picture.Height * fit);
    }

    public void Draw(Graphics g, float t)
    {
        UpdateCache(DeviceScale(g));

        float breath = MathF.Sin(t * MathF.Tau / BreathPeriod);
        float width = _size.Width * (1 - BreathSquash * breath);
        float height = _size.Height * (1 + BreathStretch * breath);
        var dest = new RectangleF((PetArt.Width - width) / 2, Floor - height, width, height);

        float shadowWidth = _size.Width * 0.62f;
        using (var shadow = new SolidBrush(Color.FromArgb(55, 0, 0, 0)))
            g.FillEllipse(shadow, (PetArt.Width - shadowWidth) / 2, Floor - 6, shadowWidth, 10);

        // The cached copies are already at screen size, so the breathing only stretches them by
        // a percent or two: bilinear is enough there and much cheaper than bicubic every frame.
        InterpolationMode oldMode = g.InterpolationMode;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(_cachedPicture!, dest);
        if (_cachedBlink is not null && Blinking(t))
            g.DrawImage(_cachedBlink, dest);
        g.InterpolationMode = oldMode;
    }

    public void Dispose()
    {
        _cachedPicture?.Dispose();
        _cachedBlink?.Dispose();
        _picture.Dispose();
        _blink?.Dispose();
    }

    /// <summary>A blink every few seconds; every third one is a double blink.</summary>
    private static bool Blinking(float t)
    {
        float cycle = t % BlinkPeriod;
        if (cycle < BlinkLength)
            return true;
        bool twice = (int)(t / BlinkPeriod) % 3 == 2;
        return twice && cycle >= SecondBlinkStart && cycle < SecondBlinkStart + BlinkLength;
    }

    private static float DeviceScale(Graphics g)
    {
        using Matrix transform = g.Transform;
        return transform.Elements[0];
    }

    /// <summary>Keeps copies of the pictures scaled to their on-screen size for the current DPI.</summary>
    private void UpdateCache(float scale)
    {
        var size = new Size(Math.Max(1, (int)Math.Round(_size.Width * scale)), Math.Max(1, (int)Math.Round(_size.Height * scale)));
        if (size == _cachedSize && _cachedPicture is not null)
            return;
        _cachedPicture?.Dispose();
        _cachedBlink?.Dispose();
        _cachedPicture = Resample(_picture, size);
        _cachedBlink = _blink is null ? null : Resample(_blink, size);
        _cachedSize = size;
    }

    private static Bitmap Resample(Bitmap source, Size size)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(result);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY); // no faint halo along the picture's border
        g.DrawImage(source, new Rectangle(Point.Empty, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        return result;
    }
}
