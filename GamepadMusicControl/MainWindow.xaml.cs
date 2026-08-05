using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace GamepadMusicControl;

public partial class MainWindow : Window
{
    // Initialized in declaration order, before InitializeComponent: loading the XAML sets
    // IsChecked on the toggle, which fires OnEnabledChanged while the constructor body has
    // not run yet.
    private readonly List<InputBinding> _bindings = BindingStore.Load();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly GamepadMediaController _controller;
    private readonly List<BindingRow> _rows;
    private readonly Forms.NotifyIcon _tray;
    private readonly SteamVrWatcher _steamVr = new();

    private CancellationTokenSource? _capture;
    private bool _isPlaying;
    private bool _isExiting;
    private string _lastAction = string.Empty;

    /// <summary>Suppresses the toggle handlers while their initial state is being applied.</summary>
    private bool _initializing = true;

    public MainWindow()
    {
        _controller = new GamepadMediaController(_bindings);
        _rows = _bindings.Select(b => new BindingRow(b)).ToList();

        InitializeComponent();

        BindingList.ItemsSource = _rows;
        _tray = CreateTrayIcon();

        _controller.NowPlayingChanged += OnNowPlayingChanged;
        _controller.ControllersChanged += OnControllersChanged;
        _controller.ActionTriggered += OnActionTriggered;
        _steamVr.Closed += AudioSessions.RestoreAll;

        // Needs the HWND, so it cannot run any earlier than this.
        SourceInitialized += (_, _) =>
            TitleBar.Apply(this, ColorOf(FindResource("Caption")), ColorOf(FindResource("Foreground")));

        CloseToTrayToggle.IsChecked = _settings.CloseToTray;
        RestoreOnSteamVrExitToggle.IsChecked = _settings.RestoreVolumesOnSteamVrExit;
        _steamVr.Enabled = _settings.RestoreVolumesOnSteamVrExit;
        DoubleTapToSkipToggle.IsChecked = _settings.DoubleTapToSkip;
        _controller.DoubleTapToSkip = _settings.DoubleTapToSkip;
        _initializing = false;
        RefreshStartupState();

        // Task Manager and Settings can turn startup off while we are hidden in the tray.
        Activated += (_, _) => RefreshStartupState();

        // Raw Input needs a window handle to deliver WM_INPUT to; it never needs focus.
        Loaded += async (_, _) => await _controller.StartAsync(new WindowInteropHelper(this).Handle);

        // Runs whether or not the setting is on, so that ticking the box mid-session starts from an
        // accurate picture of whether SteamVR is up.
        Loaded += (_, _) => _steamVr.Start();

        Closing += OnClosing;
        Closed += (_, _) =>
        {
            CancelCapture();
            _controller.Dispose();
            _steamVr.Dispose();
            _tray.Dispose();
        };

        // Launched by the Run key: the window would otherwise appear on every sign-in.
        if (Environment.GetCommandLineArgs().Contains(StartupRegistration.MinimizedSwitch))
        {
            Loaded += (_, _) => Hide();
        }
    }

    /// <summary>
    /// Always present while the app runs, not only while hidden — otherwise an app started with
    /// <see cref="StartupRegistration.MinimizedSwitch"/> and "close to tray" off would have neither
    /// a window nor an icon, and no way back.
    /// </summary>
    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => RestoreWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) =>
        {
            _isExiting = true;
            Close();
        });

        var tray = new Forms.NotifyIcon
        {
            Text = "Gamepad Music Control",
            ContextMenuStrip = menu,
            Visible = true,
        };

        // A single left click opens the window; right click belongs to the context menu.
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                RestoreWindow();
            }
        };

        // Pull the best-matching size out of the multi-resolution .ico rather than letting the
        // tray rescale a 256px frame.
        var resource = Application.GetResourceStream(new Uri("Assets/app.ico", UriKind.Relative));
        if (resource is not null)
        {
            using var stream = resource.Stream;
            tray.Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }

        return tray;
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = WindowState.Normal;

        // Windows only grants the foreground to the app that owns the current input, so a process
        // that has been sitting in the tray often gets a flashing taskbar button instead of focus.
        // A momentary Topmost is the standard way to be let through.
        Topmost = true;
        Activate();
        Topmost = false;
        Focus();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isExiting || !_settings.CloseToTray)
        {
            return;
        }

        e.Cancel = true;
        Hide();
    }

    private void OnCloseToTrayChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _settings.CloseToTray = CloseToTrayToggle.IsChecked == true;
        _settings.Save();
    }

    private void OnDoubleTapToSkipChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _settings.DoubleTapToSkip = DoubleTapToSkipToggle.IsChecked == true;
        _controller.DoubleTapToSkip = _settings.DoubleTapToSkip;
        _settings.Save();
    }

    private void OnRestoreOnSteamVrExitChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _settings.RestoreVolumesOnSteamVrExit = RestoreOnSteamVrExitToggle.IsChecked == true;
        _steamVr.Enabled = _settings.RestoreVolumesOnSteamVrExit;
        _settings.Save();
    }

    private void OnStartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        StartupRegistration.SetEnabled(StartWithWindowsToggle.IsChecked == true);

        // The write can be refused by policy, so report back what the registry actually says.
        RefreshStartupState();
    }

    /// <summary>
    /// Re-reads the registry and explains anything that silently turned startup off — a registration
    /// left behind by a build at another path, or Windows suppressing it.
    /// </summary>
    private void RefreshStartupState()
    {
        var status = StartupRegistration.Reconcile();

        _initializing = true;
        StartWithWindowsToggle.IsChecked = status == StartupStatus.Enabled;
        _initializing = false;

        var note = status switch
        {
            StartupStatus.StalePath => "Startup was turned off: it pointed at a copy of the app that has since moved.",
            StartupStatus.BlockedByWindows => "Startup was turned off in Windows. Tick the box to re-enable it.",
            _ => null,
        };

        StartupNote.Text = note ?? string.Empty;
        StartupNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnBindingClick(object sender, RoutedEventArgs e)
    {
        var row = (BindingRow)((FrameworkElement)sender).DataContext;

        // A second click on the row already listening just backs out.
        var wasListening = row.IsListening;
        CancelCapture();
        if (wasListening)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _capture = cts;
        row.IsListening = true;

        try
        {
            var captured = await _controller.CaptureAsync(cts.Token);
            if (captured is not null)
            {
                Assign(row, captured);
            }
        }
        finally
        {
            row.IsListening = false;
            row.Refresh();

            if (ReferenceEquals(_capture, cts))
            {
                _capture = null;
            }

            cts.Dispose();
        }
    }

    private void Assign(BindingRow row, CapturedControl captured)
    {
        // One control drives one action, so steal it from whichever row held it before.
        foreach (var other in _rows)
        {
            if (!ReferenceEquals(other, row) && other.Binding.Control == captured.Control)
            {
                other.Binding.Control = null;
                other.Binding.DeviceName = null;
                other.Refresh();
            }
        }

        row.Binding.Control = captured.Control;
        row.Binding.DeviceName = captured.DeviceName;
        RefreshConnection();
        BindingStore.Save(_bindings);
    }

    /// <summary>Marks rows whose controller is currently unplugged, so a dead binding looks dead.</summary>
    private void RefreshConnection()
    {
        foreach (var row in _rows)
        {
            row.IsConnected = row.Binding.Control is null || _controller.IsConnected(row.Binding.Control);
        }
    }

    private static Color ColorOf(object brush) =>
        brush is SolidColorBrush solid ? solid.Color : Colors.Black;

    private void OnBindingClear(object sender, MouseButtonEventArgs e)
    {
        var row = (BindingRow)((FrameworkElement)sender).DataContext;
        CancelCapture();

        row.Binding.Control = null;
        row.Binding.DeviceName = null;
        row.Refresh();
        RefreshConnection();
        BindingStore.Save(_bindings);
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        CancelCapture();

        foreach (var row in _rows)
        {
            row.Binding.Control = null;
            row.Binding.DeviceName = null;
            row.Refresh();
        }

        RefreshConnection();
        BindingStore.Save(_bindings);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _capture is not null)
        {
            CancelCapture();
            e.Handled = true;
        }
    }

    private void CancelCapture()
    {
        _capture?.Cancel();
        _capture = null;
    }

    // Controller events arrive off the UI thread — WinRT callbacks and the poll loop.
    private void OnNowPlayingChanged(NowPlaying track) => Dispatcher.InvokeAsync(() =>
    {
        TitleText.Text = track.Title;
        ArtistText.Text = track.Artist;
        _isPlaying = track.IsPlaying;
        UpdateStateText();
    });

    private void OnControllersChanged(IReadOnlyList<string> names) => Dispatcher.InvokeAsync(() =>
    {
        GamepadText.Text = names.Count == 0
            ? "No controller detected"
            : $"{names.Count} connected: {string.Join(", ", names)}";

        RefreshConnection();
    });

    private void OnActionTriggered(MediaAction action) => Dispatcher.InvokeAsync(() =>
    {
        _lastAction = _rows.First(r => r.Binding.Action == action).ActionText;
        UpdateStateText();
    });

    private void UpdateStateText()
    {
        var state = _isPlaying ? "Playing" : "Paused";
        StateText.Text = string.IsNullOrEmpty(_lastAction) ? state : $"{state}  ·  last: {_lastAction}";
    }

    private void OnEnabledChanged(object sender, RoutedEventArgs e) =>
        _controller.Enabled = EnabledToggle.IsChecked == true;
}