using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ScreenCheat;

/// <summary>A look the user can pick from the menu.</summary>
internal sealed record PetLookInfo(string Id, string Name);

/// <summary>Raised when a look cannot be loaded; the message is meant for the user.</summary>
internal sealed class PetLookException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The pet's looks: the code-drawn hacker, the cats built into the exe (Pets\*.png), and any
/// PNG the user drops into <see cref="Folder"/>. A picture "name.png" may come with
/// "name.blink.png": the same size, transparent except where it closes the eyes.
/// </summary>
internal static class PetLooks
{
    public const string DefaultId = "hoodie";
    public const string HackerId = "hacker";

    private const string FilePrefix = "file:";
    private const string BlinkSuffix = ".blink";
    private const string ResourcePrefix = "Pets.";
    private const long MaxFileBytes = 32L * 1024 * 1024;
    private const int MaxSide = 480;          // pictures are scaled down to this when loaded
    private const byte OpaqueAlpha = 32;      // fainter pixels don't count when cropping the picture

    private static readonly PetLookInfo[] BuiltIn =
    [
        new("hoodie", "黑猫卫衣"),
        new("laptop", "橘猫敲电脑"),
        new("box", "纸箱奶牛猫"),
        new("ragdoll", "布偶猫抱鱼"),
        new("headphones", "三花听歌"),
        new("shades", "墨镜英短"),
        new(HackerId, "小黑客（原版）"),
    ];

    /// <summary>%AppData%\ScreenCheat\pets: the user's own pictures.</summary>
    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenCheat", "pets");

    public static IReadOnlyList<PetLookInfo> BuiltInLooks => BuiltIn;

    /// <summary>The user's pictures in <see cref="Folder"/>, by name; the blink overlays are not looks of their own.</summary>
    public static IReadOnlyList<PetLookInfo> CustomLooks()
    {
        try
        {
            if (!Directory.Exists(Folder))
                return [];
            return Directory.EnumerateFiles(Folder, "*.png")
                .Select(path => Path.GetFileNameWithoutExtension(path))
                .Where(name => !name.EndsWith(BlinkSuffix, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.CurrentCultureIgnoreCase)
                .Select(name => new PetLookInfo(FilePrefix + name, name))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder just means no custom looks in the menu this time.
            return [];
        }
    }

    /// <summary>Loads a look. Throws <see cref="PetLookException"/> if it is unknown or its picture can't be used.</summary>
    public static IPetLook Load(string id)
    {
        // A hand-edited settings.json can hold "PetLook": null despite the non-null type.
        if (string.IsNullOrEmpty(id))
            throw new PetLookException("没有指定形象。");
        if (id == HackerId)
            return new HackerLook();

        if (id.StartsWith(FilePrefix, StringComparison.Ordinal))
        {
            string name = id[FilePrefix.Length..];
            // The id comes from settings.json, which can be edited by hand: keep it to a plain file name.
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new PetLookException($"文件名无效：{name}");
            string blinkPath = Path.Combine(Folder, name + BlinkSuffix + ".png");
            return LoadSprite(
                $"{name}.png",
                () => ReadFile(Path.Combine(Folder, name + ".png")),
                File.Exists(blinkPath) ? () => ReadFile(blinkPath) : null);
        }

        if (!BuiltIn.Any(look => look.Id == id))
            throw new PetLookException($"没有这个形象：{id}");
        Assembly assembly = typeof(PetLooks).Assembly;
        string blinkResource = ResourcePrefix + id + BlinkSuffix + ".png";
        bool hasBlink = assembly.GetManifestResourceInfo(blinkResource) is not null;
        return LoadSprite(
            id,
            () => OpenResource(ResourcePrefix + id + ".png"),
            hasBlink ? () => OpenResource(blinkResource) : null);
    }

    /// <summary>Loads a look, falling back to the default one if it can't be loaded (say, its file was deleted).</summary>
    public static IPetLook LoadOrDefault(string id)
    {
        try
        {
            return Load(id);
        }
        catch (PetLookException)
        {
            return Load(DefaultId);
        }
    }

    private static SpriteLook LoadSprite(string label, Func<Stream> openPicture, Func<Stream>? openBlink)
    {
        try
        {
            using Stream pictureStream = openPicture();
            using var picture = new Bitmap(pictureStream);
            using Stream? blinkStream = openBlink?.Invoke();
            using Bitmap? blink = blinkStream is null ? null : new Bitmap(blinkStream);
            if (blink is not null && blink.Size != picture.Size)
                throw new PetLookException($"{label} 的闭眼图尺寸是 {blink.Width}×{blink.Height}，要和原图的 {picture.Width}×{picture.Height} 一样。");

            Rectangle crop = OpaqueBounds(picture)
                ?? throw new PetLookException($"{label} 是全透明的，看不到任何内容。");
            float shrink = Math.Min(1f, (float)MaxSide / Math.Max(crop.Width, crop.Height));
            var size = new Size(Math.Max(1, (int)Math.Round(crop.Width * shrink)), Math.Max(1, (int)Math.Round(crop.Height * shrink)));

            Bitmap preparedPicture = Prepare(picture, crop, size);
            try
            {
                Bitmap? preparedBlink = blink is null ? null : Prepare(blink, crop, size);
                return new SpriteLook(preparedPicture, preparedBlink);
            }
            catch
            {
                preparedPicture.Dispose();
                throw;
            }
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException or IOException or UnauthorizedAccessException)
        {
            // GDI+ reports a file that isn't a usable image as ArgumentException (or, for some formats, OutOfMemoryException).
            throw new PetLookException($"无法读取 {label}：{e.Message}", e);
        }
    }

    /// <summary>Reads the whole file up front, so the picture never keeps it locked.</summary>
    private static MemoryStream ReadFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new PetLookException($"找不到 {info.Name}。");
        if (info.Length > MaxFileBytes)
            throw new PetLookException($"{info.Name} 太大了（超过 {MaxFileBytes / 1024 / 1024} MB）。");
        return new MemoryStream(File.ReadAllBytes(path), writable: false);
    }

    private static Stream OpenResource(string name) =>
        typeof(PetLooks).Assembly.GetManifestResourceStream(name)
            ?? throw new PetLookException($"程序里缺少图片资源 {name}。");

    /// <summary>The smallest rectangle holding every pixel that is more than faintly visible; null if there are none.</summary>
    private static unsafe Rectangle? OpaqueBounds(Bitmap bitmap)
    {
        var all = new Rectangle(Point.Empty, bitmap.Size);
        BitmapData data = bitmap.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
            for (int y = 0; y < data.Height; y++)
            {
                byte* row = (byte*)data.Scan0 + (long)y * data.Stride;
                for (int x = 0; x < data.Width; x++)
                {
                    if (row[x * 4 + 3] <= OpaqueAlpha)
                        continue;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = y;
                }
            }
            return right < 0 ? null : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>Copies the cropped area into a new premultiplied bitmap of the given size.</summary>
    private static Bitmap Prepare(Bitmap source, Rectangle crop, Size size)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        try
        {
            using Graphics g = Graphics.FromImage(result);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(source, new Rectangle(Point.Empty, size), crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, attributes);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
