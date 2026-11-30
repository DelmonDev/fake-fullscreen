using System.Runtime.InteropServices;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

/// <summary>
/// Switches a monitor to a chosen display mode while a profiled game holds focus and puts it
/// back on the normal mode when focus leaves. The window itself is never touched: borderless
/// games follow the desktop resolution on their own.
/// The mode is set with CDS_FULLSCREEN — temporary, never written to the registry, and
/// reverted by Windows if this process dies.
/// </summary>
public class FocusResolutionService
{
    private string? _device;
    private int _w, _h;

    public bool IsSwitched => _device != null;

    /// <summary>Parse "1920x1440" (also accepts ×). False for empty / malformed text.</summary>
    public static bool TryParse(string? text, out int w, out int h)
    {
        w = h = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('x', 'X', '×');
        return parts.Length == 2 &&
               int.TryParse(parts[0].Trim(), out w) && int.TryParse(parts[1].Trim(), out h) &&
               w > 0 && h > 0;
    }

    /// <summary>Distinct resolutions the primary display offers, largest first.</summary>
    public static List<string> ListModes()
    {
        var seen = new HashSet<(uint, uint)>();
        for (int i = 0; ; i++)
        {
            var dm = Win32.NewDevMode();
            if (!Win32.EnumDisplaySettings(null, i, ref dm)) break;
            if (dm.dmPelsHeight >= 600) seen.Add((dm.dmPelsWidth, dm.dmPelsHeight));
        }
        return seen.OrderByDescending(m => (long)m.Item1 * m.Item2).ThenByDescending(m => m.Item1)
            .Select(m => $"{m.Item1}x{m.Item2}").ToList();
    }

    /// <summary>Put the monitor showing <paramref name="hwnd"/> on w × h. No-op when already there.
    /// Returns null on success, otherwise a message for the status line.</summary>
    public string? Enter(IntPtr hwnd, int w, int h)
    {
        if (_device != null && _w == w && _h == h) return null;
        if (_device != null) Exit();

        var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>(), szDevice = "" };
        var hMon = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        if (!Win32.GetMonitorInfo(hMon, ref mi) || string.IsNullOrEmpty(mi.szDevice))
            return "Focus resolution: could not resolve the display device.";
        string device = mi.szDevice;

        var current = Win32.NewDevMode();
        Win32.EnumDisplaySettings(device, Win32.ENUM_CURRENT_SETTINGS, ref current);
        if (current.dmPelsWidth == w && current.dmPelsHeight == h) return null; // user already there

        var modes = new List<Win32.DEVMODE>();
        for (int i = 0; ; i++)
        {
            var dm = Win32.NewDevMode();
            if (!Win32.EnumDisplaySettings(device, i, ref dm)) break;
            if (dm.dmPelsWidth == w && dm.dmPelsHeight == h && dm.dmBitsPerPel == current.dmBitsPerPel)
                modes.Add(dm);
        }
        if (modes.Count == 0)
            return $"Focus resolution: the display has no {w} × {h} mode. Add it as a custom resolution first.";

        // Current refresh rate when the mode offers it, else the highest
        var best = modes
            .OrderByDescending(m => m.dmDisplayFrequency == current.dmDisplayFrequency)
            .ThenByDescending(m => m.dmDisplayFrequency)
            .ThenByDescending(m => m.dmDisplayFixedOutput == Win32.DMDFO_STRETCH)
            .First();

        // Ask for stretch explicitly; fall back to the driver's default scaling if refused
        var stretched = best;
        stretched.dmDisplayFixedOutput = Win32.DMDFO_STRETCH;
        stretched.dmFields |= Win32.DM_DISPLAYFIXEDOUTPUT;
        int rc = Win32.ChangeDisplaySettingsEx(device, ref stretched, IntPtr.Zero, Win32.CDS_FULLSCREEN, IntPtr.Zero);
        if (rc != Win32.DISP_CHANGE_SUCCESSFUL)
            rc = Win32.ChangeDisplaySettingsEx(device, ref best, IntPtr.Zero, Win32.CDS_FULLSCREEN, IntPtr.Zero);
        if (rc != Win32.DISP_CHANGE_SUCCESSFUL)
            return $"Focus resolution: switching to {w} × {h} failed (code {rc}).";

        _device = device; _w = w; _h = h;
        return null;
    }

    /// <summary>Back to the display's normal (registry) mode. Safe to call when not switched.</summary>
    public void Exit()
    {
        if (_device == null) return;
        var device = _device;
        _device = null;
        Win32.ChangeDisplaySettingsEx(device, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
    }
}
