using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

public class SavedWindowState
{
    public uint ProcessId { get; set; }
    public string ProcessName { get; set; } = "";
    public long Style { get; set; }
    public long ExStyle { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool WasMaximized { get; set; }

    /// <summary>Overlays altered while this target was applied, so a crash can be undone.</summary>
    public List<SavedOverlayState> Overlays { get; set; } = new();
}

public class SavedOverlayState
{
    public uint ProcessId { get; set; }
    public string ProcessName { get; set; } = "";
    public long ExStyle { get; set; }
}

/// <summary>
/// Applies/restores fake fullscreen on a target window and persists the
/// original state to disk so a crash never leaves the window mangled.
/// </summary>
public class FullscreenController
{
    private static readonly string StateDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FakeFullscreen");
    private static readonly string StateFile = Path.Combine(StateDir, "restore-state.json");

    private BackdropWindow? _backdrop;

    public IntPtr TargetHwnd { get; private set; }
    public SavedWindowState? Saved { get; private set; }
    public RECT AppliedRect { get; private set; }
    public RECT MonitorRect { get; private set; }
    public bool IsApplied => TargetHwnd != IntPtr.Zero;

    /// <summary>Letterbox bar above the game (height 0 when the game reaches the top edge).</summary>
    public RECT TopBar => new()
    {
        Left = MonitorRect.Left,
        Top = MonitorRect.Top,
        Right = MonitorRect.Right,
        Bottom = AppliedRect.Top
    };

    /// <summary>Letterbox bar below the game (height 0 when the game reaches the bottom edge).</summary>
    public RECT BottomBar => new()
    {
        Left = MonitorRect.Left,
        Top = AppliedRect.Bottom,
        Right = MonitorRect.Right,
        Bottom = MonitorRect.Bottom
    };

    private const long StripStyles = Win32.WS_CAPTION | Win32.WS_THICKFRAME |
        Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU;

    /// <summary>Largest rect with the given ratio inside the monitor (physical px).
    /// Alignment controls the letterboxed axis: Center, Top (bars below), Bottom (bars above).</summary>
    public static RECT ComputeTargetRect(RECT monitor, double ratioW, double ratioH,
        string alignment = "Center")
    {
        double ratio = ratioW / ratioH;
        int mw = monitor.Width, mh = monitor.Height;

        int w, h;
        if ((double)mw / mh >= ratio)
        {
            h = mh;
            w = (int)Math.Round(mh * ratio);
        }
        else
        {
            w = mw;
            h = (int)Math.Round(mw / ratio);
        }

        int x = monitor.Left + (mw - w) / 2;
        int y = alignment switch
        {
            "Top" => monitor.Top,
            "Bottom" => monitor.Top + (mh - h),
            _ => monitor.Top + (mh - h) / 2
        };
        return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    /// <summary>Heuristic: window already covers the monitor with no caption — likely borderless
    /// or exclusive fullscreen. Used to warn the user before applying.</summary>
    public static bool LooksFullscreenAlready(IntPtr hwnd, RECT monitor)
    {
        if (!Win32.GetWindowRect(hwnd, out var rect)) return false;
        var style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
        return (style & Win32.WS_CAPTION) == 0 &&
               rect.Left <= monitor.Left && rect.Top <= monitor.Top &&
               rect.Right >= monitor.Right && rect.Bottom >= monitor.Bottom;
    }

    // ===== Stretch: temporary display-mode switch =====

    /// <summary>Display device whose mode we switched for stretching; null when not stretched.</summary>
    private string? _stretchDevice;
    public bool IsStretched => _stretchDevice != null;

    private static RECT? DeviceRect(string device)
    {
        var dm = Win32.NewDevMode();
        if (!Win32.EnumDisplaySettings(device, Win32.ENUM_CURRENT_SETTINGS, ref dm)) return null;
        return new RECT
        {
            Left = dm.dmPositionX,
            Top = dm.dmPositionY,
            Right = dm.dmPositionX + (int)dm.dmPelsWidth,
            Bottom = dm.dmPositionY + (int)dm.dmPelsHeight
        };
    }

    /// <summary>Switch the monitor to a real display mode with the requested ratio so the GPU
    /// stretches it across the whole panel. Borderless games never change the display mode
    /// themselves, so driver "full panel" scaling otherwise has nothing to act on.
    /// The mode is set with CDS_FULLSCREEN: temporary, never written to the registry, and
    /// Windows reverts it by itself if this process dies. Returns the new monitor rect.</summary>
    private RECT EnterStretch(RECT monitor, double ratioW, double ratioH)
    {
        if (_stretchDevice != null)
            return DeviceRect(_stretchDevice) ?? monitor;

        var want = ComputeTargetRect(monitor, ratioW, ratioH);
        if (want.Width == monitor.Width && want.Height == monitor.Height)
            return monitor; // ratio already fills the monitor — nothing to stretch

        var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>(), szDevice = "" };
        var hMon = Win32.MonitorFromRect(ref monitor, Win32.MONITOR_DEFAULTTONEAREST);
        if (!Win32.GetMonitorInfo(hMon, ref mi) || string.IsNullOrEmpty(mi.szDevice))
            throw new InvalidOperationException("Stretch: could not resolve the display device.");
        string device = mi.szDevice;

        var current = Win32.NewDevMode();
        Win32.EnumDisplaySettings(device, Win32.ENUM_CURRENT_SETTINGS, ref current);

        // Candidate modes: same ratio, no larger than the monitor.
        double ratio = ratioW / ratioH;
        var modes = new List<Win32.DEVMODE>();
        for (int i = 0; ; i++)
        {
            var dm = Win32.NewDevMode();
            if (!Win32.EnumDisplaySettings(device, i, ref dm)) break;
            if (dm.dmPelsWidth > monitor.Width || dm.dmPelsHeight > monitor.Height) continue;
            if (dm.dmBitsPerPel != current.dmBitsPerPel) continue;
            if (Math.Abs((double)dm.dmPelsWidth / dm.dmPelsHeight - ratio) > 0.01) continue;
            modes.Add(dm);
        }
        if (modes.Count == 0)
            throw new InvalidOperationException(
                $"Stretch: the display has no mode with that ratio (wanted about {want.Width} × {want.Height}). " +
                "Add it as a custom resolution in the GPU control panel first.");

        // Exact size first, else the largest; then the current refresh rate, else the highest.
        var best = modes
            .OrderByDescending(m => m.dmPelsWidth == want.Width && m.dmPelsHeight == want.Height)
            .ThenByDescending(m => (long)m.dmPelsWidth * m.dmPelsHeight)
            .ThenByDescending(m => m.dmDisplayFrequency == current.dmDisplayFrequency)
            .ThenByDescending(m => m.dmDisplayFrequency)
            .ThenByDescending(m => m.dmDisplayFixedOutput == Win32.DMDFO_STRETCH)
            .First();

        // Ask for stretch explicitly; fall back to the driver's default scaling if refused.
        var stretched = best;
        stretched.dmDisplayFixedOutput = Win32.DMDFO_STRETCH;
        stretched.dmFields |= Win32.DM_DISPLAYFIXEDOUTPUT;
        int rc = Win32.ChangeDisplaySettingsEx(device, ref stretched, IntPtr.Zero, Win32.CDS_FULLSCREEN, IntPtr.Zero);
        if (rc != Win32.DISP_CHANGE_SUCCESSFUL)
            rc = Win32.ChangeDisplaySettingsEx(device, ref best, IntPtr.Zero, Win32.CDS_FULLSCREEN, IntPtr.Zero);
        if (rc != Win32.DISP_CHANGE_SUCCESSFUL)
            throw new InvalidOperationException(
                $"Stretch: switching to {best.dmPelsWidth} × {best.dmPelsHeight} failed (code {rc}).");

        _stretchDevice = device;
        return DeviceRect(device) ?? monitor;
    }

    /// <summary>Put the display back on its normal mode. Returns the restored monitor rect.</summary>
    private RECT? ExitStretch()
    {
        if (_stretchDevice == null) return null;
        var device = _stretchDevice;
        _stretchDevice = null;
        Win32.ChangeDisplaySettingsEx(device, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        return DeviceRect(device);
    }

    public void Apply(IntPtr hwnd, uint pid, string processName, RECT monitor,
        double ratioW, double ratioH, bool useBackdrop, string alignment = "Center",
        bool stretch = false)
    {
        // Never touch a hidden window. Games (Unreal especially) hide their window while
        // switching display mode; restyling it mid-flight can leave it hidden with no
        // WS_VISIBLE — a black screen that is missing from alt-tab and unrecoverable.
        if (!Win32.IsWindowVisible(hwnd))
            throw new InvalidOperationException(
                "That window is hidden right now — the game may be switching display mode. Try again once it is on screen.");

        bool reapplySameWindow = IsApplied && TargetHwnd == hwnd;
        if (IsApplied && !reapplySameWindow)
            Restore();

        var wasMaximized = Win32.IsZoomed(hwnd);
        if (wasMaximized || Win32.IsIconic(hwnd))
            Win32.ShowWindow(hwnd, Win32.SW_RESTORE);

        if (!reapplySameWindow)
        {
            var style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
            var exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
            Win32.GetWindowRect(hwnd, out var rect);

            Saved = new SavedWindowState
            {
                ProcessId = pid,
                ProcessName = processName,
                Style = style,
                ExStyle = exStyle,
                Left = rect.Left,
                Top = rect.Top,
                Width = rect.Width,
                Height = rect.Height,
                WasMaximized = wasMaximized
            };
        }

        // Display mode goes first (after the snapshot above captured the original geometry):
        // the window is then fitted to whatever monitor rect results.
        try
        {
            if (stretch)
                monitor = EnterStretch(monitor, ratioW, ratioH);
            else if (_stretchDevice != null)
                monitor = ExitStretch() ?? monitor;
        }
        catch
        {
            if (!reapplySameWindow) Saved = null;
            throw;
        }

        var newStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE) & ~StripStyles;
        Marshal.SetLastPInvokeError(0);
        var prev = Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, newStyle);
        if (prev == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(),
                "Could not modify the window. If the target app runs as administrator, restart FakeFullscreen as administrator too.");

        var target = ComputeTargetRect(monitor, ratioW, ratioH, alignment);
        // SWP_SHOWWINDOW guarantees we can never leave the target hidden
        Win32.SetWindowPos(hwnd, Win32.HWND_TOP, target.Left, target.Top,
            target.Width, target.Height, Win32.SWP_FRAMECHANGED | Win32.SWP_SHOWWINDOW);
        Win32.SetForegroundWindow(hwnd);

        TargetHwnd = hwnd;
        AppliedRect = target;
        MonitorRect = monitor;

        if (useBackdrop)
        {
            if (_backdrop == null)
            {
                _backdrop = new BackdropWindow();
                _backdrop.Show();
            }
            _backdrop.PlaceBehind(hwnd, monitor);
        }
        else
        {
            CloseBackdrop();
        }

        // Stretched: keep the game out of independent flip, or the driver letterboxes it
        if (_stretchDevice != null)
        {
            if (_pin == null)
            {
                _pin = new CompositionPinWindow();
                _pin.Show();
            }
            _pin.Place(target);
        }
        else
        {
            ClosePin();
        }

        PersistState();
    }

    /// <summary>Re-assert stripped style, position and backdrop (some games restore their border).</summary>
    public void Reassert()
    {
        if (!IsApplied) return;
        if (!Win32.IsWindow(TargetHwnd)) { Clear(); return; }
        // A minimized window reports rect -32000,-32000; repositioning it every tick
        // would fight the user and prevent it from restoring normally.
        if (Win32.IsIconic(TargetHwnd)) return;
        // Hidden means the game is mid display-mode change — back off entirely rather than
        // forcing style and geometry onto a window that is being rebuilt.
        if (!Win32.IsWindowVisible(TargetHwnd)) return;

        var style = Win32.GetWindowLongPtr(TargetHwnd, Win32.GWL_STYLE);
        if ((style & StripStyles) != 0)
        {
            Win32.SetWindowLongPtr(TargetHwnd, Win32.GWL_STYLE, style & ~StripStyles);
            Win32.SetWindowPos(TargetHwnd, IntPtr.Zero, AppliedRect.Left, AppliedRect.Top,
                AppliedRect.Width, AppliedRect.Height,
                Win32.SWP_FRAMECHANGED | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }
        else
        {
            Win32.GetWindowRect(TargetHwnd, out var rect);
            if (rect.Left != AppliedRect.Left || rect.Top != AppliedRect.Top ||
                rect.Width != AppliedRect.Width || rect.Height != AppliedRect.Height)
            {
                Win32.SetWindowPos(TargetHwnd, IntPtr.Zero, AppliedRect.Left, AppliedRect.Top,
                    AppliedRect.Width, AppliedRect.Height,
                    Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            }
        }

    }

    /// <summary>Backdrop is only shown while the game (or a friendly window, e.g. an overlay)
    /// holds focus. Alt-tabbing away hides the bars and never fights for focus.</summary>
    public void UpdateBackdropVisibility(Func<IntPtr, bool>? isFriendly = null)
    {
        if (!IsApplied || _backdrop == null) return;
        // Target died — tear everything down, or the backdrop stays on screen forever
        // and IsApplied blocks every future apply.
        if (!Win32.IsWindow(TargetHwnd)) { Clear(); return; }

        var fg = Win32.GetForegroundWindow();
        bool focused = fg == TargetHwnd || fg == _backdrop.Handle || (isFriendly?.Invoke(fg) ?? false);

        if (focused)
        {
            if (!_backdrop.IsVisible)
                _backdrop.Show(); // ShowActivated=false, never steals focus
            if (Win32.GetWindow(TargetHwnd, Win32.GW_HWNDNEXT) != _backdrop.Handle)
                _backdrop.PlaceBehind(TargetHwnd, MonitorRect);
        }
        else if (_backdrop.IsVisible)
        {
            _backdrop.Hide();
        }
    }

    /// <summary>Let go of the window without touching it, for a game switching itself to windowed
    /// (Alt+Enter) — restoring our snapshot would fight that switch. The stretched display mode
    /// stays on: the user wants the game's resolution for as long as it runs, windowed or not.
    /// Re-applying picks the mode up again; <see cref="EndDetachedStretch"/> drops it once the
    /// game is gone.</summary>
    public void ReleaseKeepDisplayMode()
    {
        TargetHwnd = IntPtr.Zero;
        Saved = null;
        ClosePin();
        CloseBackdrop();
        try { if (File.Exists(StateFile)) File.Delete(StateFile); } catch { }
    }

    /// <summary>Stretch left on by <see cref="ReleaseKeepDisplayMode"/> with no window applied.</summary>
    public void EndDetachedStretch()
    {
        if (!IsApplied) ExitStretch();
    }

    public void Restore()
    {
        // Native mode back first, so the window is restored onto the real desktop geometry
        ExitStretch();
        if (TargetHwnd != IntPtr.Zero && Saved != null && Win32.IsWindow(TargetHwnd))
            RestoreWindow(TargetHwnd, Saved);
        Clear();
    }

    private static void RestoreWindow(IntPtr hwnd, SavedWindowState s)
    {
        // Force WS_VISIBLE back on: restoring a style snapshot that was captured without it
        // would hide the window for good.
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, s.Style | Win32.WS_VISIBLE);
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, s.ExStyle);
        Win32.SetWindowPos(hwnd, IntPtr.Zero, s.Left, s.Top, s.Width, s.Height,
            Win32.SWP_FRAMECHANGED | Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
        Win32.ShowWindow(hwnd, Win32.SW_SHOW);
        if (s.WasMaximized)
            Win32.ShowWindow(hwnd, 3 /* SW_MAXIMIZE */);
    }

    private void Clear()
    {
        TargetHwnd = IntPtr.Zero;
        Saved = null;
        ExitStretch(); // also covers the game closing while stretched
        ClosePin();
        CloseBackdrop();
        try { if (File.Exists(StateFile)) File.Delete(StateFile); } catch { }
    }

    private CompositionPinWindow? _pin;

    private void ClosePin()
    {
        _pin?.Close();
        _pin = null;
    }

    private void CloseBackdrop()
    {
        _backdrop?.Close();
        _backdrop = null;
    }

    private void PersistState()
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(Saved));
        }
        catch { }
    }

    /// <summary>Record an overlay's pre-change style so a crash can be undone on next launch.</summary>
    public void TrackOverlay(uint pid, string processName, long originalExStyle)
    {
        if (Saved == null) return;
        if (Saved.Overlays.Any(o => o.ProcessId == pid)) return;
        Saved.Overlays.Add(new SavedOverlayState
        {
            ProcessId = pid,
            ProcessName = processName,
            ExStyle = originalExStyle
        });
        PersistState();
    }

    /// <summary>Crash recovery: if a previous run left a window mangled, fix it.</summary>
    public static bool TryRecoverFromPreviousCrash()
    {
        try
        {
            if (!File.Exists(StateFile)) return false;
            var saved = JsonSerializer.Deserialize<SavedWindowState>(File.ReadAllText(StateFile));
            File.Delete(StateFile);
            if (saved == null) return false;

            RecoverOverlays(saved);

            // Find a window of the same process that is missing its caption
            IntPtr found = IntPtr.Zero;
            Win32.EnumWindows((hwnd, _) =>
            {
                if (!Win32.IsWindowVisible(hwnd)) return true;
                Win32.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != saved.ProcessId) return true;
                // Windows recycles PIDs — without this the wrong app's window gets restyled
                if (!ProcessNameMatches(pid, saved.ProcessName)) return true;
                if (Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero) return true;
                var style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
                if ((style & Win32.WS_CAPTION) != 0) return true; // already has a border, not ours
                found = hwnd;
                return false;
            }, IntPtr.Zero);

            if (found == IntPtr.Zero) return false;
            RestoreWindow(found, saved);
            return true;
        }
        catch { return false; }
    }

    private static bool ProcessNameMatches(uint pid, string expected)
    {
        if (string.IsNullOrEmpty(expected)) return true;
        var path = Win32.GetProcessExePath(pid);
        if (path == null) return false;
        return Path.GetFileNameWithoutExtension(path)
            .Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Undo click-through / transparency / topmost left on overlay windows by a crash.</summary>
    private static void RecoverOverlays(SavedWindowState saved)
    {
        if (saved.Overlays.Count == 0) return;

        foreach (var ov in saved.Overlays)
        {
            Win32.EnumWindows((hwnd, _) =>
            {
                if (!Win32.IsWindowVisible(hwnd)) return true;
                if (Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero) return true;
                Win32.GetWindowThreadProcessId(hwnd, out var pid);
                if (!ProcessNameMatches(pid, ov.ProcessName)) return true;

                Win32.SetLayeredWindowAttributes(hwnd, 0, 255, Win32.LWA_ALPHA);
                Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, ov.ExStyle);
                Win32.SetWindowPos(hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
                return true;
            }, IntPtr.Zero);
        }
    }
}
