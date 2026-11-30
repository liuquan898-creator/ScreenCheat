using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// The desktop pet shown while protection is on: a small always-on-top, per-pixel-alpha
/// window that plays an <see cref="IPetAnimation"/>. Drag it with the left button; the right
/// button asks for the app menu. It never takes focus. While it shows a <see cref="IReactivePet"/>,
/// it tells it about keys, clicks and the cursor anywhere on the desktop.
/// </summary>
internal sealed class PetWindow : NativeWindow, IDisposable
{
    private const int MarginLogical = 16;

    private readonly System.Windows.Forms.Timer _frames = new();
    private readonly RawInputListener _input = new();
    private IPetAnimation _animation;
    private float _zoom;
    private long _start = Stopwatch.GetTimestamp(); // TickCount64 moves in 15.6 ms steps; frames are 15–31 ms apart
    private Point _cursor; // where the cursor was last frame, to notice it moving
    private int _shownFrame = int.MinValue; // what the window shows now; skips redrawing an unchanged frame
    private Size _size;
    private float _scale;
    private IntPtr _memDc, _dib, _oldBitmap;
    private Bitmap? _surface;
    private Graphics? _graphics;
    private bool _dragging;
    private Point _dragCursorStart, _dragWindowStart;

    /// <param name="zoom">Size multiplier on top of the monitor's scale (the 小 / 中 / 大 menu).</param>
    public PetWindow(IPetAnimation animation, float zoom)
    {
        _animation = animation;
        _zoom = zoom;
        _frames.Interval = animation.FrameInterval;
        CreateHandle(new CreateParams
        {
            Caption = "ScreenCheat Pet",
            Style = WS_POPUP,
            ExStyle = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE,
            Width = 1,
            Height = 1,
        });
        _frames.Tick += (_, _) => Render();
    }

    /// <summary>Plays another animation, or the same one at another size. The window keeps its top-left corner.</summary>
    public void SetAnimation(IPetAnimation animation, float zoom)
    {
        if (ReferenceEquals(animation, _animation) && zoom == _zoom)
            return;
        bool restart = !ReferenceEquals(animation, _animation);
        _animation = animation;
        _zoom = zoom;
        _frames.Interval = animation.FrameInterval;
        if (restart)
            _start = Stopwatch.GetTimestamp();
        _shownFrame = int.MinValue;
        UpdateScale();
        if (Visible)
        {
            if (restart)
                Listen();
            Render();
        }
    }

    /// <summary>Raised after the user drops the pet somewhere new (top-left, physical pixels).</summary>
    public event Action<Point>? Moved;

    /// <summary>Raised on right-click.</summary>
    public event Action? MenuRequested;

    public bool Visible { get; private set; }

    public Point Location => GetWindowRect(Handle, out RECT r) ? new Point(r.Left, r.Top) : Point.Empty;

    /// <summary>Shows the pet at a saved position, or bottom-right of the primary screen if that is null or off-screen.</summary>
    /// <param name="below">
    /// A topmost window to slot the pet in under (the lowest overlay while protection is on), so it
    /// never shows above it even for a moment; zero puts it at the top.
    /// </param>
    public void Show(Point? savedTopLeft, IntPtr below)
    {
        Point target;
        if (savedTopLeft is Point saved && IsOnScreen(saved))
        {
            target = saved;
            MoveTo(target);
            UpdateScale();
        }
        else
        {
            // Land on the primary screen first so the size is computed for its DPI.
            Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 800, 600);
            MoveTo(work.Location);
            UpdateScale();
            int margin = (int)(MarginLogical * _scale);
            target = new Point(work.Right - _size.Width - margin, work.Bottom - _size.Height - margin);
            MoveTo(target);
        }

        _shownFrame = int.MinValue;
        Listen();
        Render();
        SetWindowPos(Handle, below != IntPtr.Zero ? below : HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Visible = true;
        _frames.Start();
    }

    public void Hide()
    {
        _frames.Stop();
        _input.Stop();
        EndDrag();
        if (Visible)
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
        Visible = false;
    }

    public void Dispose()
    {
        Hide();
        _frames.Dispose();
        FreeSurface();
        if (Handle != IntPtr.Zero)
            DestroyHandle();
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_MOUSEACTIVATE:
                m.Result = MA_NOACTIVATE;
                return;
            case WM_SETCURSOR:
                // The window class has no cursor, so without this the pointer keeps whatever the last
                // window set: a spinner, an I-beam. A hand says it can be stroked, dragged and right-clicked.
                Cursor.Current = Cursors.Hand;
                m.Result = 1;
                return;
            case WM_LBUTTONDOWN:
                _dragging = true;
                _dragCursorStart = ToScreen(m.LParam);
                _dragWindowStart = Location;
                SetCapture(Handle);
                return;
            case WM_MOUSEMOVE:
                if (_dragging)
                {
                    Point cursor = ToScreen(m.LParam);
                    MoveTo(new Point(_dragWindowStart.X + cursor.X - _dragCursorStart.X, _dragWindowStart.Y + cursor.Y - _dragCursorStart.Y));
                }
                return;
            case WM_LBUTTONUP:
                if (_dragging)
                {
                    EndDrag();
                    Moved?.Invoke(Location);
                }
                return;
            case WM_CAPTURECHANGED:
                _dragging = false;
                return;
            case WM_RBUTTONUP:
                MenuRequested?.Invoke();
                return;
            case WM_DPICHANGED:
                // Dragged onto a monitor with a different scale: redraw at the new size.
                UpdateScale();
                if (Visible)
                    Render();
                m.Result = IntPtr.Zero;
                return;
            case WM_INPUT:
                if (_input.Read(m.LParam) is PetStimulus stimulus && _animation is IReactivePet pet)
                {
                    pet.Notice(stimulus, Seconds);
                    KeepPace();
                }
                break; // DefWindowProc still has to see it
        }
        base.WndProc(ref m);
    }

    private double Seconds => Stopwatch.GetElapsedTime(_start).TotalSeconds;

    /// <summary>Listens to input for a reacting pet (and only then), and tells it the user is here.</summary>
    private void Listen()
    {
        if (_animation is not IReactivePet pet)
        {
            _input.Stop();
            return;
        }
        _input.Start(Handle);
        if (GetCursorPos(out POINT cursor))
            _cursor = new Point(cursor.X, cursor.Y);
        pet.Notice(PetStimulus.Shown, Seconds);
    }

    /// <summary>Tells a reacting pet where the cursor is, when it has moved since the last frame.</summary>
    private void WatchCursor(IReactivePet pet, double seconds)
    {
        if (!GetCursorPos(out POINT point))
            return;
        var cursor = new Point(point.X, point.Y);
        if (cursor == _cursor)
            return;
        _cursor = cursor;
        Point origin = Location;
        pet.Watch(new PointF((cursor.X - origin.X) / _scale, (cursor.Y - origin.Y) / _scale), seconds);
    }

    /// <summary>Follows the animation's frame rate, which may change from frame to frame.</summary>
    private void KeepPace()
    {
        int interval = _animation.FrameInterval;
        if (_frames.Interval != interval)
            _frames.Interval = interval;
    }

    private void EndDrag()
    {
        if (_dragging)
        {
            _dragging = false;
            ReleaseCapture();
        }
    }

    /// <summary>Client coordinates in a mouse message's lParam, converted to screen coordinates.</summary>
    private Point ToScreen(IntPtr lParam)
    {
        long value = lParam.ToInt64();
        var point = new POINT { X = (short)(value & 0xFFFF), Y = (short)((value >> 16) & 0xFFFF) };
        ClientToScreen(Handle, ref point);
        return new Point(point.X, point.Y);
    }

    private void MoveTo(Point topLeft)
    {
        SetWindowPos(Handle, IntPtr.Zero, topLeft.X, topLeft.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static bool IsOnScreen(Point topLeft)
    {
        // Require a decent chunk of the pet to be on some screen, so it can always be grabbed.
        var probe = new Rectangle(topLeft.X + 20, topLeft.Y + 20, 40, 40);
        return Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(probe));
    }

    private void UpdateScale()
    {
        float dpiScale = GetDpiForWindow(Handle) / 96f;
        if (dpiScale <= 0)
            dpiScale = 1f;
        float scale = dpiScale * _zoom;
        Size size = PetCatalog.PixelSize(_animation.Size, scale);
        if (scale == _scale && size == _size && _surface is not null)
            return;
        _scale = scale;
        _size = size;
        CreateSurface();
    }

    /// <summary>A premultiplied 32-bit DIB that GDI+ draws into and UpdateLayeredWindow reads from.</summary>
    private void CreateSurface()
    {
        FreeSurface();
        IntPtr screen = GetDC(IntPtr.Zero);
        try
        {
            _memDc = CreateCompatibleDC(screen);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }

        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = _size.Width,
            biHeight = -_size.Height, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        _dib = CreateDIBSection(_memDc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
            throw new Win32Exception("CreateDIBSection failed");
        _oldBitmap = SelectObject(_memDc, _dib);

        _surface = new Bitmap(_size.Width, _size.Height, _size.Width * 4, PixelFormat.Format32bppPArgb, bits);
        _graphics = Graphics.FromImage(_surface);
        _shownFrame = int.MinValue;
    }

    private void FreeSurface()
    {
        _graphics?.Dispose();
        _graphics = null;
        _surface?.Dispose();
        _surface = null;
        if (_memDc != IntPtr.Zero)
        {
            SelectObject(_memDc, _oldBitmap);
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        if (_dib != IntPtr.Zero)
        {
            DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }
    }

    private void Render()
    {
        if (_graphics is null)
            return;
        double seconds = Seconds;
        if (_animation is IReactivePet pet)
            WatchCursor(pet, seconds);
        int frame = _animation.FrameAt(seconds);
        if (frame >= 0 && frame == _shownFrame)
        {
            KeepPace();
            return;
        }
        _shownFrame = frame;

        _graphics.Clear(Color.Transparent);
        System.Drawing.Drawing2D.GraphicsState state = _graphics.Save();
        _animation.Draw(_graphics, _scale, _size, seconds);
        _graphics.Restore(state);
        _graphics.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);

        var size = new SIZE { Width = _size.Width, Height = _size.Height };
        var source = new POINT();
        var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, _memDc, ref source, 0, ref blend, ULW_ALPHA);
        KeepPace();
    }
}
