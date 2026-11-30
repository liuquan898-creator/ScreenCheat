using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>A frozen picture of the whole virtual screen, plus the windows that were on it.</summary>
internal sealed class ScreenSnapshot : IDisposable
{
    public ScreenSnapshot(Rectangle bounds, DibBitmap image, IReadOnlyList<Rectangle> windows)
    {
        Bounds = bounds;
        Image = image;
        Windows = windows;
    }

    /// <summary>The virtual screen, in physical pixels.</summary>
    public Rectangle Bounds { get; }

    /// <summary>The picture; pixel (0, 0) is <see cref="Bounds"/>.Location.</summary>
    public DibBitmap Image { get; }

    /// <summary>Visible top-level windows a click can select, topmost first, in screen coordinates.</summary>
    public IReadOnlyList<Rectangle> Windows { get; }

    public void Dispose() => Image.Dispose();
}

/// <summary>
/// Takes a screenshot that is not blacked out by our own overlays, without ever lifting them.
/// </summary>
/// <remarks>
/// Ordinary screen capture (GDI, DXGI, Windows.Graphics.Capture of a monitor) sees the overlays as
/// black, and turning protection off even for one frame would let every recorder grab that frame.
/// So the covered areas are rebuilt instead: each window under them is captured on its own
/// (per-window capture is not affected by the overlays) and the captures are stacked in z-order.
/// Areas no overlay covers are taken with a plain screen copy. The result matches a real
/// screenshot except for window shadows and the blur behind translucent surfaces (taskbar).
/// </remarks>
internal static class ScreenCapture
{
    private const uint LWA_COLORKEY_FLAG = 0x1;

    // Desktop windows: clicking the desktop selects the whole monitor rather than these.
    private static readonly HashSet<string> DesktopClasses = new(StringComparer.Ordinal) { "Progman", "WorkerW" };

    /// <param name="covered">Screen areas under the protection overlays, in physical pixels; empty when protection is off.</param>
    /// <param name="overlayProcess">
    /// The process that owns the overlays, when that is not this one (<c>--capture</c> runs in a
    /// second launch). Its windows are left out of the rebuilt picture, like our own.
    /// </param>
    public static ScreenSnapshot Take(IReadOnlyList<Rectangle> covered, uint overlayProcess = 0)
    {
        Rectangle bounds = SystemInformation.VirtualScreen;
        var image = new DibBitmap(bounds.Size); // starts out black
        try
        {
            // A plain copy only where no overlay covers the screen: under them it would be black
            // anyway, and copying a large desktop through GDI is slow.
            List<Rectangle> uncovered = Uncovered(covered);
            if (uncovered.Count > 0)
            {
                // Let the compositor show anything we just hid (the pet) before copying the screen.
                DwmFlush();
                IntPtr screen = GetDC(IntPtr.Zero);
                try
                {
                    foreach (Rectangle r in uncovered)
                        BitBlt(image.Dc, r.X - bounds.X, r.Y - bounds.Y, r.Width, r.Height, screen, r.X, r.Y, SRCCOPY);
                }
                finally
                {
                    ReleaseDC(IntPtr.Zero, screen);
                }
            }

            List<WindowInfo> windows = EnumerateWindows(overlayProcess);
            if (covered.Count > 0)
                Rebuild(image, bounds, covered, windows);

            List<Rectangle> targets = windows
                .Where(w => w.IsClickTarget && w.Frame.IntersectsWith(bounds))
                .Select(w => w.Frame)
                .ToList();
            return new ScreenSnapshot(bounds, image, targets);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>Paints the covered areas of <paramref name="image"/> from per-window captures, bottom window first.</summary>
    private static void Rebuild(DibBitmap image, Rectangle bounds, IReadOnlyList<Rectangle> covered, List<WindowInfo> topFirst)
    {
        List<WindowInfo> stack = topFirst
            .Where(w => !w.IsInvisible && covered.Any(area => area.IntersectsWith(w.Frame)))
            .Reverse()
            .ToList();
        Bitmap?[] captures = WindowCapture.Capture(stack.Select(w => w.Handle).ToList());
        try
        {
            using Graphics g = Graphics.FromImage(image.Bitmap);
            using var clip = new Region();
            clip.MakeEmpty();
            foreach (Rectangle area in covered)
                clip.Union(Offset(area, bounds));
            g.Clip = clip;
            g.CompositingMode = CompositingMode.SourceOver;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            for (int i = 0; i < stack.Count; i++)
            {
                WindowInfo window = stack[i];
                captures[i] ??= window.IsLayered ? null : PrintWindowCapture(window);
                Bitmap? capture = captures[i];
                if (capture is null)
                    continue;

                // A window capture covers the visible frame (no invisible resize borders); the
                // PrintWindow fallback covers the whole window rectangle.
                Rectangle source = new(Point.Empty, capture.Size);
                Rectangle target;
                if (capture.Size == window.Frame.Size)
                {
                    target = window.Frame;
                }
                else if (capture.Size == window.Rect.Size)
                {
                    Rectangle frame = Rectangle.Intersect(window.Frame, window.Rect);
                    source = new Rectangle(frame.X - window.Rect.X, frame.Y - window.Rect.Y, frame.Width, frame.Height);
                    target = frame;
                }
                else
                {
                    target = window.Frame; // window resized mid-capture: stretch rather than misplace
                }

                if (window.Opacity < 1f || window.ColorKey is not null)
                    ApplyLayering(capture, window.Opacity, window.ColorKey);
                g.DrawImage(capture, Offset(target, bounds), source, GraphicsUnit.Pixel);
            }
        }
        finally
        {
            foreach (Bitmap? capture in captures)
                capture?.Dispose();
        }
    }

    /// <summary>
    /// Applies what the compositor does on screen for SetLayeredWindowAttributes windows, which a
    /// window capture leaves out: the colour key becomes transparent and the whole window is faded
    /// to its opacity. Done on the pixels directly; GDI+'s ImageAttributes path is several times
    /// slower, and these are often full-screen watermark windows.
    /// </summary>
    private static unsafe void ApplyLayering(Bitmap capture, float opacity, Color? colorKey)
    {
        var all = new Rectangle(Point.Empty, capture.Size);
        BitmapData data = capture.LockBits(all, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            uint key = colorKey is Color c ? (uint)(c.R << 16 | c.G << 8 | c.B) : uint.MaxValue;
            uint scale = (uint)Math.Round(Math.Clamp(opacity, 0f, 1f) * 256);
            for (int y = 0; y < data.Height; y++)
            {
                uint* row = (uint*)((byte*)data.Scan0 + (long)y * data.Stride);
                for (int x = 0; x < data.Width; x++)
                {
                    uint px = row[x]; // premultiplied 0xAARRGGBB
                    if ((px & 0xFFFFFF) == key && px >> 24 == 0xFF)
                    {
                        row[x] = 0;
                    }
                    else if (scale < 256)
                    {
                        uint rb = (px & 0x00FF00FF) * scale >> 8 & 0x00FF00FF;
                        uint ag = (px >> 8 & 0x00FF00FF) * scale & 0xFF00FF00;
                        row[x] = ag | rb;
                    }
                }
            }
        }
        finally
        {
            capture.UnlockBits(data);
        }
    }

    /// <summary>The parts of the monitors that no overlay covers.</summary>
    private static List<Rectangle> Uncovered(IReadOnlyList<Rectangle> covered)
    {
        using var region = new Region();
        region.MakeEmpty();
        foreach (Screen screen in Screen.AllScreens)
            region.Union(screen.Bounds);
        foreach (Rectangle area in covered)
            region.Exclude(area);
        using var identity = new Matrix();
        return region.GetRegionScans(identity)
            .Select(Rectangle.Round)
            .Where(r => r.Width > 0 && r.Height > 0)
            .ToList();
    }

    /// <summary>Fallback for windows that refuse per-window capture.</summary>
    private static Bitmap? PrintWindowCapture(WindowInfo window)
    {
        var bitmap = new Bitmap(window.Rect.Width, window.Rect.Height, PixelFormat.Format32bppRgb);
        bool ok;
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                ok = PrintWindow(window.Handle, hdc, PW_RENDERFULLCONTENT);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        if (ok)
            return bitmap;
        bitmap.Dispose();
        return null;
    }

    /// <summary>Visible, uncloaked, non-minimized top-level windows of other processes, topmost first.</summary>
    private static List<WindowInfo> EnumerateWindows(uint overlayProcess)
    {
        uint self = (uint)Environment.ProcessId;
        var windows = new List<WindowInfo>();
        var className = new System.Text.StringBuilder(64);
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == self || pid == overlayProcess) // our overlays, pet and menus
                return true;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true; // other virtual desktop, suspended app, hidden shell surface
            if (!GetWindowRect(hwnd, out RECT r) || r.Right <= r.Left || r.Bottom <= r.Top)
                return true;

            Rectangle rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            Rectangle frame = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT f, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) == 0
                && f.Right > f.Left && f.Bottom > f.Top
                ? Rectangle.FromLTRB(f.Left, f.Top, f.Right, f.Bottom)
                : rect;

            int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
            float opacity = 1f;
            Color? colorKey = null;
            bool layered = (exStyle & WS_EX_LAYERED) != 0;
            if (layered && GetLayeredWindowAttributes(hwnd, out uint key, out byte alpha, out uint flags))
            {
                if ((flags & LWA_ALPHA) != 0)
                    opacity = alpha / 255f;
                if ((flags & LWA_COLORKEY_FLAG) != 0)
                    colorKey = ColorTranslator.FromWin32((int)key);
            }

            className.Clear();
            GetClassNameW(hwnd, className, className.Capacity);
            windows.Add(new WindowInfo(hwnd, rect, frame, className.ToString(), exStyle, layered, opacity, colorKey));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static Rectangle Offset(Rectangle r, Rectangle bounds) => new(r.X - bounds.X, r.Y - bounds.Y, r.Width, r.Height);

    private sealed record WindowInfo(IntPtr Handle, Rectangle Rect, Rectangle Frame, string ClassName, int ExStyle,
        bool IsLayered, float Opacity, Color? ColorKey)
    {
        /// <summary>Fully transparent (an idle overlay of some other app): nothing to draw.</summary>
        public bool IsInvisible => Opacity <= 0f || Frame.Width < 2 || Frame.Height < 2;

        /// <summary>Something a user would mean by "this window": not click-through, not invisible, not the desktop.</summary>
        public bool IsClickTarget =>
            !IsInvisible && (ExStyle & WS_EX_TRANSPARENT) == 0 && Opacity >= 0.25f
            && Frame.Width >= 16 && Frame.Height >= 16 && !DesktopClasses.Contains(ClassName);
    }
}
