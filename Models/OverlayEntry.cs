using System.ComponentModel;
using FakeFullscreen.Native;

namespace FakeFullscreen.Models;

public class OverlayEntry : INotifyPropertyChanged
{
    public WindowEntry Window { get; }
    public long OriginalExStyle { get; }

    private bool _clickThrough;
    private int _opacity = 100;

    public OverlayEntry(WindowEntry window)
    {
        Window = window;
        OriginalExStyle = Win32.GetWindowLongPtr(window.Hwnd, Win32.GWL_EXSTYLE);
    }

    public bool ClickThrough
    {
        get => _clickThrough;
        set
        {
            if (_clickThrough == value) return;
            _clickThrough = value;
            ApplyStyles();
            Raise(nameof(ClickThrough));
        }
    }

    /// <summary>Window transparency in percent (20–100).</summary>
    public int Opacity
    {
        get => _opacity;
        set
        {
            var clamped = Math.Clamp(value, 20, 100);
            if (_opacity == clamped) return;
            _opacity = clamped;
            ApplyStyles();
            Raise(nameof(Opacity));
        }
    }

    /// <summary>Click-through and transparency both ride on WS_EX_LAYERED, so they are applied together.</summary>
    private void ApplyStyles()
    {
        if (!Win32.IsWindow(Window.Hwnd)) return;

        var ex = Win32.GetWindowLongPtr(Window.Hwnd, Win32.GWL_EXSTYLE);
        bool needsLayered = _clickThrough || _opacity < 100;

        if (needsLayered) ex |= Win32.WS_EX_LAYERED;
        else if ((OriginalExStyle & Win32.WS_EX_LAYERED) == 0) ex &= ~Win32.WS_EX_LAYERED;

        if (_clickThrough) ex |= Win32.WS_EX_TRANSPARENT;
        else ex &= ~Win32.WS_EX_TRANSPARENT;

        Win32.SetWindowLongPtr(Window.Hwnd, Win32.GWL_EXSTYLE, ex);

        if (needsLayered)
        {
            var alpha = (byte)Math.Round(_opacity * 255.0 / 100.0);
            Win32.SetLayeredWindowAttributes(Window.Hwnd, 0, alpha, Win32.LWA_ALPHA);
        }
    }

    public void MakeTopmost()
    {
        Win32.SetWindowPos(Window.Hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>Re-apply topmost only when the window actually lost it — avoids Z-order churn.</summary>
    public void EnsureTopmost()
    {
        var ex = Win32.GetWindowLongPtr(Window.Hwnd, Win32.GWL_EXSTYLE);
        if ((ex & Win32.WS_EX_TOPMOST) == 0)
            MakeTopmost();
    }

    /// <summary>Move and size this overlay to fill a letterbox bar.</summary>
    public void SnapTo(RECT bar)
    {
        if (bar.Height <= 0 || !Win32.IsWindow(Window.Hwnd)) return;
        Win32.SetWindowPos(Window.Hwnd, Win32.HWND_TOPMOST, bar.Left, bar.Top,
            bar.Width, bar.Height, Win32.SWP_NOACTIVATE);
    }

    public void Release()
    {
        if (!Win32.IsWindow(Window.Hwnd)) return;
        Win32.SetLayeredWindowAttributes(Window.Hwnd, 0, 255, Win32.LWA_ALPHA);
        Win32.SetWindowLongPtr(Window.Hwnd, Win32.GWL_EXSTYLE, OriginalExStyle);
        Win32.SetWindowPos(Window.Hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public event PropertyChangedEventHandler? PropertyChanged;
}
