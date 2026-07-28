using System.ComponentModel;
using System.Windows.Media;

namespace FakeFullscreen.Models;

public class WindowEntry : INotifyPropertyChanged
{
    private bool _isActive;

    public IntPtr Hwnd { get; init; }
    public string Title { get; init; } = "";
    public string ProcessName { get; init; } = "";
    public uint ProcessId { get; init; }
    public ImageSource? Icon { get; init; }

    /// <summary>True while this window is the applied fake-fullscreen target.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
