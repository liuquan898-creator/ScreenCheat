using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ScreenCheat;

/// <summary>The tray icon, its menu, the global hotkeys, the on/off state and the screenshot tool.</summary>
internal sealed partial class TrayApp : ApplicationContext
{
    private const string AppName = "ScreenCheat";

    private readonly Settings _settings = Settings.Load();
    private readonly bool _useAffinity;
    private readonly OverlayManager _overlays = new();
    private readonly HotkeyWindow _hotkeyWindow = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly Icon _iconOff = TrayIcons.Create(active: false);
    private readonly Icon _iconOn = TrayIcons.Create(active: true);
    private readonly NotifyIcon _tray;
    private readonly SynchronizationContext _ui;
    private readonly KeyboardHook _snipHook;
    private KeyCombo _hotkey;
    private KeyCombo _snipHotkey;
    private bool _hotkeyRegistered;
    private bool _hotkeyDialogOpen;
    private PetWindow? _pet;
    private IPetAnimation _petAnimation = PetCatalog.CreateBuiltIn(PetCatalog.HackerId); // what the pet window plays
    private string _petId = PetCatalog.HackerId;           // which pet _petAnimation is
    private float _petDecodedScale;                        // the largest scale its frames were decoded for
    private string? _petLoading;                           // "id|scale" being decoded in the background
    private string? _petFailed;                            // failed to load; not retried until picked again
    private bool _capturing;
    private SnipWindow? _snip;
    private ScreenSnapshot? _shot;

    /// <param name="startEnabled">Turn protection on immediately; null follows the EnableOnStart setting.</param>
    /// <param name="useAffinity">False only in tests that check the overlay is see-through.</param>
    public TrayApp(bool? startEnabled, bool useAffinity)
    {
        _useAffinity = useAffinity;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        if (!KeyCombo.TryParse(_settings.Hotkey, out _hotkey))
            _hotkey = KeyCombo.Default;

        _menu.Opening += (_, e) =>
        {
            BuildMenu();
            e.Cancel = false;
        };
        // Clicking the icon does nothing, so a stray click can't turn protection off; the menu and the hotkey toggle it.
        _tray = new NotifyIcon { Icon = _iconOff, ContextMenuStrip = _menu, Visible = true };

        _hotkeyWindow.Pressed += Toggle;
        _hotkeyWindow.CommandReceived = HandleCommand;
        _hotkeyRegistered = _hotkeyWindow.Register(_hotkey);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // The screenshot hotkey goes through a keyboard hook, so it can take Alt+Shift+A from
        // WeCom while protection is on (WeCom's own screenshot would be black) and leave it to
        // WeCom otherwise.
        if (!KeyCombo.TryParse(_settings.ScreenshotHotkey, out _snipHotkey))
            _snipHotkey = KeyCombo.ScreenshotDefault;
        _snipHook = new KeyboardHook(_ui, _snipHotkey);
        _snipHook.Pressed += StartScreenshot;

        // A picture from the pets folder decodes in the background; protection does not wait for it.
        LoadPet(userAsked: false);
        if (startEnabled ?? _settings.EnableOnStart)
            Enable();
        UpdateTray();

        // No notification while protection is on: toasts sit above the overlays and would be recorded.
        if (!_overlays.Active)
        {
            _tray.ShowBalloonTip(4000, AppName, _hotkeyRegistered
                ? $"已在托盘运行。按 {_hotkey} 或在托盘菜单里开关防录屏；开启时按 {_snipHotkey} 截图。"
                : $"已在托盘运行。热键 {_hotkey} 被其他程序占用，请在托盘菜单里修改。", ToolTipIcon.Info);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _snipHook.Dispose();
            CloseSnip(restorePet: false);
            _overlays.Dispose();
            _pet?.Dispose();
            _petAnimation.Dispose();
            _hotkeyWindow.Dispose();
            _tray.Dispose();
            _menu.Dispose();
            _iconOn.Dispose();
            _iconOff.Dispose();
        }
        base.Dispose(disposing);
    }

    private void Toggle()
    {
        if (_overlays.Active)
            Disable();
        else
            Enable();
        UpdateTray();
    }

    /// <summary>A command from a second launch (--on / --off / --status / --screenshot). Returns 1 if protection is on, 0 if off.</summary>
    private int HandleCommand(int command)
    {
        if (command == CommandChannel.Screenshot)
        {
            // Posted: the caller is blocked in SendMessage until this returns.
            _ui.Post(_ => StartScreenshot(), null);
            return _overlays.Active ? 1 : 0;
        }

        if (command == CommandChannel.On && !_overlays.Active)
            Enable();
        else if (command == CommandChannel.Off && _overlays.Active)
            Disable();
        UpdateTray();

        if (command != CommandChannel.Status)
        {
            // Reply only once the change has been composed, so a screenshot taken
            // the moment the caller returns already sees it.
            NativeMethods.DwmFlush();
            NativeMethods.DwmFlush();
        }
        return _overlays.Active ? 1 : 0;
    }

    private void Disable()
    {
        _overlays.Hide();
        HidePet();
    }

    private void Enable()
    {
        // Pet first, so the overlays created next sit above it.
        ShowOrHidePet();
        try
        {
            _overlays.Show(SelectedScreens().Select(screen => screen.Bounds).ToList(), _useAffinity);
        }
        catch (Win32Exception e)
        {
            HidePet();
            MessageBox.Show($"无法开启防录屏：{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowOrHidePet()
    {
        if (!_settings.ShowPet)
        {
            HidePet();
            return;
        }
        // Never over the screenshot UI; closing it brings the pet back.
        if (_capturing || _snip is not null)
            return;
        LoadPet(userAsked: false);
        if (_petId != WantedPet)
        {
            // The chosen pet is still decoding: show nothing rather than the old one for a moment.
            HidePet();
            return;
        }
        try
        {
            if (_pet is null)
            {
                _pet = new PetWindow(_petAnimation, PetZoom);
                _pet.Moved += location =>
                {
                    _settings.PetX = location.X;
                    _settings.PetY = location.Y;
                    _settings.Save();
                };
                _pet.MenuRequested += ShowMenuAtCursor;
            }
            else
            {
                _pet.SetAnimation(_petAnimation, PetZoom);
            }
            Point? saved = _settings.PetX is int x && _settings.PetY is int y ? new Point(x, y) : null;
            _pet.Show(saved, _overlays.Lowest);
            _overlays.Companion = _pet.Handle;
        }
        catch (Win32Exception)
        {
            // The pet is only a status hint; protection works without it.
            HidePet();
        }
    }

    /// <summary>Shows, swaps or hides the pet to match the settings, if protection is on.</summary>
    private void RefreshPet()
    {
        if (_overlays.Active)
            ShowOrHidePet();
    }

    private float PetZoom => _settings.PetZoom is >= 0.5f and <= 2f ? _settings.PetZoom : 1f;

    /// <summary>The pet the settings ask for, or the default one when that one is gone or would not load.</summary>
    private string WantedPet =>
        _settings.Pet != _petFailed && PetCatalog.Exists(_settings.Pet) ? _settings.Pet : PetCatalog.DefaultId;

    /// <summary>
    /// Makes sure the wanted pet is loaded. Built-in pets switch at once; pictures from the pets
    /// folder are decoded in the background (a big GIF takes a moment) and swapped in when ready.
    /// </summary>
    private void LoadPet(bool userAsked)
    {
        string id = WantedPet;
        if (PetCatalog.IsBuiltIn(id))
        {
            _petLoading = null;
            if (_petId != id)
                SwapPet(PetCatalog.CreateBuiltIn(id), id, 0);
            return;
        }

        float scale = MaxMonitorScale() * PetZoom;
        if (_petId == id && _petDecodedScale >= scale)
        {
            _petLoading = null;
            return;
        }
        string key = FormattableString.Invariant($"{id}|{scale}");
        if (_petLoading == key)
            return;
        _petLoading = key;
        string path = PetCatalog.PathOf(id);
        Task.Run(() => FramePet.Load(path, scale)).ContinueWith(
            task => _ui.Post(_ => OnPetLoaded(task, id, key, scale, userAsked), null), TaskScheduler.Default);
    }

    private void OnPetLoaded(Task<FramePet> task, string id, string key, float scale, bool userAsked)
    {
        if (_petLoading != key)
        {
            // Another pet was picked while this one decoded.
            if (task.IsCompletedSuccessfully)
                task.Result.Dispose();
            return;
        }
        _petLoading = null;

        if (!task.IsCompletedSuccessfully)
        {
            _petFailed = id;
            if (userAsked)
            {
                // Back to what was playing before the user picked this one.
                _settings.Pet = _petId;
                _settings.Save();
                MessageBox.Show($"无法使用宠物「{id}」：{DescribePetError(task.Exception?.GetBaseException())}",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            LoadPet(userAsked: false);
            RefreshPet();
            return;
        }
        SwapPet(task.Result, id, scale);
    }

    private void SwapPet(IPetAnimation animation, string id, float decodedScale)
    {
        IPetAnimation old = _petAnimation;
        _petAnimation = animation;
        _petId = id;
        _petDecodedScale = decodedScale;
        _pet?.SetAnimation(animation, PetZoom);
        old.Dispose();
        RefreshPet();
    }

    private static string DescribePetError(Exception? error) => error switch
    {
        PetLoadException e => e.Message,
        FileNotFoundException or DirectoryNotFoundException => "找不到这个文件",
        IOException or UnauthorizedAccessException => error.Message,
        _ => "认不出这个图片，只支持 GIF 和 PNG",
    };

    /// <summary>Picks a pet from the menu; null hides it.</summary>
    private void SetPet(string? id)
    {
        _settings.ShowPet = id is not null;
        if (id is not null)
        {
            _settings.Pet = id;
            if (_petFailed == id)
                _petFailed = null;
        }
        _settings.Save();
        if (id is not null)
            LoadPet(userAsked: true);
        RefreshPet();
    }

    private void SetPetZoom(float zoom)
    {
        _settings.PetZoom = zoom;
        _settings.Save();
        LoadPet(userAsked: false); // a larger size may need the frames decoded again
        RefreshPet();
    }

    private void OpenPetFolder()
    {
        try
        {
            PetCatalog.EnsureFolder();
            Process.Start("explorer.exe", $"\"{PetCatalog.Folder}\"")?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessageBox.Show($"无法打开宠物文件夹：{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>The highest display scale among the monitors, so a pet looks sharp on any of them.</summary>
    private static float MaxMonitorScale()
    {
        float max = 1f;
        foreach (Screen screen in Screen.AllScreens)
        {
            Rectangle bounds = screen.Bounds;
            var center = new NativeMethods.POINT { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 };
            IntPtr monitor = NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (NativeMethods.GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0)
                max = Math.Max(max, dpi / 96f);
        }
        return max;
    }

    private void HidePet()
    {
        _pet?.Hide();
        _overlays.Companion = IntPtr.Zero;
    }

    private void ShowMenuAtCursor()
    {
        // Our process just got the right-click, so it may take the foreground; without
        // that, the menu would not close when the user clicks somewhere else.
        if (_pet is not null)
            NativeMethods.SetForegroundWindow(_pet.Handle);
        _menu.Show(Cursor.Position);
    }

    /// <summary>
    /// Freezes the screen and opens the screenshot UI. The capture rebuilds the covered areas from
    /// per-window captures (see <see cref="ScreenCapture"/>), so protection stays on throughout.
    /// </summary>
    private void StartScreenshot()
    {
        if (_capturing || _snip is not null)
            return;
        _capturing = true;
        bool protecting = _overlays.Active && _useAffinity;
        IReadOnlyList<Rectangle> covered = protecting ? _overlays.CoveredAreas : [];

        // The pet keeps itself above every topmost window, so it would sit on top of the screenshot UI.
        HidePet();

        // Off the UI thread: it takes a few hundred ms, and the UI thread keeps the overlays on top.
        var worker = new Thread(() =>
        {
            ScreenSnapshot? shot = null;
            Exception? error = null;
            try
            {
                shot = ScreenCapture.Take(covered);
            }
            catch (Exception e)
            {
                error = e;
            }
            _ui.Post(_ => ShowSnip(shot, error, protecting), null);
        })
        {
            IsBackground = true,
            Name = "ScreenCheat capture",
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    private void StartScreenshotFromMenu()
    {
        // Give the menu a moment to leave the screen before it is photographed.
        var delay = new System.Windows.Forms.Timer { Interval = 200 };
        delay.Tick += (_, _) =>
        {
            delay.Dispose();
            StartScreenshot();
        };
        delay.Start();
    }

    private void ShowSnip(ScreenSnapshot? shot, Exception? error, bool protecting)
    {
        _capturing = false;
        if (shot is null)
        {
            RestorePet();
            MessageBox.Show($"截图失败：{error?.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _shot = shot;
        _snip = new SnipWindow(shot, SaveScreenshot, CopyScreenshot);
        _snip.Finished += () => _ui.Post(_ => CloseSnip(), null);
        try
        {
            // Protection may have come on while capturing; the frozen picture must not be recorded either way.
            _snip.Show(protect: protecting || (_overlays.Active && _useAffinity));
        }
        catch (Win32Exception e)
        {
            CloseSnip();
            MessageBox.Show($"无法打开截图：{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void CloseSnip(bool restorePet = true)
    {
        _snip?.Dispose();
        _snip = null;
        _shot?.Dispose();
        _shot = null;
        if (restorePet)
            RestorePet();
    }

    private void RestorePet()
    {
        if (_overlays.Active)
            ShowOrHidePet();
    }

    private void CopyScreenshot(Bitmap picture)
    {
        try
        {
            Clipboard.SetImage(picture);
        }
        catch (ExternalException e)
        {
            MessageBox.Show($"复制到剪贴板失败（可能被其他程序占用）：{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Asks where to save; returns true once the picture is written.</summary>
    private bool SaveScreenshot(IWin32Window owner, Bitmap picture)
    {
        string folder = Directory.Exists(_settings.ScreenshotFolder)
            ? _settings.ScreenshotFolder!
            : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        using var dialog = new SaveFileDialog
        {
            Title = "保存截图",
            Filter = "PNG 图片|*.png|JPEG 图片|*.jpg|BMP 图片|*.bmp",
            FileName = $"截图_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = folder,
            DefaultExt = "png",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return false;

        try
        {
            string extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
            if (extension is ".jpg" or ".jpeg")
            {
                ImageCodecInfo jpeg = ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
                picture.Save(dialog.FileName, jpeg, parameters);
            }
            else
            {
                picture.Save(dialog.FileName, extension == ".bmp" ? ImageFormat.Bmp : ImageFormat.Png);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException)
        {
            MessageBox.Show(owner, $"保存失败：{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        _settings.ScreenshotFolder = Path.GetDirectoryName(dialog.FileName);
        _settings.Save();
        return true;
    }

    /// <summary>Re-creates the overlays after a settings or display change, if protection is on.</summary>
    private void RefreshOverlays()
    {
        if (_overlays.Active)
            Enable();
        UpdateTray();
    }

    private void UpdateTray()
    {
        // Only while protection is on: with it off, other screenshot tools work and keep their hotkey.
        _snipHook.Active = _overlays.Active && !_hotkeyDialogOpen;
        _tray.Icon = _overlays.Active ? _iconOn : _iconOff;
        _tray.Text = _overlays.Active
            ? $"{AppName}：防录屏已开启"
            : _hotkeyRegistered ? $"{AppName}：未开启（{_hotkey} 开启）" : $"{AppName}：未开启";
    }

    /// <summary>The monitors to cover. A saved selection that matches nothing falls back to all monitors.</summary>
    private List<Screen> SelectedScreens()
    {
        Screen[] all = Screen.AllScreens;
        if (_settings.Monitors.Count == 0)
            return [.. all];
        List<Screen> selected = all.Where(screen => _settings.Monitors.Contains(screen.DeviceName)).ToList();
        return selected.Count > 0 ? selected : [.. all];
    }

    private void BuildMenu()
    {
        for (int i = _menu.Items.Count - 1; i >= 0; i--)
        {
            ToolStripItem old = _menu.Items[i];
            _menu.Items.RemoveAt(i);
            old.Dispose();
        }

        var toggle = new ToolStripMenuItem(_overlays.Active ? "关闭防录屏" : "开启防录屏", null, (_, _) => Toggle());
        if (_hotkeyRegistered)
            toggle.ShortcutKeyDisplayString = _hotkey.ToString();
        _menu.Items.Add(toggle);
        var snip = new ToolStripMenuItem("截图", null, (_, _) => StartScreenshotFromMenu())
        {
            Enabled = !_capturing && _snip is null,
        };
        if (_overlays.Active && _snipHook.Installed)
            snip.ShortcutKeyDisplayString = _snipHotkey.ToString();
        _menu.Items.Add(snip);
        _menu.Items.Add(new ToolStripSeparator());

        bool coversAll = _settings.Monitors.Count == 0;
        var range = new ToolStripMenuItem("遮挡范围");
        range.DropDownItems.Add(new ToolStripMenuItem("全部显示器", null, (_, _) => SetMonitors([])) { Checked = coversAll });
        range.DropDownItems.Add(new ToolStripSeparator());
        foreach (Screen screen in Screen.AllScreens.OrderBy(DisplayNumber))
        {
            string device = screen.DeviceName;
            string label = $"显示器 {DisplayNumber(screen)} · {screen.Bounds.Width}×{screen.Bounds.Height}{(screen.Primary ? " · 主显示器" : "")}";
            range.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => ToggleMonitor(device))
            {
                Checked = !coversAll && _settings.Monitors.Contains(device),
            });
        }
        _menu.Items.Add(range);

        _menu.Items.Add(BuildPetMenu());
        _menu.Items.Add(new ToolStripMenuItem("启动时自动开启", null, (_, _) =>
        {
            _settings.EnableOnStart = !_settings.EnableOnStart;
            _settings.Save();
        })
        {
            Checked = _settings.EnableOnStart,
        });
        _menu.Items.Add(new ToolStripMenuItem("修改开关热键…", null, (_, _) => ChangeHotkey()));
        _menu.Items.Add(new ToolStripMenuItem("修改截图热键…", null, (_, _) => ChangeSnipHotkey()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => Exit()));
    }

    /// <summary>Which pet to show (read from the pets folder every time the menu opens), its size and position.</summary>
    private ToolStripMenuItem BuildPetMenu()
    {
        var menu = new ToolStripMenuItem("桌面宠物");
        string current = WantedPet;
        menu.DropDownItems.Add(new ToolStripMenuItem("不显示", null, (_, _) => SetPet(null)) { Checked = !_settings.ShowPet });
        foreach (PetChoice choice in PetCatalog.BuiltIn)
            menu.DropDownItems.Add(PetItem(choice, current));
        List<PetChoice> custom = PetCatalog.Custom();
        if (custom.Count > 0)
        {
            menu.DropDownItems.Add(new ToolStripSeparator());
            foreach (PetChoice choice in custom)
                menu.DropDownItems.Add(PetItem(choice, current));
        }
        menu.DropDownItems.Add(new ToolStripSeparator());

        var size = new ToolStripMenuItem("大小") { Enabled = _settings.ShowPet };
        foreach ((string label, float zoom) in new[] { ("小", 0.75f), ("中", 1f), ("大", 1.5f) })
            size.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => SetPetZoom(zoom)) { Checked = Math.Abs(PetZoom - zoom) < 0.01f });
        menu.DropDownItems.Add(size);
        if (_settings.ShowPet && _settings.PetX is not null)
        {
            menu.DropDownItems.Add(new ToolStripMenuItem("回到右下角", null, (_, _) =>
            {
                _settings.PetX = null;
                _settings.PetY = null;
                _settings.Save();
                RefreshPet();
            }));
        }
        menu.DropDownItems.Add(new ToolStripMenuItem("打开宠物文件夹…", null, (_, _) => OpenPetFolder()));
        return menu;
    }

    private ToolStripMenuItem PetItem(PetChoice choice, string current) =>
        new(choice.Label, null, (_, _) => SetPet(choice.Id)) { Checked = _settings.ShowPet && choice.Id == current };

    private void ToggleMonitor(string device)
    {
        List<string> connected = Screen.AllScreens.Select(screen => screen.DeviceName).ToList();
        // From "all monitors", clicking one monitor narrows the selection to just that one.
        List<string> selected = _settings.Monitors.Where(connected.Contains).ToList();
        if (!selected.Remove(device))
            selected.Add(device);
        if (selected.Count == connected.Count)
            selected.Clear();
        SetMonitors(selected);
    }

    private void SetMonitors(List<string> devices)
    {
        _settings.Monitors = devices;
        _settings.Save();
        RefreshOverlays();
    }

    private void ChangeHotkey()
    {
        // Release the hotkeys first so pressing the current combination lands in the dialog.
        _hotkeyWindow.Unregister();
        _hotkeyDialogOpen = true;
        UpdateTray();
        using (var dialog = new HotkeyDialog(_hotkey, "修改开关热键"))
        {
            if (dialog.ShowDialog() == DialogResult.OK)
            {
                if (dialog.Result == _snipHotkey)
                {
                    MessageBox.Show($"{dialog.Result} 已用作截图热键，请换一个。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    _hotkey = dialog.Result;
                    _settings.Hotkey = _hotkey.ToString();
                    _settings.Save();
                }
            }
        }
        _hotkeyDialogOpen = false;

        _hotkeyRegistered = _hotkeyWindow.Register(_hotkey);
        if (!_hotkeyRegistered)
        {
            MessageBox.Show($"热键 {_hotkey} 已被其他程序占用，请换一个。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        UpdateTray(); // the tooltip shows the hotkey
    }

    private void ChangeSnipHotkey()
    {
        // Stop swallowing the combination so it can be typed into the dialog.
        _hotkeyDialogOpen = true;
        UpdateTray();
        using (var dialog = new HotkeyDialog(_snipHotkey, "修改截图热键"))
        {
            if (dialog.ShowDialog() == DialogResult.OK)
            {
                if (dialog.Result == _hotkey)
                {
                    MessageBox.Show($"{dialog.Result} 已用作开关热键，请换一个。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    _snipHotkey = dialog.Result;
                    _snipHook.Combo = _snipHotkey;
                    _settings.ScreenshotHotkey = _snipHotkey.ToString();
                    _settings.Save();
                }
            }
        }
        _hotkeyDialogOpen = false;
        UpdateTray();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _ui.Post(_ => RefreshOverlays(), null);
    }

    /// <summary>Thread-safe: quits the app from any thread.</summary>
    public void RequestExit() => _ui.Post(_ => Exit(), null);

    private void Exit()
    {
        CloseSnip(restorePet: false);
        _overlays.Hide();
        HidePet();
        _tray.Visible = false;
        ExitThread();
    }

    /// <summary>The number Windows shows for a monitor, taken from its \\.\DISPLAYn device name.</summary>
    internal static int DisplayNumber(Screen screen)
    {
        Match match = DisplayNumberRegex().Match(screen.DeviceName);
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    [GeneratedRegex(@"DISPLAY(\d+)")]
    private static partial Regex DisplayNumberRegex();
}
