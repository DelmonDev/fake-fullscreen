using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FakeFullscreen.Models;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

public static class WindowEnumerator
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "WorkerW",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameTitleBarWindow"
    };

    public static List<WindowEntry> GetOpenWindows(bool withIcons = true)
    {
        var results = new List<WindowEntry>();
        var ownPid = (uint)Environment.ProcessId;

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd)) return true;
            if (Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero) return true;

            var len = Win32.GetWindowTextLength(hwnd);
            if (len == 0) return true;

            // Skip cloaked windows (suspended UWP apps, other virtual desktops)
            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out var cloaked,
                    Marshal.SizeOf<int>()) == 0 && cloaked != 0)
                return true;

            var className = new StringBuilder(256);
            Win32.GetClassName(hwnd, className, 256);
            if (ExcludedClasses.Contains(className.ToString())) return true;

            Win32.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == ownPid) return true;

            var title = new StringBuilder(len + 1);
            Win32.GetWindowText(hwnd, title, len + 1);

            string procName = "";
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch { }

            results.Add(new WindowEntry
            {
                Hwnd = hwnd,
                Title = title.ToString(),
                ProcessName = procName,
                ProcessId = pid,
                Icon = withIcons ? IconHelper.GetWindowIcon(hwnd, pid) : null
            });
            return true;
        }, IntPtr.Zero);

        return results;
    }
}
