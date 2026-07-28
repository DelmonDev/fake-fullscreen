using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

/// <summary>
/// Borderless black window that covers the whole monitor and sits directly
/// below the game in Z-order, masking the desktop behind the letterbox.
/// </summary>
public class BackdropWindow : Window
{
    public IntPtr Handle { get; private set; }
    private IntPtr _gameHwnd;

    public BackdropWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Black;
        Title = "FakeFullscreen Backdrop";
        // Start tiny and off-screen; real bounds are set in physical pixels via SetWindowPos
        Left = -32000; Top = -32000; Width = 1; Height = 1;

        SourceInitialized += (_, _) =>
        {
            Handle = new WindowInteropHelper(this).Handle;
            var ex = Win32.GetWindowLongPtr(Handle, Win32.GWL_EXSTYLE);
            ex |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            Win32.SetWindowLongPtr(Handle, Win32.GWL_EXSTYLE, ex);
        };
    }

    /// <summary>Cover the given monitor rect (physical px) and slot in directly below the game.</summary>
    public void PlaceBehind(IntPtr gameHwnd, RECT monitor)
    {
        _gameHwnd = gameHwnd;
        Win32.SetWindowPos(Handle, gameHwnd, monitor.Left, monitor.Top,
            monitor.Width, monitor.Height,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // A click on the letterbox bars must not steal focus from the game
        if (_gameHwnd != IntPtr.Zero && Win32.IsWindow(_gameHwnd))
            Win32.SetForegroundWindow(_gameHwnd);
    }
}
