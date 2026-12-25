using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>One animation the desktop pet can play.</summary>
internal interface IPetAnimation : IDisposable
{
    /// <summary>Size at 100% (96 DPI, zoom 1), in logical pixels.</summary>
    Size Size { get; }

    /// <summary>How often the pet window checks for a new frame, in milliseconds. Read again after every frame.</summary>
    int FrameInterval { get; }

    /// <summary>The frame showing at <paramref name="seconds"/>, or -1 when every tick is a new picture.</summary>
    int FrameAt(double seconds);

    /// <summary>
    /// Draws the picture at <paramref name="seconds"/> onto a cleared surface of <paramref name="pixels"/>,
    /// which is <see cref="PetCatalog.PixelSize"/> of <see cref="Size"/> at <paramref name="scale"/>.
    /// </summary>
    /// <remarks>
    /// Seconds are a double because the pet can run for days: a float second count has 8 ms steps
    /// after a day and 16 ms after two, which a 30 fps animation shows as stutter.
    /// </remarks>
    void Draw(Graphics g, float scale, Size pixels, double seconds);
}

/// <summary>Something the user just did that a <see cref="IReactivePet"/> may react to.</summary>
internal enum PetStimulus
{
    /// <summary>The pet window has just been shown. Counts as the user being around, nothing more.</summary>
    Shown,

    /// <summary>A key went down (auto-repeat of a held key does not count).</summary>
    Key,

    /// <summary>A mouse button went down.</summary>
    Click,

    /// <summary>The mouse wheel turned.</summary>
    Wheel,
}

/// <summary>
/// A pet that reacts to the user's typing and mouse. The pet window feeds it only while it is
/// showing, and only "a key went down", "a button went down", "the wheel turned" and where the cursor
/// is: never which key.
/// </summary>
internal interface IReactivePet
{
    void Notice(PetStimulus stimulus, double seconds);

    /// <summary>The cursor has moved to <paramref name="cursor"/>: logical pixels from the pet's top-left, at zoom 1.</summary>
    void Watch(PointF cursor, double seconds);
}

/// <summary>A built-in pet drawn in code (<see cref="PetArt"/>, <see cref="KnightArt"/>, <see cref="MonkArt"/>), sharp at any scale.</summary>
/// <param name="draw">Draws the picture at a time in seconds, in logical units.</param>
internal sealed class DrawnPet(Size size, int frameInterval, Action<Graphics, float> draw) : IPetAnimation
{
    public Size Size => size;

    public int FrameInterval => frameInterval;

    public int FrameAt(double seconds) => -1;

    public void Draw(Graphics g, float scale, Size pixels, double seconds)
    {
        g.ScaleTransform(scale, scale);
        draw(g, (float)seconds);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// A picture from the pets folder: an animated GIF, a PNG, or a folder of PNG frames. Frames are
/// decoded once, at the largest size they will be shown at, and shrunk for smaller monitors.
/// </summary>
internal sealed class FramePet : IPetAnimation
{
    /// <summary>Pictures larger than this, in logical pixels, are shrunk to fit; smaller ones keep their size.</summary>
    public const int MaxLogicalSize = 200;

    public const int MaxFrames = 600;
    public const int DefaultFps = 12;
    private const long MaxFileBytes = 100L << 20;
    private const long MaxDecodedBytes = 256L << 20;
    private const int PropertyTagFrameDelay = 0x5100;

    private readonly Bitmap[] _frames;
    private readonly int[] _ends; // when each frame ends, in ms from the start of the loop
    private readonly Dictionary<int, Bitmap> _scaled = [];
    private Size _scaledSize;

    private FramePet(Size size, Bitmap[] frames, int[] delays)
    {
        Size = size;
        _frames = frames;
        _ends = new int[delays.Length];
        int total = 0;
        for (int i = 0; i < delays.Length; i++)
            _ends[i] = total += delays[i];
        FrameInterval = frames.Length == 1 ? 500 : Math.Clamp(delays.Min(), 20, 100);
    }

    public Size Size { get; }

    public int FrameInterval { get; }

    public int FrameCount => _frames.Length;

    public int FrameAt(double seconds)
    {
        if (_frames.Length == 1)
            return 0;
        int ms = (int)((long)(seconds * 1000) % _ends[^1]);
        int i = Array.BinarySearch(_ends, ms);
        return i >= 0 ? i + 1 : ~i;
    }

    public void Draw(Graphics g, float scale, Size pixels, double seconds)
    {
        int index = FrameAt(seconds);
        Bitmap frame = _frames[index];
        if (frame.Size != pixels)
            frame = Scaled(index, pixels);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(frame, new Rectangle(Point.Empty, frame.Size), 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel);
    }

    public void Dispose()
    {
        foreach (Bitmap frame in _frames)
            frame.Dispose();
        ClearScaled();
    }

    /// <summary>
    /// Decodes <paramref name="path"/> (a GIF or PNG file, or a folder of PNG frames) for display at up to
    /// <paramref name="maxScale"/>. Safe to call off the UI thread. Throws <see cref="PetLoadException"/>
    /// with a message for the user, or the decoder's own exception for a file it cannot read.
    /// </summary>
    public static FramePet Load(string path, float maxScale)
    {
        var frames = new List<Bitmap>();
        var delays = new List<int>();
        try
        {
            Size size = Directory.Exists(path)
                ? LoadFolder(path, maxScale, frames, delays)
                : LoadFile(path, maxScale, frames, delays);
            return new FramePet(size, frames.ToArray(), delays.ToArray());
        }
        catch
        {
            foreach (Bitmap frame in frames)
                frame.Dispose();
            throw;
        }
    }

    private static Size LoadFile(string path, float maxScale, List<Bitmap> frames, List<int> delays)
    {
        if (new FileInfo(path).Length > MaxFileBytes)
            throw new PetLoadException("文件太大（超过 100 MB）");
        // From a copy in memory, so the file is not locked while the pet plays it.
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        using Image image = Image.FromStream(stream);
        int count = image.FrameDimensionsList.Contains(FrameDimension.Time.Guid) ? image.GetFrameCount(FrameDimension.Time) : 1;
        if (count > MaxFrames)
            throw new PetLoadException($"帧数太多（{count} 帧，最多 {MaxFrames} 帧）");
        (Size logical, Size decoded) = Sizes(image.Size, maxScale);
        CheckBudget(count, decoded);

        int[] gifDelays = count > 1 ? GifDelays(image, count) : [1000];
        for (int i = 0; i < count; i++)
        {
            if (count > 1)
                image.SelectActiveFrame(FrameDimension.Time, i);
            frames.Add(Resize(image, decoded));
            delays.Add(gifDelays[i]);
        }
        return logical;
    }

    private static Size LoadFolder(string path, float maxScale, List<Bitmap> frames, List<int> delays)
    {
        string[] files = Directory.GetFiles(path, "*.png");
        if (files.Length == 0)
            throw new PetLoadException("文件夹里没有 PNG 图片");
        if (files.Length > MaxFrames)
            throw new PetLoadException($"帧数太多（{files.Length} 帧，最多 {MaxFrames} 帧）");
        Array.Sort(files, StrCmpLogicalW);
        int delay = (int)Math.Round(1000f / ReadFps(path));

        Size logical = Size.Empty, decoded = Size.Empty;
        foreach (string file in files)
        {
            if (new FileInfo(file).Length > MaxFileBytes)
                throw new PetLoadException($"{Path.GetFileName(file)} 太大（超过 100 MB）");
            using var stream = new MemoryStream(File.ReadAllBytes(file));
            using Image image = Image.FromStream(stream);
            if (frames.Count == 0)
            {
                // Every frame is drawn at the first one's size.
                (logical, decoded) = Sizes(image.Size, maxScale);
                CheckBudget(files.Length, decoded);
            }
            frames.Add(Resize(image, decoded));
            delays.Add(delay);
        }
        return logical;
    }

    /// <summary>Frame rate from an optional fps.txt in the folder.</summary>
    private static float ReadFps(string folder)
    {
        string file = Path.Combine(folder, "fps.txt");
        try
        {
            if (File.Exists(file) && float.TryParse(File.ReadAllText(file).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fps))
                return Math.Clamp(fps, 1f, 60f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return DefaultFps;
    }

    /// <summary>Per-frame delays in ms; very short ones play at 100 ms, as browsers do.</summary>
    private static int[] GifDelays(Image image, int count)
    {
        var delays = new int[count];
        byte[]? value = image.PropertyIdList.Contains(PropertyTagFrameDelay) ? image.GetPropertyItem(PropertyTagFrameDelay)?.Value : null;
        for (int i = 0; i < count; i++)
        {
            int centiseconds = value is not null && value.Length >= (i + 1) * 4 ? BitConverter.ToInt32(value, i * 4) : 0;
            delays[i] = centiseconds <= 1 ? 100 : centiseconds * 10;
        }
        return delays;
    }

    /// <summary>The logical size to show the picture at, and the pixel size to decode it to.</summary>
    private static (Size Logical, Size Decoded) Sizes(Size natural, float maxScale)
    {
        float fit = Math.Min(1f, MaxLogicalSize / (float)Math.Max(natural.Width, natural.Height));
        var logical = new Size(Math.Max(1, (int)Math.Round(natural.Width * fit)), Math.Max(1, (int)Math.Round(natural.Height * fit)));
        // The largest it will be shown at, but never enlarged beyond the original.
        Size largest = PetCatalog.PixelSize(logical, maxScale);
        return (logical, largest.Width < natural.Width ? largest : natural);
    }

    private static void CheckBudget(int count, Size decoded)
    {
        if ((long)count * decoded.Width * decoded.Height * 4 > MaxDecodedBytes)
            throw new PetLoadException($"动画太大（{count} 帧，每帧 {decoded.Width}×{decoded.Height}），换一个尺寸小些或帧数少些的");
    }

    private static Bitmap Resize(Image source, Size size)
    {
        var frame = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(frame);
        g.CompositingMode = CompositingMode.SourceCopy;
        bool same = size == source.Size;
        g.InterpolationMode = same ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = same ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe from sampling past the edge
        g.DrawImage(source, new Rectangle(Point.Empty, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        return frame;
    }

    private Bitmap Scaled(int index, Size pixels)
    {
        if (pixels != _scaledSize)
        {
            ClearScaled();
            _scaledSize = pixels;
        }
        if (!_scaled.TryGetValue(index, out Bitmap? frame))
            _scaled[index] = frame = Resize(_frames[index], pixels);
        return frame;
    }

    private void ClearScaled()
    {
        foreach (Bitmap frame in _scaled.Values)
            frame.Dispose();
        _scaled.Clear();
    }
}

/// <summary>A pet the menu offers. <see cref="Id"/> is a built-in name or a file or folder name in the pets folder.</summary>
internal sealed record PetChoice(string Id, string Label);

/// <summary>A pet picture that cannot be used, with a message for the user.</summary>
internal sealed class PetLoadException(string message) : Exception(message);

/// <summary>The pets on offer: the built-in ones, then whatever the user put in the pets folder.</summary>
internal static class PetCatalog
{
    public const string HackerId = "hacker";
    public const string KnightId = "knight";
    public const string MonkId = "monk";

    /// <summary>The pet a fresh install shows.</summary>
    public const string DefaultId = DeskCatPet.BlackId;

    /// <summary>To add a built-in pet, implement <see cref="IPetAnimation"/> and list it here and in <see cref="CreateBuiltIn"/>.</summary>
    public static readonly IReadOnlyList<PetChoice> BuiltIn = [.. DeskCatPet.Choices, .. CatPet.Choices, new(HackerId, "小黑客"), new(KnightId, "暗骑士"), new(MonkId, "小和尚")];

    /// <summary>
    /// In Pictures rather than AppData: easy to find when dropping a GIF in, and Explorer on some
    /// machines will not open a folder under the hidden AppData.
    /// </summary>
    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenCheat 宠物");

    private const string ReadmeName = "说明.txt";

    private const string ReadmeText = """
        把动画放进这个文件夹，再从托盘菜单「桌面宠物」里选它。菜单每次打开都会重新读这个文件夹，不用重启。

        支持：
        - GIF 动图（.gif）
        - PNG 图片（.png），单张就是不动的宠物
        - 一个子文件夹装一组 PNG 帧，按文件名顺序播放（比如 001.png、002.png……），每帧大小一样。
          默认每秒 12 帧；在子文件夹里放一个 fps.txt，里面写一个数字（比如 24）就能改。

        透明背景的效果最好：GIF 只有全透明和不透明两种，边缘会有锯齿；要边缘平滑，用带透明通道的 PNG 帧。
        比 200×200 大的会等比缩小，菜单「大小」可以再放大或缩小。最多 600 帧。
        WebP、APNG、视频要先转成 GIF 或 PNG 帧。
        """;

    public static bool IsBuiltIn(string id) => BuiltIn.Any(choice => choice.Id == id);

    public static IPetAnimation CreateBuiltIn(string id) => id switch
    {
        // ~15 fps is plenty for the hacker's idle loop; the knight's quick cut and the monk's knock need 25.
        HackerId => new DrawnPet(new Size(PetArt.Width, PetArt.Height), 66, PetArt.Draw),
        KnightId => new DrawnPet(new Size(KnightArt.Width, KnightArt.Height), 40, KnightArt.Draw),
        MonkId => new DrawnPet(new Size(MonkArt.Width, MonkArt.Height), 40, MonkArt.Draw),
        _ when DeskCatPet.IsDeskCat(id) => DeskCatPet.Load(id),
        _ when CatPet.IsCat(id) => CatPet.Load(id),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "not a built-in pet"),
    };

    public static string PathOf(string id) => Path.Combine(Folder, Path.GetFileName(id));

    public static bool Exists(string id) => IsBuiltIn(id) || File.Exists(PathOf(id)) || Directory.Exists(PathOf(id));

    /// <summary>Pixel size of a pet of <paramref name="logical"/> size drawn at <paramref name="scale"/>.</summary>
    public static Size PixelSize(Size logical, float scale) =>
        new(Math.Max(1, (int)Math.Ceiling(logical.Width * scale)), Math.Max(1, (int)Math.Ceiling(logical.Height * scale)));

    /// <summary>GIF and PNG files in the pets folder, and its subfolders that hold PNG frames.</summary>
    public static List<PetChoice> Custom()
    {
        var found = new List<PetChoice>();
        try
        {
            if (!Directory.Exists(Folder))
                return found;
            foreach (string file in Directory.EnumerateFiles(Folder))
            {
                string extension = Path.GetExtension(file);
                if (extension.Equals(".gif", StringComparison.OrdinalIgnoreCase) || extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    found.Add(new PetChoice(Path.GetFileName(file), Path.GetFileNameWithoutExtension(file)));
            }
            foreach (string folder in Directory.EnumerateDirectories(Folder))
            {
                if (Directory.EnumerateFiles(folder, "*.png").Any())
                    found.Add(new PetChoice(Path.GetFileName(folder), Path.GetFileName(folder)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder just offers nothing extra.
        }

        // "黑呆.gif" and "黑呆.png" side by side: show the full names so they can be told apart.
        var labels = found.GroupBy(choice => choice.Label, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < found.Count; i++)
        {
            if (labels.Contains(found[i].Label))
                found[i] = found[i] with { Label = found[i].Id };
        }
        found.Sort((a, b) => StrCmpLogicalW(a.Label, b.Label));
        return found;
    }

    /// <summary>Creates the pets folder with a short how-to, if it is not there yet.</summary>
    public static void EnsureFolder()
    {
        Directory.CreateDirectory(Folder);
        string readme = Path.Combine(Folder, ReadmeName);
        if (!File.Exists(readme))
            File.WriteAllText(readme, ReadmeText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }
}
