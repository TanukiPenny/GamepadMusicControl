using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Gaming.Input;
using Windows.Media.Control;

namespace GamepadMusicControl;

public enum MediaAction
{
    PlayPause,
    Next,
    Previous,
    VolumeUp,
    VolumeDown,
}

public sealed record NowPlaying(string Title, string Artist, bool IsPlaying)
{
    public static readonly NowPlaying Nothing = new("Nothing playing", string.Empty, false);
}

public sealed record CapturedControl(ControlRef Control, string DeviceName);

/// <summary>
/// Polls every connected game controller and translates control activity into commands for whichever
/// app currently owns the system media session (Spotify, a browser tab, Groove, ...).
/// </summary>
/// <remarks>
/// Uses <see cref="RawGameController"/> rather than <c>Gamepad</c> so that arbitrary HID controllers
/// participate, not just XInput ones: buttons, hat switches and axes are all addressed by index, and
/// nothing assumes an Xbox-shaped layout.
/// </remarks>
public sealed class GamepadMediaController : IDisposable
{
    /// Volume nudges repeat while the control is held; transport commands fire once per press.
    private static readonly HashSet<MediaAction> RepeatWhileHeld = [MediaAction.VolumeUp, MediaAction.VolumeDown];

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(150);

    /// How long a play/pause press waits to see whether a second one follows. Long enough to be
    /// reachable with a thumb, short enough that the delay it adds to a single press stays bearable.
    private static readonly TimeSpan DoubleTapWindow = TimeSpan.FromMilliseconds(350);

    /// Per nudge. Roughly double a tap of the system volume key, which repeats far slower.
    private const float VolumeStep = 0.04f;

    private readonly RawInputHub _hub = new();
    private readonly Dictionary<MediaAction, bool> _active = [];
    private readonly Dictionary<MediaAction, TimeSpan> _repeatAt = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _taps = new();

    private GlobalSystemMediaTransportControlsSessionManager? _sessions;
    private GlobalSystemMediaTransportControlsSession? _session;
    private Task? _pollLoop;
    private volatile CaptureState? _capture;
    private volatile bool _resyncEdges;
    private int _pendingTaps;

    public GamepadMediaController(IReadOnlyList<InputBinding> bindings) => Bindings = bindings;

    /// <summary>The live binding list; callers mutate <see cref="InputBinding.Control"/> in place.</summary>
    public IReadOnlyList<InputBinding> Bindings { get; }

    /// <summary>Suspends action handling without tearing down the poll loop.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Two quick presses of the play/pause control skip to the next track instead of toggling.
    /// </summary>
    /// <remarks>
    /// A single press cannot be acted on until the window has passed without a second one, so this
    /// costs <see cref="DoubleTapWindow"/> of latency on every ordinary play/pause — which is why it
    /// is opt-in rather than always on.
    /// </remarks>
    public bool DoubleTapToSkip { get; set; }

    public event Action<NowPlaying>? NowPlayingChanged;
    public event Action<IReadOnlyList<string>>? ControllersChanged;
    public event Action<MediaAction>? ActionTriggered;

    /// <param name="hwnd">
    /// Window that receives WM_INPUT. It never needs focus, but it must exist for the lifetime of
    /// the controller — hiding it to the tray is fine.
    /// </param>
    public async Task StartAsync(IntPtr hwnd)
    {
        _hub.DevicesChanged += RaiseControllers;
        _hub.Attach(hwnd);
        RaiseControllers();

        _sessions = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _sessions.CurrentSessionChanged += OnCurrentSessionChanged;
        AttachToCurrentSession();

        _pollLoop = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    /// <summary>Whether the device a binding was captured on is plugged in right now.</summary>
    public bool IsConnected(ControlRef control) =>
        _hub.Snapshot().Any(d => d.Vid == control.Vid && d.Pid == control.Pid);

    /// <summary>
    /// Suspends action handling and resolves with the first control the user activates, or null if
    /// <paramref name="ct"/> fires first.
    /// </summary>
    public async Task<CapturedControl?> CaptureAsync(CancellationToken ct)
    {
        var capture = new CaptureState();
        _capture = capture;

        try
        {
            await using var registration = ct.Register(() => capture.Result.TrySetResult(null));
            return await capture.Result.Task;
        }
        finally
        {
            // Order matters: the poll loop must never see a tick that is neither capturing nor
            // pending a resync, or the control still being held would immediately fire its action.
            _resyncEdges = true;

            // A cancelled capture resumes here asynchronously, by which point the click that
            // cancelled it may already have installed its own. Only retract our own state.
            if (ReferenceEquals(_capture, capture))
            {
                _capture = null;
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PollInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // Raw Input keeps the state current from the window's message loop; this loop only
                // reads it, so press/repeat timing stays independent of report rate.
                var devices = _hub.Snapshot();

                var capture = _capture;
                if (capture is not null)
                {
                    TryCapture(capture, devices);
                    continue;
                }

                await EvaluateBindingsAsync(devices);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task EvaluateBindingsAsync(RawDeviceState[] devices)
    {
        // A capture just ended: adopt the current state as the baseline so the control the user is
        // still holding does not read as a fresh press.
        var resync = _resyncEdges;
        _resyncEdges = false;

        foreach (var binding in Bindings)
        {
            var control = binding.Control;
            var active = control is not null && IsActive(devices, control);
            var was = _active.GetValueOrDefault(binding.Action);
            _active[binding.Action] = active;

            // State is tracked even while disabled, so re-enabling never replays a stale edge.
            if (resync || !Enabled)
            {
                continue;
            }

            if (!active)
            {
                _repeatAt.Remove(binding.Action);
                continue;
            }

            if (!was)
            {
                _repeatAt[binding.Action] = _clock.Elapsed + RepeatDelay;
                await InvokeAsync(binding.Action);
            }
            else if (RepeatWhileHeld.Contains(binding.Action) &&
                     _clock.Elapsed >= _repeatAt.GetValueOrDefault(binding.Action, TimeSpan.MaxValue))
            {
                _repeatAt[binding.Action] = _clock.Elapsed + RepeatDelay;
                await InvokeAsync(binding.Action);
            }
        }
    }

    private static bool IsActive(RawDeviceState[] devices, ControlRef control)
    {
        foreach (var device in devices)
        {
            if (control.Vid != device.Vid || control.Pid != device.Pid)
            {
                continue;
            }

            switch (control.Kind)
            {
                case ControlKind.Button when control.Index < device.Buttons.Length:
                    if (device.Buttons[control.Index])
                    {
                        return true;
                    }

                    break;

                case ControlKind.Switch when control.Index < device.Switches.Length:
                    if (SwitchMatches(device.Switches[control.Index], (GameControllerSwitchPosition)control.Direction))
                    {
                        return true;
                    }

                    break;

                // ControlKind.Axis is never matched: it stays in the enum only so that a file
                // written before axes were dropped still deserializes.
            }
        }

        return false;
    }

    private void TryCapture(CaptureState capture, RawDeviceState[] devices)
    {
        foreach (var device in devices)
        {
            // Keyed by handle: each tick hands us a fresh snapshot object.
            if (!capture.Baseline.TryGetValue(device.Handle, out var baseline))
            {
                // One tick of history is needed before anything can be called an activation.
                capture.Baseline[device.Handle] = device;
                continue;
            }

            var control = FindActivation(device, baseline);
            if (control is not null)
            {
                capture.Result.TrySetResult(new CapturedControl(control, device.Name));
                return;
            }
        }
    }

    /// <summary>
    /// Finds the first control that moved since the capture began. Comparing against the baseline
    /// rather than against absolute values is what makes this work on unknown hardware: controls
    /// already held when listening started are ignored.
    /// </summary>
    /// <remarks>
    /// Buttons and hat directions only. Sticks and triggers are deliberately not bindable — they
    /// rest at values that drift, so they capture by accident and can sit permanently "held".
    /// </remarks>
    private static ControlRef? FindActivation(RawDeviceState device, RawDeviceState baseline)
    {
        for (var i = 0; i < device.Buttons.Length && i < baseline.Buttons.Length; i++)
        {
            if (device.Buttons[i] && !baseline.Buttons[i])
            {
                return new ControlRef(ControlKind.Button, i, 0, device.Vid, device.Pid);
            }
        }

        for (var i = 0; i < device.Switches.Length && i < baseline.Switches.Length; i++)
        {
            var position = device.Switches[i];
            if (position != GameControllerSwitchPosition.Center && position != baseline.Switches[i])
            {
                return new ControlRef(ControlKind.Switch, i, (int)position, device.Vid, device.Pid);
            }
        }

        return null;
    }

    /// <summary>
    /// Hats report diagonals, so a binding on Up also answers to UpLeft and UpRight; a binding
    /// captured on a diagonal stays exact.
    /// </summary>
    private static bool SwitchMatches(GameControllerSwitchPosition current, GameControllerSwitchPosition wanted)
    {
        if (wanted == GameControllerSwitchPosition.Center)
        {
            return false;
        }

        var mask = Components(wanted);
        return (Components(current) & mask) == mask;
    }

    [Flags]
    private enum SwitchComponents
    {
        None = 0,
        Up = 1,
        Right = 2,
        Down = 4,
        Left = 8,
    }

    private static SwitchComponents Components(GameControllerSwitchPosition position) => position switch
    {
        GameControllerSwitchPosition.Up => SwitchComponents.Up,
        GameControllerSwitchPosition.UpRight => SwitchComponents.Up | SwitchComponents.Right,
        GameControllerSwitchPosition.Right => SwitchComponents.Right,
        GameControllerSwitchPosition.DownRight => SwitchComponents.Down | SwitchComponents.Right,
        GameControllerSwitchPosition.Down => SwitchComponents.Down,
        GameControllerSwitchPosition.DownLeft => SwitchComponents.Down | SwitchComponents.Left,
        GameControllerSwitchPosition.Left => SwitchComponents.Left,
        GameControllerSwitchPosition.UpLeft => SwitchComponents.Up | SwitchComponents.Left,
        _ => SwitchComponents.None,
    };

    private async Task InvokeAsync(MediaAction action)
    {
        // A play/pause that could still turn out to be the first half of a double tap is neither
        // acted on nor reported until the window closes.
        if (action == MediaAction.PlayPause && DoubleTapToSkip)
        {
            RegisterTap();
            return;
        }

        await DispatchAsync(action);
    }

    /// <summary>
    /// Opens a double-tap window on the first press and counts the ones that land inside it. The
    /// wait runs detached: the poll loop awaits <see cref="InvokeAsync"/>, so blocking here would
    /// stall repeats and every other binding for the length of the window.
    /// </summary>
    private void RegisterTap()
    {
        lock (_taps)
        {
            _pendingTaps++;

            // A window is already open; that task will pick this press up.
            if (_pendingTaps > 1)
            {
                return;
            }
        }

        _ = ResolveTapsAsync();
    }

    private async Task ResolveTapsAsync()
    {
        try
        {
            await Task.Delay(DoubleTapWindow, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Shutting down; a queued toggle is not worth firing on the way out.
            return;
        }

        int taps;
        lock (_taps)
        {
            taps = _pendingTaps;
            _pendingTaps = 0;
        }

        await DispatchAsync(taps >= 2 ? MediaAction.Next : MediaAction.PlayPause);
    }

    private async Task DispatchAsync(MediaAction action)
    {
        ActionTriggered?.Invoke(action);

        switch (action)
        {
            case MediaAction.VolumeUp:
                AdjustVolume(VolumeStep);
                return;
            case MediaAction.VolumeDown:
                AdjustVolume(-VolumeStep);
                return;
        }

        var session = _session;
        if (session is null)
        {
            return;
        }

        try
        {
            switch (action)
            {
                case MediaAction.PlayPause:
                    await session.TryTogglePlayPauseAsync();
                    break;
                case MediaAction.Next:
                    await session.TrySkipNextAsync();
                    break;
                case MediaAction.Previous:
                    await session.TrySkipPreviousAsync();
                    break;
            }
        }
        catch (Exception)
        {
            // The session can disappear between the null check and the call; the
            // CurrentSessionChanged handler will hand us a fresh one.
        }
    }

    private void AttachToCurrentSession()
    {
        if (_session is not null)
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        }

        _session = _sessions?.GetCurrentSession();

        if (_session is not null)
        {
            _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        }

        _ = RefreshNowPlayingAsync();
    }

    private async Task RefreshNowPlayingAsync()
    {
        var session = _session;
        if (session is null)
        {
            NowPlayingChanged?.Invoke(NowPlaying.Nothing);
            return;
        }

        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            var playing = session.GetPlaybackInfo().PlaybackStatus ==
                          GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            NowPlayingChanged?.Invoke(new NowPlaying(
                string.IsNullOrWhiteSpace(properties.Title) ? "Unknown track" : properties.Title,
                properties.Artist ?? string.Empty,
                playing));
        }
        catch (Exception)
        {
            NowPlayingChanged?.Invoke(NowPlaying.Nothing);
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args) =>
        AttachToCurrentSession();

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) =>
        _ = RefreshNowPlayingAsync();

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) =>
        _ = RefreshNowPlayingAsync();

    private void RaiseControllers() =>
        ControllersChanged?.Invoke(_hub.Snapshot().Select(d => d.Name).ToArray());

    public void Dispose()
    {
        _hub.DevicesChanged -= RaiseControllers;
        _hub.Dispose();

        if (_sessions is not null)
        {
            _sessions.CurrentSessionChanged -= OnCurrentSessionChanged;
        }

        if (_session is not null)
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        }

        _capture?.Result.TrySetResult(null);

        _cts.Cancel();
        try
        {
            _pollLoop?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Cancellation.
        }

        _cts.Dispose();
    }

    private sealed class CaptureState
    {
        public TaskCompletionSource<CapturedControl?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Dictionary<IntPtr, RawDeviceState> Baseline { get; } = [];
    }

    /// <summary>
    /// Moves the music app's own mixer slider, leaving everything else at its current level. Falls
    /// back to the system volume when the app owns no audio session — it may be paused, or routing
    /// through something we cannot see.
    /// </summary>
    private void AdjustVolume(float delta)
    {
        var app = _session?.SourceAppUserModelId;

        if (string.IsNullOrEmpty(app) || !AudioSessions.TryAdjust(app, delta))
        {
            TapKey(delta > 0 ? VkVolumeUp : VkVolumeDown);
        }
    }

    private const byte VkVolumeDown = 0xAE;
    private const byte VkVolumeUp = 0xAF;
    private const uint KeyEventKeyUp = 0x0002;

    private static void TapKey(byte virtualKey)
    {
        keybd_event(virtualKey, 0, 0, nuint.Zero);
        keybd_event(virtualKey, 0, KeyEventKeyUp, nuint.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);
}