using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// The screenshot UI: one window over the whole virtual screen showing the frozen snapshot. Hover
/// highlights the window under the cursor and a click selects it; dragging selects an area. The
/// selection can then be moved, resized, marked up (box, arrow, pen, text, mosaic), copied
/// (完成 / Enter / double-click / Ctrl+C) or saved (保存 / Ctrl+S). Esc leaves.
/// </summary>
/// <remarks>
/// While protection is on the window carries the same capture mark as the overlays, so recorders
/// see black instead of the frozen picture. Everything is in physical pixels; window coordinates
/// are screen coordinates minus the snapshot origin.
/// </remarks>
internal sealed class SnipWindow : NativeWindow, IDisposable, IMessageFilter
{
    private enum Drag { None, Pending, Select, Move, Resize, Button, Draw }

    private enum Command { Cancel, Save, Copy }

    private enum ItemKind { Tool, Undo, Cancel, Save, Copy, Size, Color, Separator }

    private readonly record struct Item(ItemKind Kind, int Value, Rectangle Bounds);

    private static readonly Color Accent = Color.FromArgb(38, 132, 255);
    private static readonly Color IconColor = Color.FromArgb(55, 55, 55);
    private static readonly Color DisabledColor = Color.FromArgb(190, 190, 190);
    private static readonly Color HotBackground = Color.FromArgb(232, 240, 254);
    private static readonly Color ActiveBackground = Color.FromArgb(214, 230, 255);
    private static readonly Color[] Palette =
    [
        Color.FromArgb(245, 63, 63), Color.FromArgb(255, 193, 7), Color.FromArgb(7, 193, 96),
        Color.FromArgb(38, 132, 255), Color.FromArgb(30, 30, 30), Color.White,
    ];

    // Base sizes at 100% scaling, small / medium / large.
    private static readonly Dictionary<MarkTool, float[]> SizeSteps = new()
    {
        [MarkTool.Rectangle] = [2, 4, 6],
        [MarkTool.Arrow] = [2, 4, 6],
        [MarkTool.Pen] = [2, 4, 6],
        [MarkTool.Text] = [16, 22, 30],
        [MarkTool.Mosaic] = [16, 28, 44],
    };

    // Last choices, kept for the rest of this run.
    private static readonly Dictionary<MarkTool, int> SizeChoice = new()
    {
        [MarkTool.Rectangle] = 0, [MarkTool.Arrow] = 0, [MarkTool.Pen] = 1, [MarkTool.Text] = 1, [MarkTool.Mosaic] = 1,
    };

    private static readonly Dictionary<MarkTool, int> ColorChoice = new()
    {
        [MarkTool.Rectangle] = 0, [MarkTool.Arrow] = 0, [MarkTool.Pen] = 0, [MarkTool.Text] = 0, [MarkTool.Mosaic] = 0,
    };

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
    private readonly MarkPainter _painter;
    private readonly List<Mark> _marks = [];
    private readonly List<Item> _items = [];
    private DibBitmap? _back;
    private IntPtr _imeContext;

    private Rectangle _sel;          // highlighted area: hovered window, area being dragged, or the selection
    private bool _selected;          // _sel is a fixed selection (handles and toolbar shown)
    private Drag _drag;
    private Point _down;
    private Rectangle _selAtDown;
    private int _handle;             // 0..7 clockwise from top-left, while resizing
    private int _hotItem = -1, _pressedItem = -1;
    private float _scale = 1f;
    private Rectangle _label, _toolbar, _options;
    private MarkTool _tool;
    private Mark? _drawing;          // box, arrow, pen or mosaic stroke being dragged
    private Mark? _editing;          // text being typed
    private bool _finished;

    /// <param name="save">Shows a save dialog owned by the given window; true if the picture was saved.</param>
    public SnipWindow(ScreenSnapshot shot, Func<IWin32Window, Bitmap, bool> save, Action<Bitmap> copy)
    {
        _shot = shot;
        _save = save;
        _copy = copy;
        _painter = new MarkPainter(shot.Image);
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
        // No input method until a text mark is being typed: otherwise a Chinese IME would swallow
        // the keys (Esc, Enter) and pop up its composition window.
        _imeContext = ImmAssociateContext(Handle, IntPtr.Zero);
        Application.AddMessageFilter(this);

        UpdateHover(ToClient(Cursor.Position));
        ShowWindow(Handle, SW_SHOW);
        Activate();
    }

    public void Dispose()
    {
        Application.RemoveMessageFilter(this);
        if (Handle != IntPtr.Zero)
        {
            ImmAssociateContext(Handle, _imeContext);
            DestroyHandle();
        }
        _painter.Dispose();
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

    /// <summary>
    /// Translates and dispatches this window's keyboard messages itself. Left to the WinForms message
    /// loop they go through IsDialogMessage (this is not a WinForms control), which never turns them
    /// into WM_CHAR or IME composition, so nothing could be typed into a text mark.
    /// </summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.HWnd != Handle || Handle == IntPtr.Zero || m.Msg < WM_KEYFIRST || m.Msg > WM_KEYLAST)
            return false;
        var msg = new MSG { hwnd = m.HWnd, message = (uint)m.Msg, wParam = m.WParam, lParam = m.LParam };
        TranslateMessage(ref msg);
        DispatchMessageW(ref msg);
        return true;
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
                // Fallback only: PreFilterMessage keeps this window's keys away from the IsDialogMessage
                // that WinForms runs for non-control windows, which would swallow Esc / Enter as dialog commands.
                m.Result = DLGC_WANTALLKEYS | DLGC_WANTCHARS;
                return;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                OnKey((Keys)(int)m.WParam);
                return;
            case WM_CHAR:
                OnChar((char)(int)m.WParam);
                return;
        }
        base.WndProc(ref m);
    }

    // ---- Input ----

    private void OnMouseDown(Point p)
    {
        if (_finished)
            return;
        _down = p;
        int item = ItemAt(p);
        if (item >= 0)
        {
            Capture(Drag.Button);
            _pressedItem = item;
            return;
        }
        if (_selected)
        {
            int handle = HandleAt(p);
            if (handle >= 0)
            {
                CommitText();
                Capture(Drag.Resize);
                _handle = handle;
                _selAtDown = _sel;
                return;
            }
            if (_tool != MarkTool.None)
            {
                if (_sel.Contains(p))
                    StartMark(p);
                return; // outside the selection a drawing tool does nothing
            }
            if (_sel.Contains(p))
            {
                Capture(Drag.Move);
                _selAtDown = _sel;
                Change(() => { }); // hide the toolbar while moving
                return;
            }
            if (_marks.Count > 0)
                return; // keep the marked-up selection; a right-click starts over
        }
        Capture(Drag.Pending); // becomes a new selection once the mouse really moves
    }

    private void Capture(Drag drag)
    {
        SetCapture(Handle);
        _drag = drag;
    }

    private void OnMouseMove(Point p)
    {
        switch (_drag)
        {
            case Drag.None:
                if (_selected)
                    SetHotItem(ItemAt(p));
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
                SetHotItem(ItemAt(p) == _pressedItem ? _pressedItem : -1);
                break;
            case Drag.Draw:
                ContinueMark(p);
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
                int pressed = _pressedItem;
                _pressedItem = -1;
                if (pressButtons && ItemAt(p) == pressed)
                    Press(_items[pressed]);
                break;
            case Drag.Draw:
                FinishMark();
                break;
        }
    }

    private void OnDoubleClick(Point p)
    {
        // The first click of the pair already selected the window under the cursor.
        if (_tool == MarkTool.None && _selected && _sel.Contains(p) && ItemAt(p) < 0 && HandleAt(p) < 0)
            Execute(Command.Copy);
        else
            OnMouseDown(p);
    }

    private void OnRightClick()
    {
        if (_drag != Drag.None)
            return;
        if (_editing is not null)
        {
            CommitText();
        }
        else if (_tool != MarkTool.None)
        {
            Change(() => _tool = MarkTool.None);
        }
        else if (_selected)
        {
            // Start over: no selection, no marks.
            Change(() =>
            {
                _selected = false;
                _marks.Clear();
            });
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
        if (_editing is not null)
        {
            // Typing goes through WM_CHAR; only these keys mean something else while typing.
            switch (key)
            {
                case Keys.Escape:
                    CommitText();
                    break;
                case Keys.Z when ctrl:
                    CancelText();
                    break;
                case Keys.C when ctrl:
                    Execute(Command.Copy);
                    break;
                case Keys.S when ctrl:
                    Execute(Command.Save);
                    break;
            }
            return;
        }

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
            case Keys.Z when ctrl:
                Undo();
                break;
            case Keys.Left or Keys.Right or Keys.Up or Keys.Down when _selected && _drag == Drag.None:
                int dx = key == Keys.Left ? -1 : key == Keys.Right ? 1 : 0;
                int dy = key == Keys.Up ? -1 : key == Keys.Down ? 1 : 0;
                Change(() => _sel = KeepInside(new Rectangle(_sel.X + dx, _sel.Y + dy, _sel.Width, _sel.Height)));
                break;
        }
    }

    private void OnChar(char c)
    {
        if (_editing is null)
            return;
        Rectangle before = _painter.Bounds(_editing);
        string text = _editing.Text;
        if (c == '\b')
        {
            if (text.Length == 0)
                return;
            int cut = text.Length >= 2 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]) ? 2 : 1;
            _editing.Text = text[..^cut];
        }
        else if (c == '\r')
        {
            _editing.Text = text + "\n";
        }
        else if (c >= ' ')
        {
            _editing.Text = text + c;
        }
        else
        {
            return; // Ctrl+letter and other control characters
        }
        Invalidate(Rectangle.Union(before, _painter.Bounds(_editing)));
        PlaceImeWindow();
    }

    /// <summary>A toolbar or options-bar button was clicked.</summary>
    private void Press(Item item)
    {
        if (!IsEnabled(item))
            return;
        switch (item.Kind)
        {
            case ItemKind.Tool:
                CommitText();
                var tool = (MarkTool)item.Value;
                Change(() => _tool = _tool == tool ? MarkTool.None : tool);
                break;
            case ItemKind.Undo:
                Undo();
                break;
            case ItemKind.Size:
                SizeChoice[_tool] = item.Value;
                RestyleEditingText();
                Change(() => { });
                break;
            case ItemKind.Color:
                ColorChoice[_tool] = item.Value;
                RestyleEditingText();
                Change(() => { });
                break;
            case ItemKind.Cancel:
                Execute(Command.Cancel);
                break;
            case ItemKind.Save:
                Execute(Command.Save);
                break;
            case ItemKind.Copy:
                Execute(Command.Copy);
                break;
        }
    }

    private void Execute(Command command)
    {
        if (_finished)
            return;
        CommitText();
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

    /// <summary>The selected area with its marks, as the user sees it.</summary>
    private Bitmap Crop()
    {
        var picture = new Bitmap(_sel.Width, _sel.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using Graphics g = Graphics.FromImage(picture);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(_shot.Image.Bitmap, new Rectangle(Point.Empty, _sel.Size), _sel, GraphicsUnit.Pixel);
        g.CompositingMode = CompositingMode.SourceOver;
        g.TranslateTransform(-_sel.X, -_sel.Y);
        foreach (Mark mark in _marks)
            _painter.Draw(g, mark);
        return picture;
    }

    // ---- Marks ----

    private Color CurrentColor => Palette[ColorChoice[_tool]];

    private float CurrentSize => SizeSteps[_tool][SizeChoice[_tool]] * _scale;

    private void StartMark(Point p)
    {
        if (_tool == MarkTool.Text)
        {
            if (_editing is not null && _painter.Bounds(_editing).Contains(p))
                return; // a click on the text being typed keeps typing
            CommitText();
            float size = CurrentSize;
            var origin = new Point(p.X, p.Y - (int)Math.Round(_painter.LineHeight(size) / 2));
            _editing = new Mark(MarkTool.Text, CurrentColor, size, origin);
            ImmAssociateContext(Handle, _imeContext);
            PlaceImeWindow();
            Invalidate(_painter.Bounds(_editing));
            Change(() => { }); // undo becomes available
            return;
        }

        if (_tool == MarkTool.Mosaic)
            _painter.PreparePixelation();
        Capture(Drag.Draw);
        _drawing = new Mark(_tool, CurrentColor, CurrentSize, p);
        Invalidate(_painter.Bounds(_drawing));
    }

    private void ContinueMark(Point p)
    {
        if (_drawing is null)
            return;
        var q = new Point(Math.Clamp(p.X, _sel.Left, _sel.Right - 1), Math.Clamp(p.Y, _sel.Top, _sel.Bottom - 1));
        if (_drawing.Tool is MarkTool.Mosaic or MarkTool.Pen)
        {
            Point last = _drawing.Points[^1];
            if (Math.Abs(q.X - last.X) + Math.Abs(q.Y - last.Y) < 2)
                return;
            _drawing.Points.Add(q);
            Invalidate(_drawing.Tool == MarkTool.Pen
                ? MarkPainter.PenBounds([last, q], _drawing.Size)
                : MarkPainter.MosaicBounds([last, q], _drawing.Size));
            return;
        }
        Rectangle before = _painter.Bounds(_drawing);
        _drawing.Points[1] = q;
        Invalidate(Rectangle.Union(before, _painter.Bounds(_drawing)));
    }

    private void FinishMark()
    {
        Mark? mark = _drawing;
        _drawing = null;
        if (mark is null)
            return;
        bool drawn = mark.Tool is MarkTool.Mosaic or MarkTool.Pen
            || Math.Abs(mark.Points[1].X - mark.Points[0].X) + Math.Abs(mark.Points[1].Y - mark.Points[0].Y) >= 3;
        if (drawn)
            _marks.Add(mark);
        Invalidate(_painter.Bounds(mark));
        Change(() => { }); // undo state
    }

    /// <summary>Keeps the text being typed, unless it is empty.</summary>
    private void CommitText()
    {
        Mark? text = _editing;
        if (text is null)
            return;
        _editing = null;
        ImmAssociateContext(Handle, IntPtr.Zero);
        if (text.Text.Trim().Length > 0)
            _marks.Add(text);
        Invalidate(_painter.Bounds(text)); // drop the caret and the dashed box
        Change(() => { });
    }

    private void CancelText()
    {
        Mark? text = _editing;
        if (text is null)
            return;
        _editing = null;
        ImmAssociateContext(Handle, IntPtr.Zero);
        Invalidate(_painter.Bounds(text));
        Change(() => { });
    }

    private void Undo()
    {
        if (_editing is not null)
        {
            CancelText();
            return;
        }
        if (_marks.Count == 0)
            return;
        Mark last = _marks[^1];
        _marks.RemoveAt(_marks.Count - 1);
        Invalidate(_painter.Bounds(last));
        Change(() => { });
    }

    /// <summary>A size or colour picked while typing applies to the text being typed.</summary>
    private void RestyleEditingText()
    {
        if (_editing is null || _tool != MarkTool.Text)
            return;
        Rectangle before = _painter.Bounds(_editing);
        _editing.Color = CurrentColor;
        _editing.Size = CurrentSize;
        Invalidate(Rectangle.Union(before, _painter.Bounds(_editing)));
        PlaceImeWindow();
    }

    /// <summary>Puts the IME's composition and candidate windows at the caret.</summary>
    private void PlaceImeWindow()
    {
        if (_editing is null)
            return;
        Point caret = _painter.Caret(_editing, out int height);
        IntPtr himc = ImmGetContext(Handle);
        if (himc == IntPtr.Zero)
            return;
        var composition = new COMPOSITIONFORM { dwStyle = CFS_POINT, ptCurrentPos = new POINT { X = caret.X, Y = caret.Y } };
        ImmSetCompositionWindow(himc, ref composition);
        var candidate = new CANDIDATEFORM { dwStyle = CFS_CANDIDATEPOS, ptCurrentPos = new POINT { X = caret.X, Y = caret.Y + height } };
        ImmSetCandidateWindow(himc, ref candidate);
        ImmReleaseContext(Handle, himc);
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

    private void SetHotItem(int item)
    {
        if (item == _hotItem)
            return;
        _hotItem = item;
        Invalidate(Rectangle.Union(_toolbar, _options));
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

    private int Px(float logical) => (int)Math.Round(logical * _scale);

    private int HandleSize => Math.Max(5, Px(7));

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

    private int ItemAt(Point p)
    {
        if (!ToolbarVisible || !(_toolbar.Contains(p) || _options.Contains(p)))
            return -1;
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i].Kind != ItemKind.Separator && _items[i].Bounds.Contains(p))
                return i;
        }
        return -1;
    }

    private bool IsEnabled(Item item) => item.Kind != ItemKind.Undo || _marks.Count > 0 || _editing is not null;

    private Cursor CursorAt(Point p)
    {
        if (_drag == Drag.Move)
            return Cursors.SizeAll;
        if (_drag == Drag.Draw)
            return Cursors.Cross;
        int handle = _drag == Drag.Resize ? _handle : _drag == Drag.None ? HandleAt(p) : -1;
        if (handle >= 0)
            return handle switch { 0 or 4 => Cursors.SizeNWSE, 2 or 6 => Cursors.SizeNESW, 1 or 5 => Cursors.SizeNS, _ => Cursors.SizeWE };
        if (_drag == Drag.None && ItemAt(p) >= 0)
            return Cursors.Hand;
        if (_selected && _sel.Contains(p) && _tool != MarkTool.None)
            return _tool == MarkTool.Text ? Cursors.IBeam : Cursors.Cross;
        if (_drag == Drag.None && _selected && _sel.Contains(p))
            return Cursors.SizeAll;
        return Cursors.Cross;
    }

    private bool ToolbarVisible => _selected && _drag is Drag.None or Drag.Button or Drag.Pending or Drag.Draw;

    /// <summary>Positions the size label, the toolbar and the tool options for the current selection.</summary>
    private void Layout()
    {
        _label = _toolbar = _options = Rectangle.Empty;
        _items.Clear();
        _hotItem = -1;
        if (_sel.IsEmpty)
            return;

        Rectangle monitor = _monitors.FirstOrDefault(m => m.Contains(new Point(_sel.Right - 1, _sel.Bottom - 1)), _client);
        _scale = DpiScaleAt(new Point(_sel.Right - 1 + _shot.Bounds.X, _sel.Bottom - 1 + _shot.Bounds.Y));
        int gap = Px(6);

        Size labelSize;
        using (Font font = UiFont(12f))
            labelSize = TextRenderer.MeasureText(LabelText, font, Size.Empty, TextFormatFlags.NoPadding);
        labelSize = new Size(labelSize.Width + Px(10), labelSize.Height + Px(6));
        Rectangle labelMonitor = _monitors.FirstOrDefault(m => m.Contains(_sel.Location), _client);
        int labelY = _sel.Top - labelSize.Height - gap / 2;
        if (labelY < labelMonitor.Top)
            labelY = _sel.Top + gap / 2; // no room above: tuck it inside the top-left corner
        _label = new Rectangle(Math.Max(labelMonitor.Left, _sel.Left), labelY, labelSize.Width, labelSize.Height);

        if (!ToolbarVisible)
            return;

        // Toolbar: tools | undo | 取消 保存 完成
        var spec = new List<(ItemKind Kind, int Value, int Width)>
        {
            (ItemKind.Tool, (int)MarkTool.Rectangle, Px(36)),
            (ItemKind.Tool, (int)MarkTool.Arrow, Px(36)),
            (ItemKind.Tool, (int)MarkTool.Pen, Px(36)),
            (ItemKind.Tool, (int)MarkTool.Text, Px(36)),
            (ItemKind.Tool, (int)MarkTool.Mosaic, Px(36)),
            (ItemKind.Separator, 0, Px(9)),
            (ItemKind.Undo, 0, Px(36)),
            (ItemKind.Separator, 0, Px(9)),
            (ItemKind.Cancel, 0, Px(54)),
            (ItemKind.Save, 0, Px(54)),
            (ItemKind.Copy, 0, Px(54)),
        };
        int pad = Px(4), height = Px(40);
        var size = new Size(spec.Sum(s => s.Width) + pad * 2, height);
        int y = _sel.Bottom + gap;
        bool below = y + size.Height <= monitor.Bottom;
        if (!below)
            y = _sel.Top - gap - size.Height; // no room below: above the selection
        if (y < monitor.Top)
            y = _sel.Bottom - gap - size.Height; // no room either way: inside, bottom-right
        int x = Math.Clamp(_sel.Right - size.Width, monitor.Left, Math.Max(monitor.Left, monitor.Right - size.Width));
        _toolbar = new Rectangle(new Point(x, y), size);
        AddItems(spec, _toolbar, pad);

        if (_tool == MarkTool.None)
            return;

        // Options for the current tool: three sizes, then colours (mosaic has none).
        var options = new List<(ItemKind Kind, int Value, int Width)>
        {
            (ItemKind.Size, 0, Px(30)), (ItemKind.Size, 1, Px(30)), (ItemKind.Size, 2, Px(30)),
        };
        if (_tool != MarkTool.Mosaic)
        {
            options.Add((ItemKind.Separator, 0, Px(9)));
            for (int i = 0; i < Palette.Length; i++)
                options.Add((ItemKind.Color, i, Px(26)));
        }
        var optionsSize = new Size(options.Sum(s => s.Width) + pad * 2, Px(36));
        int oy = below ? _toolbar.Bottom + Px(4) : _toolbar.Top - Px(4) - optionsSize.Height;
        if (oy + optionsSize.Height > monitor.Bottom || oy < monitor.Top)
            oy = _toolbar.Top - Px(4) - optionsSize.Height;
        int ox = Math.Clamp(_toolbar.Left, monitor.Left, Math.Max(monitor.Left, monitor.Right - optionsSize.Width));
        _options = new Rectangle(new Point(ox, oy), optionsSize);
        AddItems(options, _options, pad);
    }

    private void AddItems(List<(ItemKind Kind, int Value, int Width)> spec, Rectangle bar, int pad)
    {
        int x = bar.Left + pad;
        foreach (var (kind, value, width) in spec)
        {
            _items.Add(new Item(kind, value, new Rectangle(x, bar.Top + pad, width, bar.Height - pad * 2)));
            x += width;
        }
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
        if (!_options.IsEmpty)
            bounds = Rectangle.Union(bounds, Rectangle.Inflate(_options, 2, 2));
        return bounds;
    }

    private string LabelText => $"{_sel.Width} × {_sel.Height}";

    private Font UiFont(float logicalPixels, FontStyle style = FontStyle.Regular) =>
        new("Microsoft YaHei UI", logicalPixels * _scale, style, GraphicsUnit.Pixel);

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
                DrawMarks(g);
                DrawDecorations(g);
            }
            BitBlt(hdc, area.X, area.Y, area.Width, area.Height, _back.Dc, 0, 0, SRCCOPY);
        }
        finally
        {
            EndPaint(Handle, ref paint);
        }
    }

    private void DrawMarks(Graphics g)
    {
        if (_marks.Count == 0 && _drawing is null && _editing is null)
            return;
        GraphicsState state = g.Save();
        g.SetClip(_sel);
        foreach (Mark mark in _marks)
            _painter.Draw(g, mark);
        if (_drawing is not null)
            _painter.Draw(g, _drawing);
        if (_editing is not null)
        {
            _painter.Draw(g, _editing);
            // Dashed box and caret while typing (not part of the picture).
            Rectangle box = _painter.Bounds(_editing);
            using var dash = new Pen(Color.FromArgb(160, 160, 160), 1f) { DashStyle = DashStyle.Dash };
            g.SmoothingMode = SmoothingMode.None;
            g.DrawRectangle(dash, box.X, box.Y, box.Width - 1, box.Height - 1);
            Point caret = _painter.Caret(_editing, out int height);
            using var caretPen = new Pen(_editing.Color, Math.Max(1f, _scale * 1.5f));
            g.DrawLine(caretPen, caret.X + 1, caret.Y, caret.X + 1, caret.Y + height);
        }
        g.Restore(state);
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
        g.SmoothingMode = SmoothingMode.None;
        int border = Math.Max(1, Px(2));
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
        using (Font font = UiFont(12f))
        {
            using (GraphicsPath path = RoundedRect(_label, 3 * _scale))
            using (var background = new SolidBrush(Color.FromArgb(215, 30, 30, 30)))
                g.FillPath(background, path);
            TextRenderer.DrawText(g, LabelText, font, _label, Color.White, TextCentered);
        }

        if (!ToolbarVisible || _toolbar.IsEmpty)
            return;
        DrawBar(g, _toolbar);
        if (!_options.IsEmpty)
            DrawBar(g, _options);

        using Font buttonFont = UiFont(13f);
        using Font buttonBold = UiFont(13f, FontStyle.Bold);
        for (int i = 0; i < _items.Count; i++)
        {
            Item item = _items[i];
            Rectangle r = item.Bounds;
            bool enabled = IsEnabled(item);
            bool active = item.Kind == ItemKind.Tool && item.Value == (int)_tool;
            if (item.Kind == ItemKind.Separator)
            {
                using var line = new Pen(Color.FromArgb(220, 222, 226), 1f);
                int cx = r.Left + r.Width / 2;
                g.DrawLine(line, cx, r.Top + Px(5), cx, r.Bottom - Px(5));
                continue;
            }
            if (active || (i == _hotItem && enabled))
            {
                using GraphicsPath hotPath = RoundedRect(r, 3 * _scale);
                using var hot = new SolidBrush(active ? ActiveBackground : HotBackground);
                g.FillPath(hot, hotPath);
            }
            Color ink = !enabled ? DisabledColor : active ? Accent : IconColor;
            switch (item.Kind)
            {
                case ItemKind.Tool:
                    DrawToolIcon(g, (MarkTool)item.Value, r, ink);
                    break;
                case ItemKind.Undo:
                    DrawUndoIcon(g, r, ink);
                    break;
                case ItemKind.Cancel:
                    TextRenderer.DrawText(g, "取消", buttonFont, r, IconColor, TextCentered);
                    break;
                case ItemKind.Save:
                    TextRenderer.DrawText(g, "保存", buttonFont, r, IconColor, TextCentered);
                    break;
                case ItemKind.Copy:
                    TextRenderer.DrawText(g, "完成", buttonBold, r, Accent, TextCentered);
                    break;
                case ItemKind.Size:
                {
                    float diameter = (4 + 3 * item.Value) * _scale;
                    bool chosen = SizeChoice[_tool] == item.Value;
                    using var dot = new SolidBrush(chosen ? Accent : Color.FromArgb(140, 140, 140));
                    g.FillEllipse(dot, r.Left + (r.Width - diameter) / 2, r.Top + (r.Height - diameter) / 2, diameter, diameter);
                    break;
                }
                case ItemKind.Color:
                {
                    float side = 16 * _scale;
                    var swatch = new RectangleF(r.Left + (r.Width - side) / 2, r.Top + (r.Height - side) / 2, side, side);
                    using var fill = new SolidBrush(Palette[item.Value]);
                    using var edge = new Pen(Color.FromArgb(200, 200, 200), 1f);
                    g.FillRectangle(fill, swatch);
                    g.DrawRectangle(edge, swatch.X, swatch.Y, swatch.Width, swatch.Height);
                    if (ColorChoice[_tool] == item.Value)
                    {
                        using var ring = new Pen(Accent, Math.Max(1.5f, 2 * _scale));
                        float inset = 3 * _scale;
                        g.DrawRectangle(ring, swatch.X - inset, swatch.Y - inset, swatch.Width + inset * 2, swatch.Height + inset * 2);
                    }
                    break;
                }
            }
        }
    }

    private void DrawBar(Graphics g, Rectangle bar)
    {
        using GraphicsPath path = RoundedRect(bar, 4 * _scale);
        using var edge = new Pen(Color.FromArgb(205, 208, 214), 1f);
        g.FillPath(Brushes.White, path);
        g.DrawPath(edge, path);
    }

    /// <summary>Simple line icons, drawn in a square centred in the button.</summary>
    private void DrawToolIcon(Graphics g, MarkTool tool, Rectangle r, Color ink)
    {
        float s = 18 * _scale;
        float x = r.Left + (r.Width - s) / 2, y = r.Top + (r.Height - s) / 2;
        using var pen = new Pen(ink, Math.Max(1.2f, 1.6f * _scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        switch (tool)
        {
            case MarkTool.Rectangle:
                g.DrawRectangle(pen, x + s * 0.08f, y + s * 0.18f, s * 0.84f, s * 0.64f);
                break;
            case MarkTool.Arrow:
                g.DrawLine(pen, x + s * 0.15f, y + s * 0.85f, x + s * 0.85f, y + s * 0.15f);
                g.DrawLine(pen, x + s * 0.85f, y + s * 0.15f, x + s * 0.45f, y + s * 0.15f);
                g.DrawLine(pen, x + s * 0.85f, y + s * 0.15f, x + s * 0.85f, y + s * 0.55f);
                break;
            case MarkTool.Pen:
                // A freehand squiggle.
                g.DrawBezier(pen, x + s * 0.08f, y + s * 0.7f, x + s * 0.3f, y - s * 0.05f,
                    x + s * 0.65f, y + s * 1.05f, x + s * 0.92f, y + s * 0.3f);
                break;
            case MarkTool.Text:
                g.DrawLine(pen, x + s * 0.15f, y + s * 0.15f, x + s * 0.85f, y + s * 0.15f);
                g.DrawLine(pen, x + s * 0.5f, y + s * 0.15f, x + s * 0.5f, y + s * 0.88f);
                break;
            case MarkTool.Mosaic:
                using (var fill = new SolidBrush(ink))
                {
                    float cell = s / 3;
                    for (int row = 0; row < 3; row++)
                        for (int col = 0; col < 3; col++)
                            if ((row + col) % 2 == 0)
                                g.FillRectangle(fill, x + col * cell, y + row * cell, cell, cell);
                }
                g.DrawRectangle(pen, x, y, s, s);
                break;
        }
    }

    private void DrawUndoIcon(Graphics g, Rectangle r, Color ink)
    {
        float s = 18 * _scale;
        float x = r.Left + (r.Width - s) / 2, y = r.Top + (r.Height - s) / 2;
        using var pen = new Pen(ink, Math.Max(1.2f, 1.6f * _scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        // An arc over the top from left to lower right, with the arrowhead on its left end.
        var arc = new RectangleF(x + s * 0.12f, y + s * 0.2f, s * 0.76f, s * 0.62f);
        g.DrawArc(pen, arc, 180, 220);
        float ax = arc.Left, ay = arc.Top + arc.Height / 2, a = s * 0.22f;
        g.DrawLine(pen, ax, ay, ax - a * 0.7f, ay - a);
        g.DrawLine(pen, ax, ay, ax + a, ay - a * 0.6f);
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
