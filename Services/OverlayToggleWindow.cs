using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using FakeFullscreen.Native;

namespace FakeFullscreen.Services;

/// <summary>
/// Small draggable pill that floats over the letterbox bars. Click toggles
/// click-through for all overlays. Nearly invisible until hovered. Never
/// steals focus from the game (WS_EX_NOACTIVATE).
/// </summary>
public class OverlayToggleWindow : Window
{
    /// <summary>Resting transparency — visible enough to find against the black bars,
    /// faint enough to ignore. Goes fully opaque on hover.</summary>
    public const double IdleOpacity = 0.30;

    private static readonly Brush OnBrush = new SolidColorBrush(Color.FromRgb(0x5B, 0x8C, 0xFF));
    private static readonly Brush OffBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x19));
    private static readonly Brush BorderBr = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x35));

    private readonly Border _pill;
    private readonly TextBlock _label;

    /// <summary>Raised on a click that was not a drag.</summary>
    public event Action? Toggled;
    /// <summary>Raised after a drag with the new Left/Top.</summary>
    public event Action<double, double>? Moved;

    public OverlayToggleWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = IdleOpacity;
        Cursor = Cursors.Hand;
        Title = "FakeFullscreen CT Toggle";

        _label = new TextBlock
        {
            Text = "CT off",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(12, 6, 12, 6)
        };
        _pill = new Border
        {
            Background = OffBrush,
            BorderBrush = BorderBr,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Child = _label
        };
        Content = _pill;

        MouseEnter += (_, _) => Opacity = 1.0;
        MouseLeave += (_, _) => Opacity = IdleOpacity;
        MouseLeftButtonDown += OnLeftButtonDown;

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            var ex = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE);
            Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE,
                ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE);
        };
    }

    private void OnLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        double startLeft = Left, startTop = Top;
        try { DragMove(); } catch { /* released outside a drag context */ }

        if (Math.Abs(Left - startLeft) < 4 && Math.Abs(Top - startTop) < 4)
            Toggled?.Invoke();
        else
            Moved?.Invoke(Left, Top);
    }

    public void SetState(bool clickThroughOn)
    {
        _pill.Background = clickThroughOn ? OnBrush : OffBrush;
        _label.Text = clickThroughOn ? "CT on" : "CT off";
    }
}
