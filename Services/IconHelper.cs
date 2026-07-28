using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

public static class IconHelper
{
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    public static ImageSource? GetWindowIcon(IntPtr hwnd, uint processId)
    {
        var hIcon = IntPtr.Zero;

        Win32.SendMessageTimeout(hwnd, Win32.WM_GETICON, new IntPtr(Win32.ICON_BIG), IntPtr.Zero,
            SMTO_ABORTIFHUNG, 200, out hIcon);
        if (hIcon == IntPtr.Zero)
            Win32.SendMessageTimeout(hwnd, Win32.WM_GETICON, new IntPtr(Win32.ICON_SMALL2), IntPtr.Zero,
                SMTO_ABORTIFHUNG, 200, out hIcon);
        if (hIcon == IntPtr.Zero)
            hIcon = Win32.GetClassLongPtr(hwnd, Win32.GCLP_HICON);
        if (hIcon == IntPtr.Zero)
            hIcon = Win32.GetClassLongPtr(hwnd, Win32.GCLP_HICONSM);

        if (hIcon != IntPtr.Zero)
        {
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            catch { /* fall through to exe icon */ }
        }

        return GetExeIcon(processId);
    }

    private static ImageSource? GetExeIcon(uint processId)
    {
        try
        {
            // Works for elevated processes too, unlike Process.MainModule
            var path = Win32.GetProcessExePath(processId);
            if (string.IsNullOrEmpty(path)) return null;

            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;

            var src = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
    }
}
