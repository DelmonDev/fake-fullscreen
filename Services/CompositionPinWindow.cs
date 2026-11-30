using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

/// <summary>
/// A 2×2 px, almost fully transparent, click-through topmost window parked on the game's corner.
/// A borderless game that covers the monitor is promoted to "independent flip": its frames go
/// straight to scanout and skip the desktop compositor. The GPU driver then applies its own
/// fullscreen scaling (aspect-preserving black bars) instead of the stretched desktop mode.
/// Any visible window overlapping the game blocks that promotion, so the game stays composed
/// and inherits the desktop's stretch.
/// </summary>
public class CompositionPinWindow : Window
{
    public IntPtr Handle { get; private set; }

    public CompositionPinWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Background = Brushes.Black;
        Title = "FakeFullscreen Composition Pin";
        Left = -32000; Top = -32000; Width = 1; Height = 1;

        SourceInitialized += (_, _) =>
        {
            Handle = new WindowInteropHelper(this).Handle;
            var ex = Win32.GetWindowLongPtr(Handle, Win32.GWL_EXSTYLE);
            ex |= Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT |
                  Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            Win32.SetWindowLongPtr(Handle, Win32.GWL_EXSTYLE, ex);
            // Alpha 1/255: invisible to the eye, but not culled as fully transparent
            Win32.SetLayeredWindowAttributes(Handle, 0, 1, Win32.LWA_ALPHA);
        };
    }

    /// <summary>Park on the top-left corner of the given rect (physical px), above everything.</summary>
    public void Place(RECT game)
    {
        Win32.SetWindowPos(Handle, Win32.HWND_TOPMOST, game.Left, game.Top, 2, 2,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }
}
