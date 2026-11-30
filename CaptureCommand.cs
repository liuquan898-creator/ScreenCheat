using System.Drawing.Imaging;
using System.Text;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// <c>--capture &lt;file&gt; [--display N]</c>: saves what the screen shows to an image file, for scripts
/// and AI assistants, without turning protection off. It runs in the second launch itself: it finds
/// the running instance's overlays and rebuilds the areas under them from per-window captures, the
/// same way the screenshot tool does (<see cref="ScreenCapture"/>). With protection off or no
/// instance running it is a plain screenshot.
/// </summary>
internal static class CaptureCommand
{
    public const int Saved = 0;
    public const int Failed = 1;

    public static int Run(string[] args, int at)
    {
        if (at + 1 >= args.Length || args[at + 1].StartsWith("--", StringComparison.Ordinal))
            return Failed;
        string path;
        try
        {
            path = Path.GetFullPath(args[at + 1]);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Failed;
        }

        int? display = null;
        int displayAt = Array.FindIndex(args, arg => arg.Equals("--display", StringComparison.OrdinalIgnoreCase));
        if (displayAt >= 0)
        {
            if (displayAt + 1 >= args.Length || !int.TryParse(args[displayAt + 1], out int number))
                return Failed;
            display = number;
        }

        // Physical pixels throughout, like the running instance.
        ApplicationConfiguration.Initialize();
        Rectangle? area = null;
        if (display is int n)
        {
            Screen? screen = Screen.AllScreens.FirstOrDefault(s => TrayApp.DisplayNumber(s) == n);
            if (screen is null)
                return Failed;
            area = screen.Bounds;
        }

        uint instance = CommandChannel.RunningProcessId();
        List<Rectangle> covered = instance == 0 ? [] : OverlayAreas(instance);

        // Per-window capture runs on MTA threads.
        bool ok = false;
        var worker = new Thread(() =>
        {
            try
            {
                using ScreenSnapshot shot = ScreenCapture.Take(covered, instance);
                Save(shot, area ?? shot.Bounds, path);
                ok = true;
            }
            catch (Exception)
            {
                // Reported through the exit code; there is no console to write to.
            }
        })
        {
            Name = "ScreenCheat --capture",
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        return ok ? Saved : Failed;
    }

    /// <summary>Screen areas under the running instance's overlays, in physical pixels.</summary>
    private static List<Rectangle> OverlayAreas(uint instance)
    {
        var areas = new List<Rectangle>();
        var caption = new StringBuilder(64);
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != instance || !IsWindowVisible(hwnd))
                return true;
            caption.Clear();
            GetWindowTextW(hwnd, caption, caption.Capacity);
            if (caption.ToString() == OverlayWindow.Caption && GetWindowRect(hwnd, out RECT r))
                areas.Add(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
            return true;
        }, IntPtr.Zero);
        return areas;
    }

    private static void Save(ScreenSnapshot shot, Rectangle area, string path)
    {
        Rectangle source = Rectangle.Intersect(area, shot.Bounds);
        if (source.IsEmpty)
            throw new ArgumentException("area is off the screen");
        source.Offset(-shot.Bounds.X, -shot.Bounds.Y);
        using Bitmap picture = shot.Image.Bitmap.Clone(source, PixelFormat.Format24bppRgb);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".jpg" or ".jpeg")
        {
            ImageCodecInfo jpeg = ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
            picture.Save(path, jpeg, parameters);
        }
        else
        {
            picture.Save(path, extension == ".bmp" ? ImageFormat.Bmp : ImageFormat.Png);
        }
    }
}
