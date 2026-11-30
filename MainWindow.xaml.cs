using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FakeFullscreen.Models;
using FakeFullscreen.Native;
using FakeFullscreen.Services;
using WinForms = System.Windows.Forms;

namespace FakeFullscreen;

public partial class MainWindow : Window
{
    private record RatioItem(string Name, double W, double H, bool IsCustom = false)
    {
        public override string ToString() => Name;
    }

    private record MonitorItem(string Name, RECT Rect)
    {
        public override string ToString() => Name;
    }

    private class ProfileVm : INotifyPropertyChanged
    {
        private readonly Action _save;
        public string Key { get; }
        public GameProfile Profile { get; }

        public ProfileVm(string key, GameProfile profile, Action save)
        {
            Key = key; Profile = profile; _save = save;
        }

        public string Summary =>
            $"{Profile.RatioName} · {Profile.Alignment}" + (Profile.Stretch ? " · stretch" : "") +
            (Profile.FocusRes.Length > 0 ? $" · focus {Profile.FocusRes}" : "") +
            (Profile is { ColorEnabled: true, Color: { } c } ? $" · sat {c.Saturation}%" : "") +
            (Profile.Overlays.Count > 0
                ? " · overlays: " + string.Join(", ", Profile.Overlays.Select(o => o.ProcessName))
                : "");

        public bool AutoApply
        {
            get => Profile.AutoApply;
            set
            {
                if (Profile.AutoApply == value) return;
                Profile.AutoApply = value;
                _save();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoApply)));
            }
        }

        public const string FocusResOff = "Focus res: off";
        private static List<string>? s_focusResOptions;

        /// <summary>"off" plus every resolution the display offers (enumerated once).</summary>
        public IReadOnlyList<string> FocusResOptions
        {
            get
            {
                s_focusResOptions ??= new[] { FocusResOff }.Concat(FocusResolutionService.ListModes()).ToList();
                // A saved mode the display no longer lists must still show as selected
                if (Profile.FocusRes.Length > 0 && !s_focusResOptions.Contains(Profile.FocusRes))
                    s_focusResOptions.Add(Profile.FocusRes);
                return s_focusResOptions;
            }
        }

        public string FocusRes
        {
            get => Profile.FocusRes.Length > 0 ? Profile.FocusRes : FocusResOff;
            set
            {
                var v = value is null or FocusResOff ? "" : value;
                if (Profile.FocusRes == v) return;
                Profile.FocusRes = v;
                _save();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FocusRes)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
            }
        }

        public bool FocusResRefresh
        {
            get => Profile.FocusResRefresh;
            set
            {
                if (Profile.FocusResRefresh == value) return;
                Profile.FocusResRefresh = value;
                _save();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FocusResRefresh)));
            }
        }

        public bool FocusResHold
        {
            get => Profile.FocusResHold;
            set
            {
                if (Profile.FocusResHold == value) return;
                Profile.FocusResHold = value;
                _save();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FocusResHold)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly FullscreenController _controller = new();
    private readonly FocusResolutionService _focusRes = new();
    private DispatcherTimer? _focusResTimer;
    private DateTime _lastFocusResSwitch = DateTime.MinValue;
    private IntPtr _focusResNameHwnd;
    private string _focusResName = "";
    private uint _focusResPid;

    // Game whose focus resolution stays on until its process exits (profile FocusResHold)
    private uint _focusResHoldPid;
    private string _focusResHoldName = "";

    // Alt+Enter in a managed game: the game is left windowed at the normal display mode until
    // the next Alt+Enter in that same window puts it back
    private IntPtr _keyboardHook;
    private Win32.LowLevelKeyboardProc? _keyboardHookProc;
    private bool _altEnterDown;
    private IntPtr _windowedHwnd;
    private bool _windowedWasApplied;
    private readonly ObservableCollection<OverlayEntry> _overlays = new();
    private readonly DispatcherTimer _watcher;
    private readonly AppSettings _settings;
    private WindowEntry? _currentTarget;

    private const int HotkeyId = 0xF5F5;
    private const int PanicHotkeyId = 0xF5F6;
    private WinForms.NotifyIcon? _tray;
    private bool _balloonShown;
    private OverlayToggleWindow? _ctButton;

    // Must stay referenced — GC collecting the delegate would crash the WinEvent hook
    private Win32.WinEventDelegate? _foregroundHookProc;
    private IntPtr _foregroundHook;
    private IntPtr _ownHandle;

    private List<WindowEntry> _allWindows = new();
    private readonly ObservableCollection<ProfileVm> _profiles = new();
    private readonly HashSet<IntPtr> _autoApplyDismissed = new();
    private bool _loadingProfileIntoUi;
    private bool _loadingWindows;
    private DateTime _lastLoad = DateTime.MinValue;
    private bool _capturingHotkey;
    private bool _initializingSettings = true;
    private int _watchTicks;
    private bool _exitRequested;

    // What is actually applied right now. SaveProfile must use these rather than the UI
    // controls, or adjusting an overlay would rewrite the profile with unrelated settings.
    private GameProfile? _appliedSettings;

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsService.Load();

        // Migrate profiles saved with the old 21:9 = 21/9 ratio to the exact 2560:1080
        bool migrated = false;
        foreach (var p in _settings.Profiles.Values)
        {
            if (p.RatioName is "21:9" or "2560×1080" && (p.RatioW != 2560 || p.RatioH != 1080))
            {
                p.RatioName = "21:9";
                p.RatioW = 2560;
                p.RatioH = 1080;
                migrated = true;
            }
        }
        if (_settings.LastRatioName == "2560×1080") { _settings.LastRatioName = "21:9"; migrated = true; }
        if (migrated) SettingsService.Save(_settings);

        RatioCombo.ItemsSource = new[]
        {
            new RatioItem("32:9", 32, 9),
            new RatioItem("21:9", 2560, 1080), // true ultrawide 2.37:1, not the naive 2.33
            new RatioItem("3440×1440", 3440, 1440),
            new RatioItem("16:9", 16, 9),
            new RatioItem("16:10", 16, 10),
            new RatioItem("3:2", 3, 2),
            new RatioItem("4:3", 4, 3),
            new RatioItem("5:4", 5, 4),
            new RatioItem("1:1", 1, 1),
            new RatioItem("Custom…", 0, 0, IsCustom: true)
        };
        AlignList.ItemsSource = new[] { "Center", "Top", "Bottom" };

        LoadMonitors();
        LoadWindows();
        OverlayList.ItemsSource = _overlays;
        ProfilesList.ItemsSource = _profiles;
        RefreshProfiles();

        // Restore last-used selections
        var ratios = (RatioItem[])RatioCombo.ItemsSource;
        RatioCombo.SelectedItem = ratios.FirstOrDefault(r => r.Name == _settings.LastRatioName) ?? ratios[1];
        CustomW.Text = _settings.LastCustomW;
        CustomH.Text = _settings.LastCustomH;
        AlignList.SelectedItem = new[] { "Center", "Top", "Bottom" }.Contains(_settings.LastAlignment)
            ? _settings.LastAlignment : "Center";
        BackdropCheck.IsChecked = _settings.LastBackdrop;
        KeepAppliedCheck.IsChecked = _settings.LastKeepApplied;
        StretchCheck.IsChecked = _settings.LastStretch;
        if (_settings.LastMonitorIndex >= 0 && _settings.LastMonitorIndex < MonitorCombo.Items.Count)
            MonitorCombo.SelectedIndex = _settings.LastMonitorIndex;

        HotkeyDisplay.Text = _settings.HotkeyDisplay;
        PanicDisplay.Text = _settings.PanicDisplay;
        RunAtStartupCheck.IsChecked = SettingsService.IsRunAtStartupEnabled();
        StartMinimizedCheck.IsChecked = _settings.StartMinimized;
        _initializingSettings = false;

        InitColor();

        // The manifest requires elevation, so this is expected to always be true; the badge
        // just confirms it to the user.
        if (IsRunningAsAdmin())
            AdminBadge.Visibility = Visibility.Visible;

        _watcher = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _watcher.Tick += Watcher_Tick;
        _watcher.Start();

        SetupTray();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        Activated += (_, _) =>
        {
            if ((DateTime.Now - _lastLoad).TotalSeconds > 1)
                LoadWindows();
        };
        Loaded += (_, _) =>
        {
            EnsureOnScreen();
            // Hide directly — never pass through the Minimized state (leaves WPF's
            // render surface stale and shows a black window on restore, especially
            // under tiling window managers)
            if (_settings.StartMinimized)
                HideToTray();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        _ownHandle = handle;
        HwndSource.FromHwnd(handle)?.AddHook(WndProc);

        int dark = 1;
        Win32.DwmSetWindowAttribute(handle, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        // Pure-black title bar and a hairline frame to match the full-black UI.
        // Windows 11 only; older builds ignore these and keep the dark-mode caption.
        int captionColor = 0x00000000;
        int borderColor = 0x001C1C1C;
        Win32.DwmSetWindowAttribute(handle, Win32.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        Win32.DwmSetWindowAttribute(handle, Win32.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

        // React to focus changes instantly — backdrop visibility + auto-apply for profiled games
        _foregroundHookProc = (_, _, hwnd, _, _, _, _) =>
        {
            UpdateBackdropForFocus();
            TryAutoApply(hwnd);
            ScheduleFocusRes();
            EvaluateColor(); // immediate, like VibranceGUI — no settle delay needed
        };
        _foregroundHook = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _foregroundHookProc, 0, 0, Win32.WINEVENT_OUTOFCONTEXT);

        _keyboardHookProc = KeyboardHook;
        _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardHookProc,
            Win32.GetModuleHandle(null), 0);

        if (!Win32.RegisterHotKey(handle, HotkeyId,
                _settings.HotkeyModifiers | Win32.MOD_NOREPEAT, _settings.HotkeyVk))
        {
            Status($"Could not register hotkey {_settings.HotkeyDisplay} — another app already uses it. Set a different one under Settings.");
        }

        if (!Win32.RegisterHotKey(handle, PanicHotkeyId,
                _settings.PanicModifiers | Win32.MOD_NOREPEAT, _settings.PanicVk))
        {
            PanicDisplay.Text = _settings.PanicDisplay + "  — unavailable, taken by another app";
            PanicDisplay.Foreground = (Brush)FindResource("DangerBrush");
        }

        UpdateHotkeyHints();
    }

    /// <summary>Keep every place that names a hotkey in sync after a rebind.</summary>
    private void UpdateHotkeyHints()
    {
        HotkeyDisplay.Text = _settings.HotkeyDisplay;
        HeaderHint.Text = $"{_settings.HotkeyDisplay} toggles the focused window · minimize hides to tray";
        UpdateTrayText();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            if (wParam.ToInt32() == HotkeyId)
            {
                OnHotkeyPressed();
                handled = true;
            }
            else if (wParam.ToInt32() == PanicHotkeyId)
            {
                RestoreEverything();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    // ===== Hotkey =====

    /// <summary>Toggle fake fullscreen on the focused window. Uses the game's saved profile when one exists.</summary>
    private void OnHotkeyPressed()
    {
        var fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return;

        var ownHandle = new WindowInteropHelper(this).Handle;
        Win32.GetWindowThreadProcessId(fg, out var fgPid);
        if (fg == ownHandle || fgPid == (uint)Environment.ProcessId) return;
        if (fg == _windowedHwnd) _windowedHwnd = IntPtr.Zero; // hotkey takes over from Alt+Enter

        if (_controller.IsApplied && _controller.TargetHwnd == fg)
        {
            _controller.Restore();
            _currentTarget = null;
            _autoApplyDismissed.Add(fg); // user chose to restore — don't auto-reapply this window
            UpdateActiveFlags();
            Status("Hotkey: restored.");
            return;
        }

        string procName = "";
        try { using var p = Process.GetProcessById((int)fgPid); procName = p.ProcessName; } catch { }

        _autoApplyDismissed.Remove(fg); // explicit hotkey overrides an earlier dismissal

        // Saved profile wins over current UI selections
        if (procName.Length > 0 && _settings.Profiles.TryGetValue(procName, out var profile))
        {
            if (ApplyProfileToWindow(fg, fgPid, procName, profile, out var error))
            {
                var r = _controller.AppliedRect;
                Status($"Hotkey: applied saved profile for {procName} ({r.Width} × {r.Height}). Press {_settings.HotkeyDisplay} again to restore.");
            }
            else
            {
                StatusError("Hotkey failed: " + error);
            }
            return;
        }

        if (!TryGetRatio(out var rw, out var rh)) return;

        var hMon = Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!Win32.GetMonitorInfo(hMon, ref mi)) return;

        try
        {
            _controller.Apply(fg, fgPid, procName, mi.rcMonitor, rw, rh,
                BackdropCheck.IsChecked == true, SelectedAlignment,
                StretchCheck.IsChecked == true);
            _currentTarget = new WindowEntry { Hwnd = fg, ProcessId = fgPid, ProcessName = procName };
            _appliedSettings = CaptureUiSettings();
            UpdateActiveFlags();
            SaveProfile(procName);
            var r = _controller.AppliedRect;
            Status($"Hotkey: applied {r.Width} × {r.Height}. Press {_settings.HotkeyDisplay} again to restore.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Status("Hotkey failed: " + ex.Message);
        }
    }

    private void HotkeyArea_MouseDown(object sender, MouseButtonEventArgs e) => StartHotkeyCapture();

    private void HotkeyChange_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingHotkey)
            EndHotkeyCapture("Hotkey change cancelled.");
        else
            StartHotkeyCapture();
    }

    private void StartHotkeyCapture()
    {
        _capturingHotkey = true;
        // Free the current combo so it can be re-entered or reassigned during capture
        Win32.UnregisterHotKey(new WindowInteropHelper(this).Handle, HotkeyId);
        HotkeyChangeButton.Content = "Cancel";
        HotkeyDisplay.Text = "Press keys…";
        Status("Press the new combination now — needs Ctrl, Alt or Shift. Esc cancels.");
        Activate();
        Keyboard.Focus(this);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!_capturingHotkey)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            EndHotkeyCapture("Hotkey change cancelled.");
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            // Live feedback while only modifiers are held
            HotkeyDisplay.Text = BuildModifierPrefix(Keyboard.Modifiers) + "…";
            return;
        }

        var mods = Keyboard.Modifiers;
        if (mods is ModifierKeys.None or ModifierKeys.Windows)
        {
            HotkeyDisplay.Text = "Press keys…";
            Status("Hotkey needs at least one modifier (Ctrl/Alt/Shift). Try again, or Esc to cancel.");
            return;
        }

        uint fsMods = 0;
        if (mods.HasFlag(ModifierKeys.Control)) fsMods |= Win32.MOD_CONTROL;
        if (mods.HasFlag(ModifierKeys.Alt)) fsMods |= Win32.MOD_ALT;
        if (mods.HasFlag(ModifierKeys.Shift)) fsMods |= Win32.MOD_SHIFT;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        var display = BuildModifierPrefix(mods) + key;

        var handle = new WindowInteropHelper(this).Handle;
        if (Win32.RegisterHotKey(handle, HotkeyId, fsMods | Win32.MOD_NOREPEAT, vk))
        {
            _settings.HotkeyModifiers = fsMods;
            _settings.HotkeyVk = vk;
            _settings.HotkeyDisplay = display;
            SettingsService.Save(_settings);
            UpdateHotkeyHints();
            EndHotkeyCapture($"Hotkey set to {display}.");
        }
        else
        {
            EndHotkeyCapture($"{display} is taken by another app — kept {_settings.HotkeyDisplay}.");
        }
    }

    private static string BuildModifierPrefix(ModifierKeys mods)
    {
        var s = "";
        if (mods.HasFlag(ModifierKeys.Control)) s += "Ctrl+";
        if (mods.HasFlag(ModifierKeys.Alt)) s += "Alt+";
        if (mods.HasFlag(ModifierKeys.Shift)) s += "Shift+";
        return s;
    }

    /// <summary>Leave capture mode; make sure the stored hotkey ends up registered.</summary>
    private void EndHotkeyCapture(string message)
    {
        _capturingHotkey = false;
        HotkeyChangeButton.Content = "Change";
        HotkeyDisplay.Text = _settings.HotkeyDisplay;

        var handle = new WindowInteropHelper(this).Handle;
        Win32.UnregisterHotKey(handle, HotkeyId); // no-op unless a new combo just registered
        if (!Win32.RegisterHotKey(handle, HotkeyId,
                _settings.HotkeyModifiers | Win32.MOD_NOREPEAT, _settings.HotkeyVk))
            message += " (Warning: could not re-register the hotkey.)";

        Status(message);
    }

    // ===== UI-state persistence =====

    private void SaveUiState()
    {
        if (_initializingSettings || _loadingProfileIntoUi) return;
        _settings.LastRatioName = (RatioCombo.SelectedItem as RatioItem)?.Name ?? _settings.LastRatioName;
        _settings.LastCustomW = CustomW.Text;
        _settings.LastCustomH = CustomH.Text;
        _settings.LastAlignment = SelectedAlignment;
        _settings.LastBackdrop = BackdropCheck.IsChecked == true;
        _settings.LastKeepApplied = KeepAppliedCheck.IsChecked == true;
        _settings.LastStretch = StretchCheck.IsChecked == true;
        _settings.LastMonitorIndex = MonitorCombo.SelectedIndex;
        SettingsService.Save(_settings);
    }

    private void SaveState_Selection(object sender, SelectionChangedEventArgs e)
    {
        SaveUiState();
        UpdatePreview();
    }

    private void SaveState_Toggle(object sender, RoutedEventArgs e) => SaveUiState();

    private void CustomRatio_TextChanged(object sender, TextChangedEventArgs e)
    {
        SaveUiState();
        UpdatePreview();
    }

    // ===== Settings toggles =====

    private void RunAtStartup_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        SettingsService.SetRunAtStartup(RunAtStartupCheck.IsChecked == true);
    }

    private void StartMinimized_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.StartMinimized = StartMinimizedCheck.IsChecked == true;
        SettingsService.Save(_settings);
    }

    // ===== Window list =====

    private void LoadMonitors()
    {
        var items = new List<MonitorItem>();
        foreach (var screen in WinForms.Screen.AllScreens)
        {
            var b = screen.Bounds;
            var rect = new RECT { Left = b.Left, Top = b.Top, Right = b.Right, Bottom = b.Bottom };
            var name = $"{screen.DeviceName.TrimStart('\\', '.')}  {b.Width}×{b.Height}" +
                       (screen.Primary ? "  (primary)" : "");
            items.Add(new MonitorItem(name, rect));
        }
        MonitorCombo.ItemsSource = items;
        MonitorCombo.SelectedIndex = 0;
    }

    private async void LoadWindows()
    {
        if (_loadingWindows) return;
        _loadingWindows = true;
        try
        {
            // Icon extraction can block on hung windows — keep it off the UI thread
            _allWindows = await Task.Run(() => WindowEnumerator.GetOpenWindows());
            _lastLoad = DateTime.Now;
            UpdateActiveFlags();
            ApplyWindowFilter();
        }
        finally
        {
            _loadingWindows = false;
        }
    }

    private void ApplyWindowFilter()
    {
        var selectedHwnd = (WindowList.SelectedItem as WindowEntry)?.Hwnd ?? IntPtr.Zero;
        var filter = FilterBox.Text.Trim();
        var windows = string.IsNullOrEmpty(filter)
            ? _allWindows
            : _allWindows.Where(w =>
                w.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        WindowList.ItemsSource = windows;
        if (selectedHwnd != IntPtr.Zero)
            WindowList.SelectedItem = windows.FirstOrDefault(w => w.Hwnd == selectedHwnd);
        NoWindowsText.Visibility = windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WindowList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (WindowList.SelectedItem is WindowEntry)
            Apply_Click(sender, new RoutedEventArgs());
    }

    private void UpdateActiveFlags()
    {
        foreach (var w in _allWindows)
            w.IsActive = _controller.IsApplied && w.Hwnd == _controller.TargetHwnd;
        StatusDot.Fill = (Brush)FindResource(_controller.IsApplied ? "SuccessBrush" : "FgDimBrush");
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyWindowFilter();

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadWindows();

    // ===== Ratio / preview =====

    private string SelectedAlignment => AlignList.SelectedItem as string ?? "Center";

    private bool TryGetRatio(out double w, out double h)
    {
        w = h = 0;
        if (RatioCombo.SelectedItem is not RatioItem item) return false;
        if (item.IsCustom)
        {
            if (!double.TryParse(CustomW.Text, out w) || !double.TryParse(CustomH.Text, out h) ||
                w <= 0 || h <= 0)
            {
                Status("Invalid custom ratio. Use numbers like 2560 : 1080.");
                return false;
            }
            return true;
        }
        w = item.W; h = item.H;
        return true;
    }

    private void RatioCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomRatioPanel == null) return;
        CustomRatioPanel.Visibility = (RatioCombo.SelectedItem as RatioItem)?.IsCustom == true
            ? Visibility.Visible : Visibility.Collapsed;
        SaveUiState();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (ResultPreview == null) return;
        if (MonitorCombo?.SelectedItem is not MonitorItem mon || !TryGetRatio(out var w, out var h))
        {
            ResultPreview.Text = "";
            return;
        }
        var r = FullscreenController.ComputeTargetRect(mon.Rect, w, h, SelectedAlignment);
        ResultPreview.Text = $"Result: {r.Width} × {r.Height} on a " +
                             $"{mon.Rect.Width} × {mon.Rect.Height} monitor.";

        // Mini visual: monitor rectangle with the game area placed exactly to scale
        const double previewW = 260.0;
        double scale = previewW / mon.Rect.Width;
        PreviewMonitor.Height = Math.Max(20, mon.Rect.Height * scale);
        PreviewGame.Width = Math.Max(4, r.Width * scale);
        PreviewGame.Height = Math.Max(4, r.Height * scale);
        PreviewGame.VerticalAlignment = SelectedAlignment switch
        {
            "Top" => VerticalAlignment.Top,
            "Bottom" => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center
        };
    }

    // ===== Apply / restore =====

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (WindowList.SelectedItem is not WindowEntry entry)
        {
            Status("Select a window from the list first.");
            return;
        }
        if (!Win32.IsWindow(entry.Hwnd))
        {
            Status("That window no longer exists. Refreshing list.");
            LoadWindows();
            return;
        }
        if (MonitorCombo.SelectedItem is not MonitorItem mon) return;
        if (!TryGetRatio(out var rw, out var rh)) return;

        var fullscreenHint = FullscreenController.LooksFullscreenAlready(entry.Hwnd, mon.Rect)
            ? " Note: window already covered the monitor — if it's exclusive fullscreen, switch the game to windowed mode."
            : "";

        try
        {
            _controller.Apply(entry.Hwnd, entry.ProcessId, entry.ProcessName, mon.Rect,
                rw, rh, BackdropCheck.IsChecked == true, SelectedAlignment,
                StretchCheck.IsChecked == true);
            _currentTarget = entry;
            _appliedSettings = CaptureUiSettings();
            UpdateActiveFlags();

            // Re-attach the game's saved overlays BEFORE re-saving the profile —
            // otherwise applying from the button wipes the stored overlay list
            if (_settings.Profiles.TryGetValue(entry.ProcessName, out var existingProfile))
                RestoreProfileOverlays(existingProfile, entry.Hwnd);

            SaveProfile(entry.ProcessName);
            var r = _controller.AppliedRect;
            Status($"Applied: \"{entry.Title}\" → {r.Width} × {r.Height}. Profile saved for {entry.ProcessName}.{fullscreenHint}");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Status("Failed: " + ex.Message);
        }
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_controller.IsApplied)
            _autoApplyDismissed.Add(_controller.TargetHwnd);
        _controller.Restore();
        _currentTarget = null;
        _appliedSettings = null;
        UpdateActiveFlags();
        Status("Window restored to its original style and position.");
    }

    // ===== Profiles =====

    private void RefreshProfiles()
    {
        _profiles.Clear();
        foreach (var (key, profile) in _settings.Profiles.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            _profiles.Add(new ProfileVm(key, profile, () => SettingsService.Save(_settings)));
        NoProfilesText.Visibility = _profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshColorTargets();
    }

    /// <summary>Apply a saved profile to a concrete window. Shared by hotkey, auto-apply and the
    /// profile row's Apply button.</summary>
    private bool ApplyProfileToWindow(IntPtr hwnd, uint pid, string procName, GameProfile profile,
        out string error)
    {
        error = "";
        var hMon = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!Win32.GetMonitorInfo(hMon, ref mi)) { error = "Could not resolve the window's monitor."; return false; }

        try
        {
            _controller.Apply(hwnd, pid, procName, mi.rcMonitor,
                profile.RatioW, profile.RatioH, profile.Backdrop, profile.Alignment,
                profile.Stretch);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }

        _currentTarget = new WindowEntry { Hwnd = hwnd, ProcessId = pid, ProcessName = procName };
        _appliedSettings = new GameProfile
        {
            RatioName = profile.RatioName,
            RatioW = profile.RatioW,
            RatioH = profile.RatioH,
            Backdrop = profile.Backdrop,
            Alignment = profile.Alignment,
            Stretch = profile.Stretch
        };
        LoadProfileIntoUi(profile);
        UpdateActiveFlags();
        RestoreProfileOverlays(profile, hwnd);
        return true;
    }

    /// <summary>Snapshot the current control values as the live applied settings.</summary>
    private GameProfile? CaptureUiSettings()
    {
        if (RatioCombo.SelectedItem is not RatioItem item || !TryGetRatio(out var rw, out var rh))
            return null;
        return new GameProfile
        {
            RatioName = item.Name,
            RatioW = rw,
            RatioH = rh,
            Backdrop = BackdropCheck.IsChecked == true,
            Alignment = SelectedAlignment,
            Stretch = StretchCheck.IsChecked == true
        };
    }

    /// <summary>Mirror a profile's settings into the controls so the UI reflects what is live.</summary>
    private void LoadProfileIntoUi(GameProfile p)
    {
        _loadingProfileIntoUi = true;
        try
        {
            var ratios = (RatioItem[])RatioCombo.ItemsSource;
            var match = ratios.FirstOrDefault(r => r.Name == p.RatioName);
            if (match != null)
            {
                RatioCombo.SelectedItem = match;
                if (match.IsCustom)
                {
                    CustomW.Text = p.RatioW.ToString();
                    CustomH.Text = p.RatioH.ToString();
                }
            }
            if (new[] { "Center", "Top", "Bottom" }.Contains(p.Alignment))
                AlignList.SelectedItem = p.Alignment;
            BackdropCheck.IsChecked = p.Backdrop;
            StretchCheck.IsChecked = p.Stretch;
        }
        finally
        {
            _loadingProfileIntoUi = false;
        }
    }

    /// <summary>Foreground changed — if the new window belongs to a profiled game with Auto on,
    /// apply its profile without any user input.</summary>
    private void TryAutoApply(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd)) return;
        if (_controller.IsApplied) return;                       // something is already fullscreened
        if (_autoApplyDismissed.Contains(hwnd)) return;          // user explicitly restored this one
        if (hwnd == _windowedHwnd) return;                       // user Alt+Entered it to windowed
        if (hwnd == _ownHandle) return;
        if (_overlays.Any(o => o.Window.Hwnd == hwnd)) return;

        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return;

        string procName = "";
        try { using var p = Process.GetProcessById((int)pid); procName = p.ProcessName; } catch { }
        if (procName.Length == 0) return;
        if (!_settings.Profiles.TryGetValue(procName, out var profile) || !profile.AutoApply) return;

        if (ApplyProfileToWindow(hwnd, pid, procName, profile, out var error))
        {
            var r = _controller.AppliedRect;
            Status($"Auto-applied profile for {procName} ({r.Width} × {r.Height}). {_settings.HotkeyDisplay} restores.");
        }
        else
        {
            // Don't retry on every focus change for a window we can't touch
            _autoApplyDismissed.Add(hwnd);
            StatusError($"Auto-apply for {procName} failed: {error}");
        }
    }

    private void ProfilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilesList.SelectedItem is not ProfileVm vm) return;
        var p = vm.Profile;

        // Load the profile's settings into the controls without re-saving UI state mid-way
        _loadingProfileIntoUi = true;
        try
        {
            var ratios = (RatioItem[])RatioCombo.ItemsSource;
            var match = ratios.FirstOrDefault(r => r.Name == p.RatioName);
            if (match != null)
            {
                RatioCombo.SelectedItem = match;
                if (match.IsCustom)
                {
                    CustomW.Text = p.RatioW.ToString();
                    CustomH.Text = p.RatioH.ToString();
                }
            }
            AlignList.SelectedItem = p.Alignment;
            BackdropCheck.IsChecked = p.Backdrop;
            StretchCheck.IsChecked = p.Stretch;
        }
        finally
        {
            _loadingProfileIntoUi = false;
        }
        SaveUiState();
        Status($"Loaded profile \"{vm.Key}\" into the controls.");
    }

    private void ProfileApply_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not ProfileVm vm) return;

        var open = WindowEnumerator.GetOpenWindows(withIcons: false);
        var match = open.FirstOrDefault(w =>
            w.ProcessName.Equals(vm.Key, StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            Status($"\"{vm.Key}\" is not running — start the game first.");
            return;
        }

        _autoApplyDismissed.Remove(match.Hwnd);
        if (ApplyProfileToWindow(match.Hwnd, match.ProcessId, match.ProcessName, vm.Profile, out var error))
        {
            var r = _controller.AppliedRect;
            Status($"Applied profile \"{vm.Key}\" ({r.Width} × {r.Height}).");
        }
        else
        {
            Status($"Apply failed: {error}");
        }
    }

    private void ExportProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Profiles.Count == 0)
        {
            Status("There are no profiles to export yet.");
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "fakefullscreen-profiles.json",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title = "Export profiles"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(_settings.Profiles,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            System.IO.File.WriteAllText(dialog.FileName, json);
            Status($"Exported {_settings.Profiles.Count} profile(s) to {System.IO.Path.GetFileName(dialog.FileName)}.");
        }
        catch (Exception ex)
        {
            Status("Export failed: " + ex.Message);
        }
    }

    private void ImportProfiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title = "Import profiles"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var imported = System.Text.Json.JsonSerializer
                .Deserialize<Dictionary<string, GameProfile>>(System.IO.File.ReadAllText(dialog.FileName));
            if (imported == null || imported.Count == 0)
            {
                Status("That file contains no profiles.");
                return;
            }

            int added = 0, replaced = 0;
            foreach (var (key, profile) in imported)
            {
                if (_settings.Profiles.ContainsKey(key)) replaced++;
                else added++;
                _settings.Profiles[key] = profile;
            }
            SettingsService.Save(_settings);
            RefreshProfiles();
            Status($"Imported {imported.Count} profile(s): {added} new, {replaced} replaced.");
        }
        catch (Exception ex)
        {
            Status("Import failed: " + ex.Message);
        }
    }

    private void ProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not ProfileVm vm) return;
        _settings.Profiles.Remove(vm.Key);
        SettingsService.Save(_settings);
        RefreshProfiles();
        Status($"Profile \"{vm.Key}\" deleted.");
    }

    private void SaveProfile(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return;

        // Prefer the settings that are actually applied; fall back to the UI only when
        // nothing is applied yet (i.e. this save is what starts the session).
        string ratioName;
        double rw, rh;
        bool backdrop, stretch;
        string alignment;

        if (_appliedSettings != null)
        {
            ratioName = _appliedSettings.RatioName;
            rw = _appliedSettings.RatioW;
            rh = _appliedSettings.RatioH;
            backdrop = _appliedSettings.Backdrop;
            stretch = _appliedSettings.Stretch;
            alignment = _appliedSettings.Alignment;
        }
        else
        {
            if (RatioCombo.SelectedItem is not RatioItem item || !TryGetRatio(out rw, out rh)) return;
            ratioName = item.Name;
            backdrop = BackdropCheck.IsChecked == true;
            stretch = StretchCheck.IsChecked == true;
            alignment = SelectedAlignment;
        }

        var profile = new GameProfile
        {
            RatioName = ratioName,
            RatioW = rw,
            RatioH = rh,
            Backdrop = backdrop,
            Stretch = stretch,
            Alignment = alignment,
            // Keep the user's Auto choice across re-saves
            AutoApply = _settings.Profiles.TryGetValue(processName, out var existing) && existing.AutoApply,
            FocusRes = existing?.FocusRes ?? "",
            FocusResRefresh = existing?.FocusResRefresh ?? false,
            FocusResHold = existing?.FocusResHold ?? false,
            ColorEnabled = existing?.ColorEnabled ?? false,
            Color = existing?.Color,
            Overlays = _overlays
                .Where(o => Win32.IsWindow(o.Window.Hwnd))
                .Select(o =>
                {
                    Win32.GetWindowRect(o.Window.Hwnd, out var r);
                    return new OverlaySnapshot
                    {
                        ProcessName = o.Window.ProcessName,
                        Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height,
                        ClickThrough = o.ClickThrough,
                        Opacity = o.Opacity
                    };
                }).ToList()
        };
        _settings.Profiles[processName] = profile;
        SettingsService.Save(_settings);
        RefreshProfiles();
    }

    /// <summary>Re-attach a profile's overlays: find windows by process name, restore position,
    /// topmost and click-through state.</summary>
    private void RestoreProfileOverlays(GameProfile profile, IntPtr targetHwnd)
    {
        if (profile.Overlays.Count == 0) return;

        var open = WindowEnumerator.GetOpenWindows(withIcons: false);
        foreach (var snap in profile.Overlays)
        {
            if (_overlays.Any(o => o.Window.ProcessName.Equals(snap.ProcessName, StringComparison.OrdinalIgnoreCase)))
                continue;
            var match = open.FirstOrDefault(w =>
                w.Hwnd != targetHwnd &&
                w.ProcessName.Equals(snap.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (match == null) continue;

            // Re-fetch the icon for UI display (cheap for one window)
            var entry = new WindowEntry
            {
                Hwnd = match.Hwnd, Title = match.Title, ProcessName = match.ProcessName,
                ProcessId = match.ProcessId, Icon = IconHelper.GetWindowIcon(match.Hwnd, match.ProcessId)
            };
            var overlay = new OverlayEntry(entry);
            Win32.SetWindowPos(match.Hwnd, Win32.HWND_TOPMOST, snap.Left, snap.Top,
                snap.Width, snap.Height, Win32.SWP_NOACTIVATE);
            overlay.ClickThrough = snap.ClickThrough;
            overlay.Opacity = snap.Opacity;
            AttachOverlay(overlay);
        }
    }

    /// <summary>Add an overlay to the live list and persist click-through toggles to the profile.</summary>
    private void AttachOverlay(OverlayEntry overlay)
    {
        // Persist the pre-change style so a crash cannot leave this window stuck
        // topmost / translucent / click-through with no record of how to undo it.
        _controller.TrackOverlay(overlay.Window.ProcessId, overlay.Window.ProcessName,
            overlay.OriginalExStyle);

        overlay.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(OverlayEntry.ClickThrough) or nameof(OverlayEntry.Opacity) &&
                _currentTarget != null)
                SaveProfile(_currentTarget.ProcessName);
        };
        _overlays.Add(overlay);
    }

    /// <summary>Panic restore: undo the fake fullscreen and release every overlay at once.</summary>
    /// <summary>Resolution change or monitor hotplug: refresh the monitor list, and re-fit the
    /// applied game to the new geometry instead of fighting it back into a stale rectangle.</summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            EnsureOnScreen();
            var previous = MonitorCombo.SelectedIndex;
            LoadMonitors();
            if (previous >= 0 && previous < MonitorCombo.Items.Count)
                MonitorCombo.SelectedIndex = previous;

            if (!_controller.IsApplied || _currentTarget == null || _appliedSettings == null)
            {
                UpdatePreview();
                return;
            }

            if (!Win32.IsWindow(_controller.TargetHwnd))
            {
                _controller.Restore();
                _currentTarget = null;
                _appliedSettings = null;
                UpdateActiveFlags();
                return;
            }

            var hMon = Win32.MonitorFromWindow(_controller.TargetHwnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!Win32.GetMonitorInfo(hMon, ref mi)) return;

            try
            {
                _controller.Apply(_controller.TargetHwnd, _currentTarget.ProcessId,
                    _currentTarget.ProcessName, mi.rcMonitor,
                    _appliedSettings.RatioW, _appliedSettings.RatioH,
                    _appliedSettings.Backdrop, _appliedSettings.Alignment,
                    _appliedSettings.Stretch);
                var r = _controller.AppliedRect;
                Status($"Display changed — refitted to {r.Width} × {r.Height}.");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                Status("Could not refit after the display change: " + ex.Message);
            }
            UpdatePreview();
        });
    }

    private void RestoreEverything()
    {
        if (_controller.IsApplied)
            _autoApplyDismissed.Add(_controller.TargetHwnd);
        _controller.Restore();
        _currentTarget = null;
        _appliedSettings = null;

        foreach (var o in _overlays)
            if (Win32.IsWindow(o.Window.Hwnd))
                o.Release();
        _overlays.Clear();

        PanicRestoreColor();

        UpdateActiveFlags();
        UpdateCtButtonVisibility();
        Status("Panic restore: game, overlays and display colour returned to normal.");
    }

    // ===== Overlays =====

    private void SnapTop_Click(object sender, RoutedEventArgs e) => SnapOverlay(sender, top: true);

    private void SnapBottom_Click(object sender, RoutedEventArgs e) => SnapOverlay(sender, top: false);

    private void SnapOverlay(object sender, bool top)
    {
        if ((sender as Button)?.Tag is not OverlayEntry overlay) return;
        if (!_controller.IsApplied)
        {
            Status("Apply fake fullscreen to a game first — there are no letterbox bars to snap into.");
            return;
        }

        var bar = top ? _controller.TopBar : _controller.BottomBar;
        if (bar.Height <= 0)
        {
            Status($"There is no {(top ? "top" : "bottom")} bar with the current ratio and position.");
            return;
        }

        overlay.SnapTo(bar);
        if (_currentTarget != null)
            SaveProfile(_currentTarget.ProcessName);
        Status($"Snapped \"{overlay.Window.Title}\" into the {(top ? "top" : "bottom")} bar ({bar.Width} × {bar.Height}).");
    }

    private void AddOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (WindowList.SelectedItem is not WindowEntry entry)
        {
            Status("Select a window from the list first.");
            return;
        }
        if (_currentTarget?.Hwnd == entry.Hwnd)
        {
            Status("That is the fullscreen target itself — pick a different window to overlay.");
            return;
        }
        if (_overlays.Any(o => o.Window.Hwnd == entry.Hwnd))
        {
            Status("That window is already an overlay.");
            return;
        }

        var overlay = new OverlayEntry(entry);
        overlay.MakeTopmost();
        AttachOverlay(overlay);
        if (_currentTarget != null)
            SaveProfile(_currentTarget.ProcessName);
        Status($"\"{entry.Title}\" is now kept on top. Drag it wherever you want.");
    }

    private void RemoveOverlay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not OverlayEntry overlay) return;
        if (Win32.IsWindow(overlay.Window.Hwnd))
            overlay.Release();
        _overlays.Remove(overlay);
        if (_currentTarget != null)
            SaveProfile(_currentTarget.ProcessName);
    }

    // ===== Focus resolution =====

    // Explorer's Alt+Tab / Task View surfaces take foreground while the user is still choosing;
    // treating them as "focus left the game" would blink the display on every Alt+Tab press.
    private static readonly HashSet<string> SwitcherClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ForegroundStaging", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame",
        "TaskSwitcherWnd", "TaskSwitcherOverlayWnd"
    };

    /// <summary>Focus changes arrive in bursts; settle briefly before touching the display.</summary>
    private void ScheduleFocusRes(int delayMs = 350)
    {
        if (_focusResTimer == null)
        {
            _focusResTimer = new DispatcherTimer();
            _focusResTimer.Tick += (_, _) => { _focusResTimer!.Stop(); EvaluateFocusRes(); };
        }
        _focusResTimer.Stop();
        _focusResTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _focusResTimer.Start();
    }

    /// <summary>Switch the display to the focused game's profile resolution, or back to normal
    /// when the focused window has none.</summary>
    private void EvaluateFocusRes()
    {
        var fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        if (_controller.IsStretched) return; // the Stretch option owns the display mode

        var cls = new System.Text.StringBuilder(64);
        Win32.GetClassName(fg, cls, cls.Capacity);
        if (SwitcherClasses.Contains(cls.ToString())) return;

        if (fg != _focusResNameHwnd)
        {
            _focusResNameHwnd = fg;
            _focusResName = "";
            Win32.GetWindowThreadProcessId(fg, out var pid);
            _focusResPid = pid;
            try { using var p = Process.GetProcessById((int)pid); _focusResName = p.ProcessName; } catch { }
        }

        GameProfile? profile = null;
        if (_focusResName.Length > 0) _settings.Profiles.TryGetValue(_focusResName, out profile);
        bool want = FocusResolutionService.TryParse(profile?.FocusRes, out int w, out int h);

        if (!want && !_focusRes.IsSwitched) return;

        // A held game keeps its resolution while it runs, whatever has focus now
        if (!want && IsFocusResHeld()) return;

        // Never switch twice in quick succession — a mode change can itself shuffle focus
        var since = (DateTime.UtcNow - _lastFocusResSwitch).TotalMilliseconds;
        if (since < 1200) { ScheduleFocusRes((int)(1200 - since) + 50); return; }

        if (want)
        {
            bool was = _focusRes.IsSwitched;
            var error = _focusRes.Enter(fg, w, h);
            if (error != null) { StatusError(error); return; }
            bool hold = _focusRes.IsSwitched && profile is { FocusResHold: true };
            _focusResHoldPid = hold ? _focusResPid : 0;
            _focusResHoldName = hold ? _focusResName : "";
            if (_focusRes.IsSwitched && !was)
            {
                _lastFocusResSwitch = DateTime.UtcNow;
                Status(hold
                    ? $"Focus resolution: {w} × {h} until {_focusResName} closes."
                    : $"Focus resolution: {w} × {h} while {_focusResName} is focused.");
                if (profile is { FocusResRefresh: true })
                    _ = RefreshGameAfterSwitch(fg);
            }
        }
        else
        {
            bool closed = _focusResHoldPid != 0;
            var name = _focusResHoldName;
            _focusResHoldPid = 0;
            _focusResHoldName = "";
            _focusRes.Exit();
            _lastFocusResSwitch = DateTime.UtcNow;
            Status(closed
                ? $"Focus resolution: {name} closed, display back to normal."
                : "Focus resolution: display back to normal.");
        }
    }

    /// <summary>True while the game that switched the display has Hold on and is still running.
    /// Turning Hold off in its profile releases it on the next check.</summary>
    private bool IsFocusResHeld()
    {
        if (_focusResHoldPid == 0) return false;
        if (!_settings.Profiles.TryGetValue(_focusResHoldName, out var p) || !p.FocusResHold)
            return false;
        try
        {
            using var proc = Process.GetProcessById((int)_focusResHoldPid);
            return !proc.HasExited &&
                   string.Equals(proc.ProcessName, _focusResHoldName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; } // process gone
    }

    private bool _refreshingGame;

    /// <summary>Alt+Enter twice: fullscreen off, then on again. Engines that cache the desktop
    /// size re-read it on the way back in. Aborts if the game loses focus, so the keys can
    /// never land in another window.</summary>
    private async Task RefreshGameAfterSwitch(IntPtr game)
    {
        if (_refreshingGame) return;
        _refreshingGame = true;
        try
        {
            await Task.Delay(300);  // let the mode change settle
            if (Win32.GetForegroundWindow() != game) return;
            Win32.SendAltEnter();
            await Task.Delay(350);  // game leaves fullscreen
            if (Win32.GetForegroundWindow() != game) return;
            Win32.SendAltEnter();

            // Verify the game really ended up fullscreen; a swallowed key press leaves it
            // windowed. Poll, and nudge with one more Alt+Enter per failed attempt.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(100);
                    if (IsGameFullscreen(game)) return;
                    if (Win32.GetForegroundWindow() != game) return;
                }
                Win32.SendAltEnter();
            }
            await Task.Delay(800);
            if (!IsGameFullscreen(game) && Win32.GetForegroundWindow() == game)
                Status("Focus resolution: game did not return to fullscreen — press Alt+Enter.");
        }
        finally { _refreshingGame = false; }
    }

    // ===== Alt+Enter: windowed and back =====

    /// <summary>Watches for a real (not injected) Alt+Enter. The key always goes on to the game —
    /// the game does its own windowed switch, the app only gets out of its way.</summary>
    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            if (k.vkCode == 0x0D) // Enter
            {
                if (msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP)
                {
                    _altEnterDown = false;
                }
                else if (msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN &&
                         (k.flags & Win32.LLKHF_ALTDOWN) != 0 &&
                         (k.flags & Win32.LLKHF_INJECTED) == 0 && // our own refresh Alt+Enter
                         !_altEnterDown)                          // key repeat while held
                {
                    _altEnterDown = true;
                    var fg = Win32.GetForegroundWindow();
                    Dispatcher.BeginInvoke(() => OnAltEnter(fg));
                }
            }
        }
        return Win32.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private bool _returningToFullscreen;

    private void OnAltEnter(IntPtr fg)
    {
        if (fg == IntPtr.Zero || _refreshingGame) return;

        if (fg == _windowedHwnd)
        {
            if (!_returningToFullscreen) _ = ReturnToFullscreenAfterAltEnter(fg);
            return;
        }

        bool managed = (_controller.IsApplied && _controller.TargetHwnd == fg) ||
                       (_focusRes.IsSwitched && fg == _focusResNameHwnd);
        if (managed) EnterWindowedByAltEnter(fg);
        else AltEnterLog($"ignored: fg={fg} target={_controller.TargetHwnd} focusRes={_focusRes.IsSwitched} focusResHwnd={_focusResNameHwnd}");
    }

    /// <summary>The game is going windowed: drop the stretch / focus resolution and the
    /// backdrop, and stop re-asserting the borderless style, without restoring our snapshot
    /// over the game's own windowed layout.</summary>
    private async void EnterWindowedByAltEnter(IntPtr hwnd)
    {
        if (!Win32.IsWindow(hwnd)) return;
        _windowedHwnd = hwnd;
        _windowedByUs = false;
        _windowedWasApplied = _controller.IsApplied && _controller.TargetHwnd == hwnd;
        AltEnterLog($"windowed: hwnd={hwnd} applied={_windowedWasApplied} focusRes={_focusRes.IsSwitched}");
        // The game's resolution stays while it runs — windowed included. Only the window
        // handling (border stripping, backdrop) lets go.
        if (_windowedWasApplied)
        {
            _controller.ReleaseKeepDisplayMode();
            _currentTarget = null;
            _appliedSettings = null;
            UpdateActiveFlags();
        }
        Status("Windowed (Alt+Enter), resolution kept. Alt+Enter in the game again for fullscreen.");

        // Many games (Call of Duty among them) ignore Alt+Enter in borderless mode.
        // Give the game a moment to switch on its own; if it did not, make the window ourselves.
        await Task.Delay(700);
        if (_windowedHwnd != hwnd || !Win32.IsWindow(hwnd)) return;
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!Win32.GetMonitorInfo(Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST), ref mi)) return;
        var work = mi.rcWork;
        int w = work.Width * 3 / 4, h = work.Height * 3 / 4;
        int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;

        if ((style & Win32.WS_CAPTION) == Win32.WS_CAPTION)
        {
            // Game went windowed on its own, but some (Call of Duty) size the window to the whole
            // screen, which pushes the title bar off the top — shrink it so the frame shows
            Win32.GetWindowRect(hwnd, out var r);
            bool oversized = r.Top < work.Top || r.Width >= work.Width || r.Height >= work.Height;
            AltEnterLog($"game switched to windowed by itself, rect {r.Left},{r.Top} {r.Width}x{r.Height} oversized={oversized}");
            if (oversized)
            {
                if (Win32.IsZoomed(hwnd)) Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
                Win32.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
            }
            return;
        }

        _windowedSavedStyle = style;
        _windowedByUs = true;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE,
            (style & ~(Win32.WS_MAXIMIZE | Win32.WS_POPUP)) | Win32.WS_OVERLAPPEDWINDOW);
        Win32.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h,
            Win32.SWP_FRAMECHANGED | Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
        AltEnterLog($"made windowed ourselves: style {style:X} -> {Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE):X}, {w}x{h}");
    }

    private bool _windowedByUs;
    private long _windowedSavedStyle;

    /// <summary>Undo our own windowing: the game's borderless style back, covering the monitor.</summary>
    private void UnwindowOurselves(IntPtr hwnd)
    {
        if (!_windowedByUs || !Win32.IsWindow(hwnd)) return;
        _windowedByUs = false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!Win32.GetMonitorInfo(Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST), ref mi)) return;
        var m = mi.rcMonitor;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, _windowedSavedStyle | Win32.WS_VISIBLE);
        Win32.SetWindowPos(hwnd, IntPtr.Zero, m.Left, m.Top, m.Width, m.Height,
            Win32.SWP_FRAMECHANGED | Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
        AltEnterLog("unwindowed ourselves");
    }

    private static void AltEnterLog(string line)
    {
        try
        {
            var path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FakeFullscreen", "altenter.log");
            System.IO.File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Second Alt+Enter: wait for the game to finish its own fullscreen switch, then
    /// put the profile back on it.</summary>
    private async Task ReturnToFullscreenAfterAltEnter(IntPtr hwnd)
    {
        bool ours = _windowedByUs;
        AltEnterLog($"fullscreen: hwnd={hwnd} applied={_windowedWasApplied} ours={ours}");
        UnwindowOurselves(hwnd);

        if (!_windowedWasApplied)
        {
            _windowedHwnd = IntPtr.Zero;
            ScheduleFocusRes(ours ? 150 : 800); // a game switching itself needs a moment first
            Status("Fullscreen again (Alt+Enter).");
            return;
        }

        _returningToFullscreen = true;
        try
        {
            for (int i = 0; i < 16 && !ours; i++)
            {
                await Task.Delay(250);
                if (_windowedHwnd != hwnd || !Win32.IsWindow(hwnd)) return;
                if (Win32.IsWindowVisible(hwnd) && !Win32.IsIconic(hwnd) && IsGameFullscreen(hwnd)) break;
            }

            _windowedHwnd = IntPtr.Zero;
            if (_controller.IsApplied || !Win32.IsWindowVisible(hwnd)) return;

            Win32.GetWindowThreadProcessId(hwnd, out var pid);
            string name = "";
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { }
            if (name.Length == 0 || !_settings.Profiles.TryGetValue(name, out var profile)) return;

            if (ApplyProfileToWindow(hwnd, pid, name, profile, out var error))
                Status($"Fullscreen again (Alt+Enter): {name} profile re-applied.");
            else
                StatusError($"Alt+Enter: re-applying {name} failed: {error}");
        }
        finally { _returningToFullscreen = false; }
    }

    /// <summary>Borderless fullscreen = no caption and the window covers its whole monitor.</summary>
    private static bool IsGameFullscreen(IntPtr hwnd)
    {
        if ((Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE) & Win32.WS_CAPTION) == Win32.WS_CAPTION)
            return false;
        if (!Win32.GetWindowRect(hwnd, out var r)) return false;
        var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        var mon = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        if (!Win32.GetMonitorInfo(mon, ref mi)) return false;
        return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top &&
               r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
    }

    // ===== Watcher =====

    private void Watcher_Tick(object? sender, EventArgs e)
    {
        // Self-heal: if something (e.g. a tiling WM) force-showed our native window while
        // WPF thinks it is hidden, the client area renders black — re-sync by showing properly
        if (_ownHandle != IntPtr.Zero && Visibility != Visibility.Visible &&
            Win32.IsWindowVisible(_ownHandle))
        {
            ShowFromTray();
        }

        if (KeepAppliedCheck.IsChecked == true)
            _controller.Reassert();

        UpdateBackdropForFocus();
        if (_focusResTimer is not { IsEnabled: true }) EvaluateFocusRes();
        EvaluateColor(); // re-asserts a game's colour if a mode switch reset it

        for (int i = _overlays.Count - 1; i >= 0; i--)
        {
            var o = _overlays[i];
            if (!Win32.IsWindow(o.Window.Hwnd))
                _overlays.RemoveAt(i);
            else
                o.EnsureTopmost();
        }

        _autoApplyDismissed.RemoveWhere(h => !Win32.IsWindow(h));
        if (_windowedHwnd != IntPtr.Zero && !Win32.IsWindow(_windowedHwnd))
        {
            _windowedHwnd = IntPtr.Zero;
            _controller.EndDetachedStretch(); // game closed while windowed: normal mode back
        }

        // Re-attach profile overlays whose app started after the game (every 5th tick,
        // only while one is actually missing)
        _watchTicks++;
        if (_watchTicks % 5 == 0 && _controller.IsApplied && _currentTarget != null &&
            _settings.Profiles.TryGetValue(_currentTarget.ProcessName, out var prof) &&
            prof.Overlays.Any(s => !_overlays.Any(o =>
                o.Window.ProcessName.Equals(s.ProcessName, StringComparison.OrdinalIgnoreCase))))
        {
            RestoreProfileOverlays(prof, _controller.TargetHwnd);
        }

        UpdatePreview();
    }

    private void UpdateBackdropForFocus()
    {
        _controller.UpdateBackdropVisibility(fg => _overlays.Any(o => o.Window.Hwnd == fg));
        UpdateOverlaySuspension();
        UpdateCtButtonVisibility();
    }

    /// <summary>Click-through only makes sense while you are actually in the game. Whenever the
    /// game is not the foreground window — alt-tabbed away, minimised, or closed — click-through
    /// is suspended so the overlay is a normal clickable window again. Without this an overlay
    /// could be left permanently unclickable with the toggle out of reach.</summary>
    private void UpdateOverlaySuspension()
    {
        bool gameFocused = _controller.IsApplied &&
                           Win32.IsWindow(_controller.TargetHwnd) &&
                           Win32.GetForegroundWindow() == _controller.TargetHwnd;

        foreach (var o in _overlays)
            o.Suspended = !gameFocused;
    }

    // ===== Floating click-through toggle =====

    private OverlayToggleWindow EnsureCtButton()
    {
        if (_ctButton == null)
        {
            // Clamp the saved position back into the visible desktop in case the
            // monitor layout changed since it was saved
            var left = Math.Max(SystemParameters.VirtualScreenLeft,
                Math.Min(_settings.CtButtonLeft,
                    SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 60));
            var top = Math.Max(SystemParameters.VirtualScreenTop,
                Math.Min(_settings.CtButtonTop,
                    SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 30));
            _ctButton = new OverlayToggleWindow { Left = left, Top = top };
            _ctButton.Toggled += ToggleAllClickThrough;
            _ctButton.Moved += (l, t) =>
            {
                _settings.CtButtonLeft = l;
                _settings.CtButtonTop = t;
                _settings.CtButtonUserPlaced = true; // your placement wins over auto-parking
                SettingsService.Save(_settings);
            };
        }
        return _ctButton;
    }

    /// <summary>The pill is nearly transparent, so sitting over game content makes it impossible
    /// to find. If its saved spot overlaps the game, move it into a letterbox bar instead.</summary>
    private void ParkCtButtonOffGame(OverlayToggleWindow btn)
    {
        if (!_controller.IsApplied) return;
        if (_settings.CtButtonUserPlaced) return; // deliberately positioned — never move it

        var dpi = VisualTreeHelper.GetDpi(this);
        var game = _controller.AppliedRect;
        double gl = game.Left / dpi.DpiScaleX, gt = game.Top / dpi.DpiScaleY;
        double gr = game.Right / dpi.DpiScaleX, gb = game.Bottom / dpi.DpiScaleY;

        bool overlapsGame = btn.Left + OverlayToggleWindow.PillWidth > gl && btn.Left < gr &&
                            btn.Top + OverlayToggleWindow.PillHeight > gt && btn.Top < gb;
        if (!overlapsGame) return;

        var bar = _controller.TopBar.Height > 0 ? _controller.TopBar : _controller.BottomBar;
        if (bar.Height <= 0) return; // pillarboxed or exact fit — nowhere better to put it

        var pillPx = OverlayToggleWindow.PillHeight * dpi.DpiScaleY;
        btn.Left = bar.Left / dpi.DpiScaleX + 8;
        btn.Top = (bar.Top + Math.Max(0, (bar.Height - pillPx) / 2)) / dpi.DpiScaleY;
        _settings.CtButtonLeft = btn.Left;
        _settings.CtButtonTop = btn.Top;
        SettingsService.Save(_settings);
    }

    private void ResetCtButton_Click(object sender, RoutedEventArgs e)
    {
        var btn = EnsureCtButton();
        btn.Left = 16;
        btn.Top = 16;
        _settings.CtButtonUserPlaced = false; // reset re-enables auto-parking
        ParkCtButtonOffGame(btn);
        _settings.CtButtonLeft = btn.Left;
        _settings.CtButtonTop = btn.Top;
        SettingsService.Save(_settings);

        if (btn.IsVisible)
            Status($"Click-through pill moved to {btn.Left:0}, {btn.Top:0}.");
        else
            Status($"Pill position reset to {btn.Left:0}, {btn.Top:0}. It appears once a game is applied with at least one overlay, and is faint until you hover it.");
    }

    private void ToggleAllClickThrough()
    {
        if (_overlays.Count == 0) return;
        bool turnOn = _overlays.Any(o => !o.ClickThrough);
        foreach (var o in _overlays)
            o.ClickThrough = turnOn;
        _ctButton?.SetState(turnOn);
        Status(turnOn ? "Overlays: click-through ON — clicks pass to the game."
                      : "Overlays: click-through OFF — overlays take the mouse again.");
    }

    /// <summary>Pill is visible only while a game is applied AND focused (same rule as the
    /// backdrop) and at least one overlay exists.</summary>
    private void UpdateCtButtonVisibility()
    {
        bool show = _controller.IsApplied && _overlays.Count > 0 &&
                    Win32.IsWindow(_controller.TargetHwnd);
        if (show)
        {
            var fg = Win32.GetForegroundWindow();
            show = fg == _controller.TargetHwnd || _overlays.Any(o => o.Window.Hwnd == fg);
        }

        // Always keep the pill reachable while click-through is switched on, even with the
        // game gone or unfocused — otherwise the only way to turn it off is Task Manager.
        if (!show && _overlays.Any(o => o.ClickThrough))
            show = true;

        if (show)
        {
            var btn = EnsureCtButton();
            if (!btn.IsVisible)
            {
                btn.SetState(_overlays.All(o => o.ClickThrough));
                btn.Show();
                ParkCtButtonOffGame(btn);
            }
        }
        else if (_ctButton?.IsVisible == true)
        {
            _ctButton.Hide();
        }
    }

    // ===== Tray =====

    private class DarkColorTable : WinForms.ProfessionalColorTable
    {
        private static readonly System.Drawing.Color Bg = System.Drawing.Color.FromArgb(0, 0, 0);
        private static readonly System.Drawing.Color Hover = System.Drawing.Color.FromArgb(21, 21, 21);
        private static readonly System.Drawing.Color Border = System.Drawing.Color.FromArgb(46, 46, 46);

        public override System.Drawing.Color ToolStripDropDownBackground => Bg;
        public override System.Drawing.Color ImageMarginGradientBegin => Bg;
        public override System.Drawing.Color ImageMarginGradientMiddle => Bg;
        public override System.Drawing.Color ImageMarginGradientEnd => Bg;
        public override System.Drawing.Color MenuItemSelected => Hover;
        public override System.Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override System.Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override System.Drawing.Color MenuItemBorder => Border;
        public override System.Drawing.Color MenuBorder => Border;
        public override System.Drawing.Color SeparatorDark => Border;
        public override System.Drawing.Color SeparatorLight => Border;
    }

    private void SetupTray()
    {
        var menu = new WinForms.ContextMenuStrip
        {
            Renderer = new WinForms.ToolStripProfessionalRenderer(new DarkColorTable()),
            BackColor = System.Drawing.Color.FromArgb(0, 0, 0),
            ForeColor = System.Drawing.Color.FromArgb(245, 245, 245),
            ShowImageMargin = false
        };
        menu.Items.Add("Open FakeFullscreen", null, (_, _) => ShowFromTray());
        menu.Items.Add("Restore everything", null, (_, _) => RestoreEverything());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) =>
        {
            _exitRequested = true;
            Close();
        });

        System.Drawing.Icon? icon = null;
        try
        {
            if (Environment.ProcessPath is { } exe)
                icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch { }

        _tray = new WinForms.NotifyIcon
        {
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = menu
        };
        UpdateTrayText();
        _tray.DoubleClick += (_, _) => ShowFromTray();
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left)
                ShowFromTray();
        };
    }

    private void UpdateTrayText()
    {
        if (_tray == null) return;
        var text = $"FakeFullscreen — {_settings.HotkeyDisplay} toggles the focused window";
        _tray.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon caps tooltip length
    }

    private void ShowFromTray()
    {
        // Cancel a hotkey capture that may have been left hanging when the window was hidden
        if (_capturingHotkey)
            EndHotkeyCapture("Hotkey change cancelled.");

        // Drop the tool-window flag added while hidden so we appear in taskbar/alt-tab again
        if (_ownHandle != IntPtr.Zero)
        {
            var ex = Win32.GetWindowLongPtr(_ownHandle, Win32.GWL_EXSTYLE);
            Win32.SetWindowLongPtr(_ownHandle, Win32.GWL_EXSTYLE, ex & ~Win32.WS_EX_TOOLWINDOW);
        }

        // Normalize BEFORE showing — Show() on a minimized window paints a stale
        // black surface under tiling window managers
        WindowState = WindowState.Normal;
        EnsureOnScreen();
        Show();

        // Activate() alone is unreliable from a tray click — bounce Topmost to force foreground
        Topmost = true;
        Activate();
        Topmost = false;
        Focus();

        // Nudge the render pipeline in case the surface came back stale
        InvalidateVisual();
    }

    // Window size from MainWindow.xaml, in DIPs — what a re-centered window gets back.
    private const double DesignWidth = 980, DesignHeight = 680;

    /// <summary>Bring our own window back inside the monitor's work area when any part of it
    /// is off-screen. Run-at-startup creates the window ~15 s after boot, often while the
    /// display is still in a low boot mode (640×480): CenterScreen then puts a 980×680 window
    /// at -170,-100, title bar off the top, and nothing ever moved it back — so the window
    /// opened pinned at the top-left and could not be dragged. GlazeWM ignores this process,
    /// so it does not fix the position either.</summary>
    private void EnsureOnScreen()
    {
        if (_ownHandle == IntPtr.Zero || WindowState != WindowState.Normal) return;
        if (!Win32.GetWindowRect(_ownHandle, out var r)) return;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!Win32.GetMonitorInfo(Win32.MonitorFromWindow(_ownHandle, Win32.MONITOR_DEFAULTTONEAREST), ref mi)) return;
        var work = mi.rcWork;
        if (r.Left >= work.Left && r.Top >= work.Top && r.Right <= work.Right && r.Bottom <= work.Bottom) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        int w = Math.Min((int)Math.Round(DesignWidth * dpi.DpiScaleX), work.Width);
        int h = Math.Min((int)Math.Round(DesignHeight * dpi.DpiScaleY), work.Height);
        int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;
        Win32.SetWindowPos(_ownHandle, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    private void HideToTray()
    {
        Hide();
        // Reset state while hidden so the next Show() starts from a clean Normal state
        WindowState = WindowState.Normal;

        // Tag as tool window while hidden — tiling window managers (GlazeWM etc.) ignore
        // tool windows, so they won't force-show the native window behind WPF's back
        // (that mismatch renders as an unpainted black ghost window)
        if (_ownHandle != IntPtr.Zero)
        {
            var ex = Win32.GetWindowLongPtr(_ownHandle, Win32.GWL_EXSTYLE);
            Win32.SetWindowLongPtr(_ownHandle, Win32.GWL_EXSTYLE, ex | Win32.WS_EX_TOOLWINDOW);
        }

        if (!_balloonShown)
        {
            _balloonShown = true;
            _tray?.ShowBalloonTip(1500, "FakeFullscreen",
                $"Still running in the tray. {_settings.HotkeyDisplay} toggles the focused window.",
                WinForms.ToolTipIcon.Info);
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
            HideToTray();
    }

    // ===== Misc =====

    private static bool IsRunningAsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void Status(string text) => StatusText.Text = text;

    /// <summary>Status text is invisible while hidden in the tray, so failures also raise a balloon.</summary>
    private void StatusError(string text)
    {
        StatusText.Text = text;
        if (!IsVisible)
            _tray?.ShowBalloonTip(4000, "FakeFullscreen", text, WinForms.ToolTipIcon.Warning);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window must not end a gaming session — only tray Exit really quits.
        if (!_exitRequested)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _watcher.Stop();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _focusRes.Exit();
        ShutdownColor();
        _controller.Restore();
        foreach (var o in _overlays)
            if (Win32.IsWindow(o.Window.Hwnd))
                o.Release();

        if (_ctButton != null)
        {
            _settings.CtButtonLeft = _ctButton.Left;
            _settings.CtButtonTop = _ctButton.Top;
            SettingsService.Save(_settings);
            _ctButton.Close();
        }
        var ownHandle = new WindowInteropHelper(this).Handle;
        Win32.UnregisterHotKey(ownHandle, HotkeyId);
        Win32.UnregisterHotKey(ownHandle, PanicHotkeyId);
        if (_keyboardHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_foregroundHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        base.OnClosing(e);
    }
}
