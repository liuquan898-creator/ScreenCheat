using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// The screenshot UI: one window over the whole virtual screen showing the frozen snapshot. Hover
/// highlights the window under the cursor and a click selects it; dragging selects an area. The
/// selection can then be moved, resized, copied (完成 / Enter / double-click / Ctrl+C) or saved
/// (保存 / Ctrl+S). Esc or a right-click with nothing selected leaves.
/// </summary>
/// <remarks>
/// While protection is on the window carries the same capture mark as the overlays, so recorders
/// see black instead of the frozen picture. Everything is in physical pixels; window coordinates
/// are screen coordinates minus the snapshot origin.
/// </remarks>
internal sealed class SnipWindow : NativeWindow, IDisposable
{
    private enum Drag { None, Pending, Select, Move, Resize, Button }

    private enum Command { Cancel, Save, Copy }

    private static readonly Color Accent = Color.FromArgb(38, 132, 255);
    private static readonly (string Text, Command Command)[] Buttons = [("取消", Command.Cancel), ("保存", Command.Save), ("完成", Command.Copy)];
    private const byte DimAlpha = 110;
    private const int DragThreshold = 3;

    // TextRenderer ignores the Graphics transform unless asked; painting is offset to the dirty area.
    private const TextFormatFlags TextCentered = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
        | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsTranslateTransform;

    private readonly ScreenSnapshot _shot;
    private readonly Rectangle _client;
    private readonly List<Rectangle> _windows;   // window coordinates, topmost first
    private readonly List<Rectangle> _monitors;  // window coordinates
    private readonly Func<IWin32Window, Bitmap, bool> _save;
    private readonly Action<Bitmap> _copy;
    private readonly DibBitmap _black = new(new Size(1, 1));
    private DibBitmap? _back;

    private Rectangle _sel;          // highlighted area: hovered window, area being dragged, or the selection
    private bool _selected;          // _sel is a fixed selection (handles and toolbar shown)
    private Drag _drag;
    private Point _down;
    private Rectangle _selAtDown;
    private int _handle;             // 0..7 clockwise from top-left, while resizing
    private int _hotButton = -1, _pressedButton = -1;
    private float _scale = 1f;
    private Rectangle _label, _toolbar;
    private bool _finished;

    /// <param name="save">Shows a save dialog owned by the given window; true if the picture was saved.</param>
    public SnipWindow(ScreenSnapshot shot, Func<IWin32Window, Bitmap, bool> save, Action<Bitmap> copy)
    {
        _shot = shot;
        _save = save;
        _copy = copy;
        _client = new Rectangle(Point.Empty, shot.Bounds.Size);
        _windows = shot.Windows.Select(ToClient).Select(r => Rectangle.Intersect(r, _client)).Where(r => !r.IsEmpty).ToList();
        _monitors = Screen.AllScreens.Select(s => ToClient(s.Bounds)).ToList();
    }

    /// <summary>Raised once, when the user copies, saves or cancels.</summary>
    public event Action? Finished;

    /// <param name="protect">Mark the window so captures see black (protection is on).</param>
    public void Show(bool protect)
    {
        CreateHandle(new CreateParams
        {
            Caption = "ScreenCheat Snip",
            ClassStyle = CS_DBLCLKS,
            X = _shot.Bounds.X,
            Y = _shot.Bounds.Y,
            Width = _shot.Bounds.Width,
            Height = _shot.Bounds.Height,
            Style = WS_POPUP,
            ExStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
        });
        // Marked before it is ever visible, so no recorded frame shows the frozen picture.
        if (protect && !SetWindowDisplayAffinity(Handle, WDA_MONITOR))
        {
            DestroyHandle();
            throw new Win32Exception();
        }

        UpdateHover(ToClient(Cursor.Position));
        ShowWindow(Handle, SW_SHOW);
        Activate();
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
            DestroyHandle();
        _back?.Dispose();
        _black.Dispose();
    }

    /// <summary>Takes the keyboard focus. The hotkey arrives through a hook, which does not by itself allow that.</summary>
    private void Activate()
    {
        if (SetForegroundWindow(Handle) && GetForegroundWindow() == Handle)
            return;
        uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint thisThread = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == thisThread)
            return;
        AttachThreadInput(thisThread, foregroundThread, true);
        SetForegroundWindow(Handle);
        AttachThreadInput(thisThread, foregroundThread, false);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_ERASEBKGND:
                m.Result = 1;
                return;
            case WM_PAINT:
                Paint();
                return;
            case WM_SETCURSOR:
                Cursor.Current = CursorAt(ToClient(Cursor.Position));
                m.Result = 1;
                return;
            case WM_DPICHANGED:
                m.Result = IntPtr.Zero; // keep covering the whole virtual screen
                return;
            case WM_MOUSEMOVE:
                OnMouseMove(PointFrom(m.LParam));
                return;
            case WM_LBUTTONDOWN:
                OnMouseDown(PointFrom(m.LParam));
                return;
            case WM_LBUTTONUP:
                OnMouseUp(PointFrom(m.LParam));
                return;
            case WM_LBUTTONDBLCLK:
                OnDoubleClick(PointFrom(m.LParam));
                return;
            case WM_RBUTTONUP:
                OnRightClick();
                return;
            case WM_CAPTURECHANGED:
                // Capture taken away mid-drag (Alt+Tab, a dialog): keep what was dragged, press nothing.
                if (_drag != Drag.None && m.LParam != Handle)
                    EndDrag(ToClient(Cursor.Position), pressButtons: false);
                return;
            case WM_GETDLGCODE:
                // The WinForms message loop runs IsDialogMessage on windows that are not WinForms
                // controls, which would turn Esc / Enter into dialog commands and never deliver them.
                m.Result = DLGC_WANTALLKEYS;
                return;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                OnKey((Keys)(int)m.WParam);
                return;
        }
        base.WndProc(ref m);
    }

    // ---- Input ----

    private void OnMouseDown(Point p)
    {
        if (_finished)
            return;
        SetCapture(Handle);
        _down = p;
        if (_selected && ButtonAt(p) is int button and >= 0)
        {
            _drag = Drag.Button;
            _pressedButton = button;
            return;
        }
        if (_selected)
        {
            int handle = HandleAt(p);
            if (handle >= 0)
            {
                _drag = Drag.Resize;
                _handle = handle;
                _selAtDown = _sel;
                return;
            }
            if (_sel.Contains(p))
            {
                _drag = Drag.Move;
                _selAtDown = _sel;
                Change(() => { }); // hide the toolbar while moving
                return;
            }
        }
        _drag = Drag.Pending; // becomes a new selection once the mouse really moves
    }

    private void OnMouseMove(Point p)
    {
        switch (_drag)
        {
            case Drag.None:
                if (_selected)
                    SetHotButton(ButtonAt(p));
                else
                    UpdateHover(p);
                break;
            case Drag.Pending:
                if (Math.Abs(p.X - _down.X) > DragThreshold || Math.Abs(p.Y - _down.Y) > DragThreshold)
                {
                    _drag = Drag.Select;
                    Change(() =>
                    {
                        _selected = false;
                        _sel = Span(_down, p);
                    });
                }
                break;
            case Drag.Select:
                Change(() => _sel = Span(_down, p));
                break;
            case Drag.Move:
                Change(() => _sel = KeepInside(new Rectangle(
                    _selAtDown.X + p.X - _down.X, _selAtDown.Y + p.Y - _down.Y, _selAtDown.Width, _selAtDown.Height)));
                break;
            case Drag.Resize:
                Change(() => _sel = Resize(_selAtDown, _handle, p));
                break;
            case Drag.Button:
                SetHotButton(ButtonAt(p) == _pressedButton ? _pressedButton : -1);
                break;
        }
    }

    private void OnMouseUp(Point p)
    {
        if (_drag == Drag.None)
            return;
        Drag drag = _drag;
        _drag = Drag.None; // so the WM_CAPTURECHANGED from ReleaseCapture finds nothing to end
        ReleaseCapture();
        _drag = drag;
        EndDrag(p, pressButtons: true);
    }

    private void EndDrag(Point p, bool pressButtons)
    {
        Drag drag = _drag;
        _drag = Drag.None;
        switch (drag)
        {
            case Drag.Pending:
                // A click without dragging: select the highlighted window (or monitor).
                if (!_selected && !_sel.IsEmpty)
                    Change(() => _selected = true);
                break;
            case Drag.Select:
                if (_sel.Width >= 2 && _sel.Height >= 2)
                    Change(() => _selected = true);
                else
                    UpdateHover(p);
                break;
            case Drag.Move:
            case Drag.Resize:
                Change(() => { }); // bring the toolbar back
                break;
            case Drag.Button:
                int pressed = _pressedButton;
                _pressedButton = -1;
                if (pressButtons && ButtonAt(p) == pressed)
                    Execute(Buttons[pressed].Command);
                break;
        }
    }

    private void OnDoubleClick(Point p)
    {
        // The first click of the pair already selected the window under the cursor.
        if (_selected && _sel.Contains(p) && ButtonAt(p) < 0)
            Execute(Command.Copy);
        else
            OnMouseDown(p);
    }

    private void OnRightClick()
    {
        if (_drag != Drag.None)
            return;
        if (_selected)
        {
            Change(() => _selected = false);
            UpdateHover(ToClient(Cursor.Position));
        }
        else
        {
            Execute(Command.Cancel);
        }
    }

    private void OnKey(Keys key)
    {
        bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;
        switch (key)
        {
            case Keys.Escape:
                Execute(Command.Cancel);
                break;
            case Keys.Enter when _selected:
            case Keys.C when ctrl && _selected:
                Execute(Command.Copy);
                break;
            case Keys.S when ctrl && _selected:
                Execute(Command.Save);
                break;
            case Keys.Left or Keys.Right or Keys.Up or Keys.Down when _selected && _drag == Drag.None:
                int dx = key == Keys.Left ? -1 : key == Keys.Right ? 1 : 0;
                int dy = key == Keys.Up ? -1 : key == Keys.Down ? 1 : 0;
                Change(() => _sel = KeepInside(new Rectangle(_sel.X + dx, _sel.Y + dy, _sel.Width, _sel.Height)));
                break;
        }
    }

    private void Execute(Command command)
    {
        if (_finished)
            return;
        switch (command)
        {
            case Command.Copy:
                using (Bitmap picture = Crop())
                {
                    Finish(); // off the screen first: the clipboard can be slow when another app holds it
                    _copy(picture);
                }
                break;
            case Command.Save:
                bool saved;
                using (Bitmap picture = Crop())
                    saved = _save(this, picture);
                if (saved)
                    Finish();
                break;
            default:
                Finish();
                break;
        }
    }

    private void Finish()
    {
        if (_finished)
            return;
        _finished = true;
        ShowWindow(Handle, 0); // SW_HIDE: gone at once, even before the owner disposes us
        Finished?.Invoke();
    }

    private Bitmap Crop()
    {
        var picture = new Bitmap(_sel.Width, _sel.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using Graphics g = Graphics.FromImage(picture);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(_shot.Image.Bitmap, new Rectangle(Point.Empty, _sel.Size), _sel, GraphicsUnit.Pixel);
        return picture;
    }

    // ---- State helpers ----

    private void UpdateHover(Point p)
    {
        Rectangle target = _windows.FirstOrDefault(r => r.Contains(p));
        if (target.IsEmpty)
            target = _monitors.FirstOrDefault(r => r.Contains(p));
        if (target != _sel)
            Change(() => _sel = target);
    }

    private void SetHotButton(int button)
    {
        if (button == _hotButton)
            return;
        _hotButton = button;
        Invalidate(_toolbar);
    }

    /// <summary>Applies a change to the selection state and repaints what it touched.</summary>
    private void Change(Action change)
    {
        Rectangle before = DecorationBounds();
        change();
        Layout();
        Invalidate(before);
        Invalidate(DecorationBounds());
    }

    private Rectangle Span(Point a, Point b) => Rectangle.Intersect(_client,
        Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X) + 1, Math.Max(a.Y, b.Y) + 1));

    private Rectangle KeepInside(Rectangle r)
    {
        int x = Math.Clamp(r.X, 0, Math.Max(0, _client.Width - r.Width));
        int y = Math.Clamp(r.Y, 0, Math.Max(0, _client.Height - r.Height));
        return new Rectangle(x, y, Math.Min(r.Width, _client.Width), Math.Min(r.Height, _client.Height));
    }

    private Rectangle Resize(Rectangle r, int handle, Point p)
    {
        int left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom;
        if (handle is 0 or 6 or 7) left = p.X;
        if (handle is 2 or 3 or 4) right = p.X + 1;
        if (handle is 0 or 1 or 2) top = p.Y;
        if (handle is 4 or 5 or 6) bottom = p.Y + 1;
        Rectangle resized = Rectangle.FromLTRB(Math.Min(left, right), Math.Min(top, bottom), Math.Max(left, right), Math.Max(top, bottom));
        resized = Rectangle.Intersect(_client, resized);
        return resized.Width >= 1 && resized.Height >= 1 ? resized : r;
    }

    // ---- Layout and hit testing ----

    private int HandleSize => Math.Max(5, (int)Math.Round(7 * _scale));

    private Point[] HandleCenters()
    {
        int l = _sel.Left, t = _sel.Top, r = _sel.Right - 1, b = _sel.Bottom - 1, cx = (l + r) / 2, cy = (t + b) / 2;
        return [new(l, t), new(cx, t), new(r, t), new(r, cy), new(r, b), new(cx, b), new(l, b), new(l, cy)];
    }

    private int HandleAt(Point p)
    {
        if (!_selected)
            return -1;
        int reach = HandleSize + 2;
        Point[] centers = HandleCenters();
        for (int i = 0; i < centers.Length; i++)
        {
            if (Math.Abs(p.X - centers[i].X) <= reach && Math.Abs(p.Y - centers[i].Y) <= reach)
                return i;
        }
        // Grabbing an edge anywhere along it resizes too.
        const int edge = 3;
        bool inX = p.X >= _sel.Left - edge && p.X < _sel.Right + edge;
        bool inY = p.Y >= _sel.Top - edge && p.Y < _sel.Bottom + edge;
        if (inX && Math.Abs(p.Y - _sel.Top) <= edge) return 1;
        if (inX && Math.Abs(p.Y - (_sel.Bottom - 1)) <= edge) return 5;
        if (inY && Math.Abs(p.X - _sel.Left) <= edge) return 7;
        if (inY && Math.Abs(p.X - (_sel.Right - 1)) <= edge) return 3;
        return -1;
    }

    private int ButtonAt(Point p)
    {
        if (!ToolbarVisible || !_toolbar.Contains(p))
            return -1;
        for (int i = 0; i < Buttons.Length; i++)
        {
            if (ButtonRect(i).Contains(p))
                return i;
        }
        return -1;
    }

    private Cursor CursorAt(Point p)
    {
        if (_drag == Drag.Move)
            return Cursors.SizeAll;
        int handle = _drag == Drag.Resize ? _handle : _drag == Drag.None ? HandleAt(p) : -1;
        if (handle >= 0)
            return handle switch { 0 or 4 => Cursors.SizeNWSE, 2 or 6 => Cursors.SizeNESW, 1 or 5 => Cursors.SizeNS, _ => Cursors.SizeWE };
        if (_drag == Drag.None && ButtonAt(p) >= 0)
            return Cursors.Hand;
        if (_drag == Drag.None && _selected && _sel.Contains(p))
            return Cursors.SizeAll;
        return Cursors.Cross;
    }

    private bool ToolbarVisible => _selected && _drag is Drag.None or Drag.Button or Drag.Pending;

    private Rectangle ButtonRect(int index)
    {
        int pad = (int)Math.Round(4 * _scale);
        int width = (_toolbar.Width - pad * 2) / Buttons.Length;
        return new Rectangle(_toolbar.X + pad + index * width, _toolbar.Y + pad, width, _toolbar.Height - pad * 2);
    }

    /// <summary>Positions the size label and the toolbar for the current selection, on the monitor they land on.</summary>
    private void Layout()
    {
        _label = _toolbar = Rectangle.Empty;
        if (_sel.IsEmpty)
            return;

        Rectangle monitor = _monitors.FirstOrDefault(m => m.Contains(new Point(_sel.Right - 1, _sel.Bottom - 1)), _client);
        _scale = DpiScaleAt(new Point(_sel.Right - 1 + _shot.Bounds.X, _sel.Bottom - 1 + _shot.Bounds.Y));
        int gap = (int)Math.Round(6 * _scale);

        Size labelSize;
        using (Font font = LabelFont())
            labelSize = TextRenderer.MeasureText(LabelText, font, Size.Empty, TextFormatFlags.NoPadding);
        labelSize = new Size(labelSize.Width + (int)(10 * _scale), labelSize.Height + (int)(6 * _scale));
        Rectangle labelMonitor = _monitors.FirstOrDefault(m => m.Contains(_sel.Location), _client);
        int labelY = _sel.Top - labelSize.Height - gap / 2;
        if (labelY < labelMonitor.Top)
            labelY = _sel.Top + gap / 2; // no room above: tuck it inside the top-left corner
        _label = new Rectangle(Math.Max(labelMonitor.Left, _sel.Left), labelY, labelSize.Width, labelSize.Height);

        if (!ToolbarVisible)
            return;
        var size = new Size((int)Math.Round(64 * _scale) * Buttons.Length + (int)Math.Round(8 * _scale), (int)Math.Round(40 * _scale));
        int y = _sel.Bottom + gap;
        if (y + size.Height > monitor.Bottom)
            y = _sel.Top - gap - size.Height; // no room below: above the selection
        if (y < monitor.Top)
            y = _sel.Bottom - gap - size.Height; // no room either way: inside, bottom-right
        int x = Math.Clamp(_sel.Right - size.Width, monitor.Left, Math.Max(monitor.Left, monitor.Right - size.Width));
        _toolbar = new Rectangle(new Point(x, y), size);
    }

    private Rectangle DecorationBounds()
    {
        if (_sel.IsEmpty)
            return Rectangle.Empty;
        int reach = HandleSize + (int)Math.Ceiling(2 * _scale) + 2;
        Rectangle bounds = Rectangle.Inflate(_sel, reach, reach);
        if (!_label.IsEmpty)
            bounds = Rectangle.Union(bounds, _label);
        if (!_toolbar.IsEmpty)
            bounds = Rectangle.Union(bounds, Rectangle.Inflate(_toolbar, 2, 2));
        return bounds;
    }

    private string LabelText => $"{_sel.Width} × {_sel.Height}";

    private Font LabelFont() => new("Microsoft YaHei UI", 12f * _scale, GraphicsUnit.Pixel);

    private static float DpiScaleAt(Point screenPoint)
    {
        IntPtr monitor = MonitorFromPoint(new POINT { X = screenPoint.X, Y = screenPoint.Y }, MONITOR_DEFAULTTONEAREST);
        return GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96f : 1f;
    }

    // ---- Painting ----

    private void Invalidate(Rectangle r)
    {
        if (r.IsEmpty || Handle == IntPtr.Zero)
            return;
        var rect = new RECT { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
        InvalidateRect(Handle, ref rect, false);
    }

    private void Paint()
    {
        IntPtr hdc = BeginPaint(Handle, out PAINTSTRUCT paint);
        try
        {
            Rectangle area = Rectangle.Intersect(_client,
                Rectangle.FromLTRB(paint.rcPaint.Left, paint.rcPaint.Top, paint.rcPaint.Right, paint.rcPaint.Bottom));
            if (area.IsEmpty)
                return;
            if (_back is null || _back.Size.Width < area.Width || _back.Size.Height < area.Height)
            {
                _back?.Dispose();
                _back = new DibBitmap(new Size(Math.Max(area.Width, _back?.Size.Width ?? 0), Math.Max(area.Height, _back?.Size.Height ?? 0)));
            }

            // The frozen picture, dimmed everywhere except the highlighted area.
            BitBlt(_back.Dc, 0, 0, area.Width, area.Height, _shot.Image.Dc, area.X, area.Y, SRCCOPY);
            var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = DimAlpha };
            foreach (Rectangle dim in Subtract(area, _sel))
                AlphaBlend(_back.Dc, dim.X - area.X, dim.Y - area.Y, dim.Width, dim.Height, _black.Dc, 0, 0, 1, 1, blend);

            using (Graphics g = Graphics.FromHdc(_back.Dc))
            {
                g.TranslateTransform(-area.X, -area.Y);
                DrawDecorations(g);
            }
            BitBlt(hdc, area.X, area.Y, area.Width, area.Height, _back.Dc, 0, 0, SRCCOPY);
        }
        finally
        {
            EndPaint(Handle, ref paint);
        }
    }

    /// <summary>The parts of <paramref name="area"/> outside <paramref name="hole"/>.</summary>
    private static IEnumerable<Rectangle> Subtract(Rectangle area, Rectangle hole)
    {
        Rectangle inner = Rectangle.Intersect(area, hole);
        if (inner.IsEmpty)
        {
            yield return area;
            yield break;
        }
        if (inner.Top > area.Top) yield return Rectangle.FromLTRB(area.Left, area.Top, area.Right, inner.Top);
        if (inner.Bottom < area.Bottom) yield return Rectangle.FromLTRB(area.Left, inner.Bottom, area.Right, area.Bottom);
        if (inner.Left > area.Left) yield return Rectangle.FromLTRB(area.Left, inner.Top, inner.Left, inner.Bottom);
        if (inner.Right < area.Right) yield return Rectangle.FromLTRB(inner.Right, inner.Top, area.Right, inner.Bottom);
    }

    private void DrawDecorations(Graphics g)
    {
        if (_sel.IsEmpty)
            return;

        // Border just outside the selection, so it never covers selected pixels.
        int border = Math.Max(1, (int)Math.Round(2 * _scale));
        using (var accent = new SolidBrush(Accent))
        {
            Rectangle o = Rectangle.Inflate(_sel, border, border);
            g.FillRectangle(accent, o.Left, o.Top, o.Width, border);
            g.FillRectangle(accent, o.Left, _sel.Bottom, o.Width, border);
            g.FillRectangle(accent, o.Left, _sel.Top, border, _sel.Height);
            g.FillRectangle(accent, _sel.Right, _sel.Top, border, _sel.Height);

            if (_selected)
            {
                int size = HandleSize;
                foreach (Point c in HandleCenters())
                {
                    var square = new Rectangle(c.X - size / 2, c.Y - size / 2, size, size);
                    g.FillRectangle(Brushes.White, Rectangle.Inflate(square, 1, 1));
                    g.FillRectangle(accent, square);
                }
            }
        }

        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (Font font = LabelFont())
        {
            using (GraphicsPath path = RoundedRect(_label, 3 * _scale))
            using (var background = new SolidBrush(Color.FromArgb(215, 30, 30, 30)))
                g.FillPath(background, path);
            TextRenderer.DrawText(g, LabelText, font, _label, Color.White,
                TextCentered);
        }

        if (!ToolbarVisible || _toolbar.IsEmpty)
            return;
        using (GraphicsPath path = RoundedRect(_toolbar, 4 * _scale))
        using (var border2 = new Pen(Color.FromArgb(205, 208, 214), 1f))
        {
            g.FillPath(Brushes.White, path);
            g.DrawPath(border2, path);
        }
        using var buttonFont = new Font("Microsoft YaHei UI", 13f * _scale, GraphicsUnit.Pixel);
        using var buttonBold = new Font("Microsoft YaHei UI", 13f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var hot = new SolidBrush(Color.FromArgb(232, 240, 254));
        for (int i = 0; i < Buttons.Length; i++)
        {
            Rectangle r = ButtonRect(i);
            if (i == _hotButton)
            {
                using GraphicsPath hotPath = RoundedRect(r, 3 * _scale);
                g.FillPath(hot, hotPath);
            }
            bool primary = Buttons[i].Command == Command.Copy;
            TextRenderer.DrawText(g, Buttons[i].Text, primary ? buttonBold : buttonFont, r,
                primary ? Accent : Color.FromArgb(40, 40, 40),
                TextCentered);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Max(1f, radius * 2);
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d - 1, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d - 1, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private Rectangle ToClient(Rectangle screen) => new(screen.X - _shot.Bounds.X, screen.Y - _shot.Bounds.Y, screen.Width, screen.Height);

    private Point ToClient(Point screen) => new(screen.X - _shot.Bounds.X, screen.Y - _shot.Bounds.Y);

    private static Point PointFrom(IntPtr lParam)
    {
        long value = lParam.ToInt64();
        return new Point((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF));
    }
}
