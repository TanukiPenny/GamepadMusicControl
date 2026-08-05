using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace GamepadMusicControl;

/// <summary>
/// Window behaviour that outlives a session. Bindings live in their own file; this is everything
/// else.
/// </summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GamepadMusicControl",
        "settings.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Closing the window hides it to the notification area instead of exiting.</summary>
    public bool CloseToTray { get; set; }

    /// <summary>Puts every app's mixer slider back to 100% once SteamVR shuts down.</summary>
    public bool RestoreVolumesOnSteamVrExit { get; set; }

    /// <summary>Two quick presses of the play/pause control skip to the next track.</summary>
    public bool DoubleTapToSkip { get; set; }

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception)
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception)
        {
            // Read-only profile; the setting still applies for this session.
        }
    }
}

public enum StartupStatus
{
    /// <summary>No Run entry.</summary>
    Disabled,

    /// <summary>Registered, pointing at this exe, and not suppressed.</summary>
    Enabled,

    /// <summary>Registered against a different exe — usually a moved, republished or deleted build.</summary>
    StalePath,

    /// <summary>Registered, but switched off in Task Manager or Settings > Apps > Startup.</summary>
    BlockedByWindows,
}

/// <summary>
/// The registry is the source of truth for launch-at-login — no local copy to drift out of sync with
/// what the user may have changed in Task Manager or Settings.
/// </summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// Windows records its own enabled/disabled flag here rather than touching the Run value, so a
    /// Run entry alone does not mean the app will actually launch.
    private const string ApprovedKey =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private const string ValueName = "GamepadMusicControl";

    /// <summary>Started by the Run key, so it should go straight to the tray.</summary>
    public const string MinimizedSwitch = "--minimized";

    public static StartupStatus GetStatus()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not string command)
            {
                return StartupStatus.Disabled;
            }

            if (!PointsAtThisExe(command))
            {
                return StartupStatus.StalePath;
            }

            return IsBlockedByWindows() ? StartupStatus.BlockedByWindows : StartupStatus.Enabled;
        }
        catch (Exception)
        {
            return StartupStatus.Disabled;
        }
    }

    /// <summary>
    /// Clears a registration that would not actually work, so the checkbox never claims the app
    /// starts with Windows when it does not. Returns the status found before any cleanup.
    /// </summary>
    public static StartupStatus Reconcile()
    {
        var status = GetStatus();

        if (status is StartupStatus.StalePath or StartupStatus.BlockedByWindows)
        {
            SetEnabled(false);
        }

        return status;
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                return;
            }

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }

            // Quoted: the path runs through Program Files often enough to matter.
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {MinimizedSwitch}");

            // Ticking the box is an explicit request to start with Windows, so lift any earlier
            // suppression — otherwise the Run entry exists and is silently ignored forever.
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception)
        {
            // Locked-down policy on the Run key; nothing else to do about it here.
        }
    }

    private static bool PointsAtThisExe(string command)
    {
        var path = ExtractPath(command);
        var current = Environment.ProcessPath;

        if (path.Length == 0 || string.IsNullOrEmpty(current))
        {
            return false;
        }

        try
        {
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // Malformed path in the registry counts as stale.
            return false;
        }
    }

    /// <summary>Pulls the exe out of a command line, which we always write quoted.</summary>
    private static string ExtractPath(string command)
    {
        command = command.Trim();

        if (!command.StartsWith('"'))
        {
            // Hand-edited, or written by an older build: take everything up to the first switch.
            var space = command.IndexOf(" -", StringComparison.Ordinal);
            return space < 0 ? command : command[..space].Trim();
        }

        var closing = command.IndexOf('"', 1);
        return closing < 0 ? string.Empty : command[1..closing];
    }

    /// <summary>
    /// The approval blob's first byte carries the flag: even values are enabled, odd are disabled.
    /// </summary>
    private static bool IsBlockedByWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return key?.GetValue(ValueName) is byte[] { Length: > 0 } flags && (flags[0] & 1) != 0;
    }
}