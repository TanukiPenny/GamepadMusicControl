using System.ComponentModel;

namespace GamepadMusicControl;

/// <summary>One row of the bindings list: the chip label, the action it runs, and its listen state.</summary>
public sealed class BindingRow(InputBinding binding) : INotifyPropertyChanged
{
    private bool _isListening;
    private bool _isConnected = true;

    public InputBinding Binding { get; } = binding;

    public string ActionText => Binding.Action switch
    {
        MediaAction.PlayPause => "Play / pause",
        MediaAction.Next => "Next track",
        MediaAction.Previous => "Previous track",
        MediaAction.VolumeUp => "Music volume up (repeats)",
        MediaAction.VolumeDown => "Music volume down (repeats)",
        _ => Binding.Action.ToString(),
    };

    public string Label => _isListening ? "press a control…" : Binding.Describe();

    public string DeviceText
    {
        get
        {
            if (Binding.Control is null)
            {
                return "Click to bind";
            }

            var device = Binding.DeviceName ?? "Bound controller";
            return _isConnected ? device : $"{device} — not connected";
        }
    }

    /// <summary>False when the bound controller is unplugged, so the row can explain its silence.</summary>
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (_isConnected == value)
            {
                return;
            }

            _isConnected = value;
            Raise(nameof(IsConnected));
            Raise(nameof(DeviceText));
        }
    }

    public bool IsListening
    {
        get => _isListening;
        set
        {
            if (_isListening == value)
            {
                return;
            }

            _isListening = value;
            Raise(nameof(IsListening));
            Raise(nameof(Label));
        }
    }

    /// <summary>Called after the underlying binding is reassigned or cleared.</summary>
    public void Refresh()
    {
        Raise(nameof(Label));
        Raise(nameof(DeviceText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}