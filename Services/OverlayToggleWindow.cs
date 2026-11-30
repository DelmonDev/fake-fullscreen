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
    public const double PillWidth = 70;
    public const double PillHeight = 28;

    // On = white pill with black text, Off = black pill with white text
    private static readonly Brush OnBrush = Brushes.White;
    private static readonly Brush OnTextBrush = Brushes.Black;
    private static readonly Brush OffBrush = Brushes.Black;
    private static readonly Brush OffTextBrush = Brushes.White;
    private static readonly Brush OnBorderBrush = Brushes.White;
    private static readonly Brush OffBorderBrush = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x68));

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
        // Fixed size: with SizeToContent the pill shrank when the label changed
        // from "CT off" to the shorter "CT on" and never grew back.
        Width = PillWidth;
        Height = PillHeight;
        Opacity = IdleOpacity;
        Cursor = Cursors.Hand;
        Title = "FakeFullscreen CT Toggle";

        _label = new TextBlock
        {
            Text = "CT off",
            Foreground = OffTextBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _pill = new Border
        {
            Background = OffBrush,
            BorderBrush = OffBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(PillHeight / 2),
            Child = _label
        };
        Content = _pill;

        MouseEnter += (_, _) => Opacity = 1.0;
        MouseLeave += (_, _) => Opacity = IdleOpacity;
        MouseLeftButtonDown += OnLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnLeftButtonUp;

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            var ex = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE);
            Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE,
                ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE);
        };
    }

    // Drag is tracked by hand rather than with DragMove(): this window is WS_EX_NOACTIVATE,
    // and DragMove's modal move loop does not behave on a non-activatable window — it swallowed
    // the click so the toggle never fired.
    private bool _dragging;
    private Win32.POINT _dragStartCursor;
    private double _dragStartLeft, _dragStartTop, _dpiX = 1, _dpiY = 1;

    private void OnLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Win32.GetCursorPos(out _dragStartCursor);
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _dragging = false;

        var dpi = VisualTreeHelper.GetDpi(this);
        _dpiX = dpi.DpiScaleX;
        _dpiY = dpi.DpiScaleY;

        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;

        Win32.GetCursorPos(out var cur);
        double dx = (cur.X - _dragStartCursor.X) / _dpiX;
        double dy = (cur.Y - _dragStartCursor.Y) / _dpiY;

        if (!_dragging && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
            _dragging = true;

        if (_dragging)
        {
            Left = _dragStartLeft + dx;
            Top = _dragStartTop + dy;
        }
    }

    private void OnLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;

        if (_dragging) Moved?.Invoke(Left, Top);
        else Toggled?.Invoke();

        _dragging = false;
    }

    public void SetState(bool clickThroughOn)
    {
        _pill.Background = clickThroughOn ? OnBrush : OffBrush;
        _pill.BorderBrush = clickThroughOn ? OnBorderBrush : OffBorderBrush;
        _label.Foreground = clickThroughOn ? OnTextBrush : OffTextBrush;
        _label.Text = clickThroughOn ? "CT on" : "CT off";
    }
}
