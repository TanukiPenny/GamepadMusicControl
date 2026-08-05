using System.Diagnostics;

namespace GamepadMusicControl;

/// <summary>
/// Raises <see cref="Closed"/> when SteamVR shuts down.
/// </summary>
/// <remarks>
/// Polls by process name rather than subscribing to <see cref="Process.Exited"/>: the handle needed
/// for the event is not always ours to open, and SteamVR is restarted often enough that a watcher
/// keyed to one process object would only ever work for the first session.
/// </remarks>
public sealed class SteamVrWatcher : IDisposable
{
    /// vrmonitor is the SteamVR status window, vrserver the runtime behind it. Either one running
    /// counts as SteamVR being up; a normal shutdown takes both down together.
    private static readonly string[] ProcessNames = ["vrmonitor", "vrserver"];

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// Closing SteamVR tears down the headset's audio device, and Windows moves the sessions that
    /// were playing to it onto another output. Acting immediately would miss those.
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _cts = new();

    private Task? _watchLoop;
    private bool _wasRunning;

    /// <summary>Suspends the notification without tearing down the watch loop.</summary>
    public bool Enabled { get; set; }

    public event Action? Closed;

    public void Start() => _watchLoop ??= Task.Run(() => WatchAsync(_cts.Token));

    private async Task WatchAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PollInterval);

        // SteamVR already being up at startup is the normal case for an app that launches with
        // Windows, and its eventual shutdown is exactly the edge we are here for.
        _wasRunning = IsRunning();

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var running = IsRunning();
                var closed = _wasRunning && !running;
                _wasRunning = running;

                // State is tracked even while disabled, so ticking the box later never replays an
                // edge that happened while it was off.
                if (!closed || !Enabled)
                {
                    continue;
                }

                await Task.Delay(SettleDelay, ct);
                Closed?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private static bool IsRunning()
    {
        foreach (var name in ProcessNames)
        {
            Process[] found;
            try
            {
                found = Process.GetProcessesByName(name);
            }
            catch (Exception)
            {
                // Process enumeration can fail transiently; treat it as nothing found.
                continue;
            }

            var running = found.Length > 0;
            foreach (var process in found)
            {
                process.Dispose();
            }

            if (running)
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        _cts.Cancel();

        try
        {
            _watchLoop?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Cancellation.
        }

        _cts.Dispose();
    }
}
