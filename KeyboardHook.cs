using System.Runtime.InteropServices;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// Watches one key combination with a low-level keyboard hook rather than RegisterHotKey, so it
/// also works when another program owns the combination (WeCom registers Alt+Shift+A for its own
/// screenshot). While <see cref="Active"/>, the combination is swallowed and <see cref="Pressed"/>
/// is raised on the UI thread; otherwise the keys pass through untouched.
/// </summary>
/// <remarks>
/// The hook lives on its own thread: Windows routes every keystroke on the machine through it, and
/// a UI thread busy painting or capturing would make all typing lag (or get the hook dropped).
/// </remarks>
internal sealed class KeyboardHook : IDisposable
{
    // An unassigned virtual key. Tapped right after a swallowed combination, it keeps the
    // remaining Alt / Win / Shift releases from counting as a bare tap: a lone Alt tap opens the
    // focused app's menu bar, Win opens Start, Alt+Shift switches input language.
    private const byte MaskKey = 0xE8;

    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    private readonly SynchronizationContext _ui;
    private readonly LowLevelKeyboardProc _callback; // field keeps the delegate alive while hooked
    private readonly Thread _thread;
    private uint _threadId;
    private volatile uint _modifiers;
    private volatile int _key;
    private volatile bool _active;
    private bool _swallowing; // hook thread only: the key went down as our combination, swallow until it is released

    public KeyboardHook(SynchronizationContext ui, KeyCombo combo)
    {
        _ui = ui;
        Combo = combo;
        _callback = OnKey;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "ScreenCheat keyboard hook" };
        _thread.Start();
        ready.Wait();
    }

    /// <summary>Raised on the UI thread when the combination is pressed while active.</summary>
    public event Action? Pressed;

    /// <summary>False if Windows refused the hook; the combination then never fires.</summary>
    public bool Installed { get; private set; }

    public KeyCombo Combo
    {
        get => new(_modifiers, (Keys)_key);
        set
        {
            _modifiers = value.Modifiers;
            _key = (int)value.Key;
        }
    }

    /// <summary>Swallow the combination and raise <see cref="Pressed"/>; when false the keys reach other programs.</summary>
    public bool Active
    {
        get => _active;
        set => _active = value;
    }

    public void Dispose()
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(2000);
    }

    private void Run(ManualResetEventSlim ready)
    {
        _threadId = GetCurrentThreadId();
        PeekMessageW(out _, IntPtr.Zero, 0, 0, 0); // create the queue so Dispose can post WM_QUIT
        IntPtr hook = SetWindowsHookExW(WH_KEYBOARD_LL, _callback, GetModuleHandleW(null), 0);
        Installed = hook != IntPtr.Zero;
        ready.Set();
        if (hook == IntPtr.Zero)
            return;
        try
        {
            // Low-level hooks are called through this thread's message loop.
            while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0)
            {
            }
        }
        finally
        {
            UnhookWindowsHookEx(hook);
        }
    }

    private IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int message = (int)wParam;
            if (info.vkCode == (uint)_key && info.vkCode != MaskKey)
            {
                bool down = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                if (down && _swallowing)
                    return 1; // auto-repeat while held
                if (down && _active && ModifiersHeld() == _modifiers)
                {
                    _swallowing = true;
                    if (_modifiers != 0)
                    {
                        keybd_event(MaskKey, 0, 0, UIntPtr.Zero);
                        keybd_event(MaskKey, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                    }
                    _ui.Post(_ => Pressed?.Invoke(), null);
                    return 1;
                }
                if (!down && _swallowing)
                {
                    _swallowing = false;
                    return 1;
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private static uint ModifiersHeld()
    {
        uint held = 0;
        if (IsDown(VK_CONTROL)) held |= MOD_CONTROL;
        if (IsDown(VK_MENU)) held |= MOD_ALT;
        if (IsDown(VK_SHIFT)) held |= MOD_SHIFT;
        if (IsDown(VK_LWIN) || IsDown(VK_RWIN)) held |= MOD_WIN;
        return held;
    }

    private static bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}
