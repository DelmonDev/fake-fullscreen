using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FakeFullscreen.Models;
using FakeFullscreen.Native;
using FakeFullscreen.Services;
using WinForms = System.Windows.Forms;

namespace FakeFullscreen;

/// <summary>Per-game display colour (saturation etc.) through the AMD driver — VibranceGUI's
/// idea built into the profile system. The game's colour is on the display while it holds
/// focus; the desktop colour is restored everywhere else.</summary>
public partial class MainWindow
{
    private record ColorTargetItem(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private const string DesktopKey = "";

    private AmdColorService? _color;
    private readonly Dictionary<ColorKind, (Slider Slider, TextBlock Value, ColorRange Range)> _colorRows = new();
    private bool _loadingColorUi;
    private DispatcherTimer? _colorSaveTimer;
    private IntPtr _colorNameHwnd;
    private string _colorName = "";

    // Panic restore wins over the focused game's colour until focus moves elsewhere
    private IntPtr _colorPanicHwnd;

    private void InitColor()
    {
        _color = new AmdColorService();
        if (!_color.IsAvailable)
        {
            ColorUnavailableText.Text = "Colour control is unavailable: " + _color.Error;
            ColorUnavailableText.Visibility = Visibility.Visible;
            ColorPanel.Visibility = Visibility.Collapsed;
            ColorFooter.Visibility = Visibility.Collapsed;
            return;
        }

        var first = _color.Displays[0];
        if (_settings.DesktopColor == null)
        {
            // First run: whatever the driver shows now is the user's own desktop look
            var desktop = new ColorSettings();
            foreach (var kind in AmdColorService.AllKinds)
                if (_color.GetRange(first, kind) is { } r)
                    desktop.Set(kind, r.Current);
            _settings.DesktopColor = desktop;
            SettingsService.Save(_settings);
        }

        foreach (var kind in _color.SupportedKinds(first))
        {
            if (_color.GetRange(first, kind) is not { } range) continue;
            ColorSliders.Children.Add(BuildColorRow(kind, range));
        }

        RefreshColorTargets();
    }

    private FrameworkElement BuildColorRow(ColorKind kind, ColorRange range)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

        var label = new TextBlock
        {
            Text = kind.ToString().ToUpperInvariant(),
            Style = (Style)FindResource("MonoDim"),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = range.Min,
            Maximum = AmdColorService.MaxFor(kind, range),
            TickFrequency = Math.Max(1, range.Step),
            IsSnapToTickEnabled = true,
            SmallChange = Math.Max(1, range.Step),
            LargeChange = Math.Max(1, range.Step) * 10,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = kind,
            ToolTip = $"Driver default {FormatColor(kind, range.Default)} · double-click the value to reset" +
                      (AmdColorService.MaxFor(kind, range) > range.Max
                          ? $"\nPast {FormatColor(kind, range.Max)} is beyond the driver's own range"
                          : "")
        };
        var value = new TextBlock
        {
            Style = (Style)FindResource("MonoDim"),
            Foreground = (System.Windows.Media.Brush)FindResource("FgBrush"),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Background = System.Windows.Media.Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        value.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) slider.Value = range.Default;
        };
        slider.ValueChanged += ColorSlider_ValueChanged;

        Grid.SetColumn(label, 0);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(value, 2);
        grid.Children.Add(label);
        grid.Children.Add(slider);
        grid.Children.Add(value);
        _colorRows[kind] = (slider, value, range);
        return grid;
    }

    /// <summary>Value readout; red past the driver's reported maximum.</summary>
    private void ShowColorValue(ColorKind kind, int v)
    {
        var row = _colorRows[kind];
        row.Value.Text = FormatColor(kind, v);
        row.Value.Foreground = (System.Windows.Media.Brush)FindResource(
            v > row.Range.Max ? "DangerBrush" : "FgBrush");
    }

    private static string FormatColor(ColorKind kind, int v) => kind switch
    {
        ColorKind.Temperature => $"{v}K",
        ColorKind.Brightness or ColorKind.Hue => v > 0 ? $"+{v}" : v.ToString(),
        _ => $"{v}%"
    };

    // ===== Editing target =====

    private string ColorEditKey => (ColorTargetCombo.SelectedItem as ColorTargetItem)?.Key ?? DesktopKey;

    /// <summary>Values the sliders show for the current target (a game without its own colour
    /// yet shows the desktop colour it would start from).</summary>
    private ColorSettings EditedColor()
    {
        var desktop = _settings.DesktopColor ??= new ColorSettings();
        if (ColorEditKey == DesktopKey) return desktop;
        return _settings.Profiles.TryGetValue(ColorEditKey, out var p) && p.Color != null ? p.Color : desktop;
    }

    private void RefreshColorTargets()
    {
        if (_color is not { IsAvailable: true }) return;
        var keep = ColorEditKey;
        var items = new List<ColorTargetItem> { new(DesktopKey, "Desktop — no colour game focused") };
        items.AddRange(_settings.Profiles.Keys
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(k => new ColorTargetItem(k, k + (_settings.Profiles[k].ColorEnabled ? "  · on" : ""))));

        _loadingColorUi = true;
        try
        {
            ColorTargetCombo.ItemsSource = items;
            ColorTargetCombo.SelectedItem = items.FirstOrDefault(i => i.Key.Equals(keep, StringComparison.OrdinalIgnoreCase))
                                            ?? items[0];
        }
        finally { _loadingColorUi = false; }
        LoadColorIntoUi();
    }

    private void LoadColorIntoUi()
    {
        _loadingColorUi = true;
        try
        {
            var c = EditedColor();
            foreach (var (kind, row) in _colorRows)
            {
                row.Slider.Value = c.Get(kind);
                ShowColorValue(kind, c.Get(kind));
            }

            bool isGame = ColorEditKey != DesktopKey;
            ColorEnabledCheck.Visibility = isGame ? Visibility.Visible : Visibility.Collapsed;
            ColorEnabledCheck.IsChecked = isGame &&
                                          _settings.Profiles.TryGetValue(ColorEditKey, out var p) && p.ColorEnabled;
        }
        finally { _loadingColorUi = false; }
    }

    private void ColorTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true; // keep it from bubbling to the TabControl handler
        if (_loadingColorUi) return;
        LoadColorIntoUi();
        EvaluateColor();
    }

    private void ColorEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingColorUi) return;
        if (!_settings.Profiles.TryGetValue(ColorEditKey, out var p)) return;
        p.ColorEnabled = ColorEnabledCheck.IsChecked == true;
        p.Color ??= (_settings.DesktopColor ?? new ColorSettings()).Clone();
        SettingsService.Save(_settings);
        RefreshProfiles();
        EvaluateColor();
    }

    private void ColorSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingColorUi || sender is not Slider { Tag: ColorKind kind }) return;
        int v = (int)Math.Round(e.NewValue);

        ColorSettings target;
        if (ColorEditKey == DesktopKey)
        {
            target = _settings.DesktopColor ??= new ColorSettings();
        }
        else if (_settings.Profiles.TryGetValue(ColorEditKey, out var p))
        {
            p.Color ??= (_settings.DesktopColor ?? new ColorSettings()).Clone();
            target = p.Color;
            if (!p.ColorEnabled)
            {
                // Tuning a game's colour means you want it — switch it on
                p.ColorEnabled = true;
                _loadingColorUi = true;
                ColorEnabledCheck.IsChecked = true;
                _loadingColorUi = false;
                _colorProfilesChanged = true;
            }
        }
        else return;

        target.Set(kind, v);
        ShowColorValue(kind, v);
        ScheduleColorSave();
        EvaluateColor();
    }

    private bool _colorProfilesChanged;

    /// <summary>Slider drags fire many times a second — write settings once they settle.</summary>
    private void ScheduleColorSave()
    {
        if (_colorSaveTimer == null)
        {
            _colorSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _colorSaveTimer.Tick += (_, _) =>
            {
                _colorSaveTimer!.Stop();
                SettingsService.Save(_settings);
                if (_colorProfilesChanged)
                {
                    _colorProfilesChanged = false;
                    RefreshProfiles();
                }
            };
        }
        _colorSaveTimer.Stop();
        _colorSaveTimer.Start();
    }

    private void ColorReset_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (_, row) in _colorRows)
            row.Slider.Value = row.Range.Default; // each change routes through ValueChanged
        Status("Colour sliders reset to the driver's neutral values.");
    }

    private void ColorAddWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowList.SelectedItem is not WindowEntry entry || entry.ProcessName.Length == 0)
        {
            Status("Select a window in the list first, then add it here.");
            return;
        }

        if (!_settings.Profiles.ContainsKey(entry.ProcessName))
        {
            // Same fullscreen settings a hotkey press would save; colour is the point here
            var profile = CaptureUiSettings() ?? new GameProfile
            {
                RatioName = "21:9", RatioW = 2560, RatioH = 1080
            };
            profile.Color = (_settings.DesktopColor ?? new ColorSettings()).Clone();
            _settings.Profiles[entry.ProcessName] = profile;
            SettingsService.Save(_settings);
        }

        RefreshProfiles();
        ColorTargetCombo.SelectedItem = ((IEnumerable<ColorTargetItem>)ColorTargetCombo.ItemsSource)
            .FirstOrDefault(i => i.Key.Equals(entry.ProcessName, StringComparison.OrdinalIgnoreCase));
        Status($"Editing colour for {entry.ProcessName}. Move a slider to switch it on.");
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Inner lists and combos bubble SelectionChanged up to here — only react to tabs
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
        EvaluateColor();
    }

    // ===== Engine =====

    /// <summary>Decide what colour the display should show right now and put it there.</summary>
    private void EvaluateColor()
    {
        if (_color is not { IsAvailable: true } || _settings.DesktopColor is not { } desktop) return;

        var fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        if (_colorPanicHwnd != IntPtr.Zero && fg != _colorPanicHwnd) _colorPanicHwnd = IntPtr.Zero;

        // Live preview: editing in our own window shows the values under edit
        if (fg == _ownHandle)
        {
            if (IsVisible && ReferenceEquals(MainTabs.SelectedItem, ColorTab))
            {
                ApplyColor(EditedColor(), null, desktop);
                return;
            }
            RestoreDesktopColor();
            return;
        }

        var cls = new System.Text.StringBuilder(64);
        Win32.GetClassName(fg, cls, cls.Capacity);
        if (SwitcherClasses.Contains(cls.ToString())) return; // mid Alt+Tab — don't flicker

        if (fg != _colorNameHwnd)
        {
            _colorNameHwnd = fg;
            _colorName = "";
            Win32.GetWindowThreadProcessId(fg, out var pid);
            try { using var p = Process.GetProcessById((int)pid); _colorName = p.ProcessName; } catch { }
        }

        if (_colorPanicHwnd == IntPtr.Zero && _colorName.Length > 0 &&
            _settings.Profiles.TryGetValue(_colorName, out var profile) &&
            profile is { ColorEnabled: true, Color: { } gameColor })
        {
            string? device = null;
            try { device = WinForms.Screen.FromHandle(fg).DeviceName; } catch { }
            ApplyColor(gameColor, device, desktop);
            return;
        }

        RestoreDesktopColor();
    }

    /// <summary>Put the desktop colour back, but only if we changed it — otherwise leave the
    /// driver alone so colour changes made in Adrenalin are respected.</summary>
    private void RestoreDesktopColor()
    {
        if (!_settings.ColorDirty || _color is not { IsAvailable: true } ||
            _settings.DesktopColor is not { } desktop) return;
        ApplyColor(desktop, null, desktop);
    }

    /// <summary>Show <paramref name="target"/> on the display matching <paramref name="device"/>
    /// (all displays when null) and the desktop colour on the rest. Only values that differ
    /// from the driver's current ones are written, so calling this every tick is cheap and
    /// re-applies the colour if a mode switch reset it.</summary>
    private void ApplyColor(ColorSettings target, string? device, ColorSettings desktop)
    {
        if (_color == null) return;
        var targeted = _color.Resolve(device).ToHashSet();
        bool dirty = false, failed = false;

        foreach (var d in _color.Displays)
        {
            var values = targeted.Contains(d) ? target : desktop;
            foreach (var kind in _colorRows.Keys)
            {
                if (!_color.Set(d, kind, values.Get(kind))) failed = true;
                if (values.Get(kind) != desktop.Get(kind)) dirty = true;
            }
        }

        if (dirty != _settings.ColorDirty)
        {
            _settings.ColorDirty = dirty;
            SettingsService.Save(_settings);
        }
        if (failed && !_colorFailReported)
        {
            _colorFailReported = true;
            StatusError("The AMD driver refused a colour change — check Adrenalin → Display → Custom Color.");
        }
    }

    private bool _colorFailReported;

    /// <summary>Panic hotkey / tray: back to the desktop colour, even with the game focused.</summary>
    private void PanicRestoreColor()
    {
        _colorPanicHwnd = Win32.GetForegroundWindow();
        if (_color is { IsAvailable: true } && _settings.DesktopColor is { } desktop)
            ApplyColor(desktop, null, desktop);
    }

    private void ShutdownColor()
    {
        _colorSaveTimer?.Stop();
        RestoreDesktopColor();
        _color?.Dispose();
        _color = null;
    }
}
