using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Gaming.Input;

namespace GamepadMusicControl;

public enum ControlKind
{
    Button,
    Switch,
    Axis,
}

/// <summary>
/// Identifies one physical control on a controller.
/// </summary>
/// <param name="Direction">
/// Unused for buttons; the <see cref="GameControllerSwitchPosition"/> for hats; the sign of travel
/// away from rest for axes.
/// </param>
/// <param name="Vid">
/// Hardware vendor id of the controller this was captured on. Bindings are always pinned to their
/// device: index 3 is a face button on one pad and a trigger axis on the next, so an axis binding
/// replayed against other hardware would sit permanently "held".
/// </param>
public sealed record ControlRef(ControlKind Kind, int Index, int Direction, ushort Vid, ushort Pid)
{
    public string Describe() => Kind switch
    {
        ControlKind.Button => $"Button {Index + 1}",
        ControlKind.Switch => $"Hat {Index + 1} {(GameControllerSwitchPosition)Direction}",
        ControlKind.Axis => $"Axis {Index + 1} {(Direction > 0 ? "+" : "-")}",
        _ => "?",
    };
}

public sealed class InputBinding
{
    public MediaAction Action { get; init; }

    /// <summary>Null once the user clears the binding; the action simply stops firing.</summary>
    public ControlRef? Control { get; set; }

    /// <summary>Display only — remembered so the row still names its pad while it is unplugged.</summary>
    public string? DeviceName { get; set; }

    public string Describe() => Control?.Describe() ?? "unbound";
}

/// <summary>Loads and saves bindings under %AppData%, falling back to the defaults.</summary>
public static class BindingStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GamepadMusicControl",
        "bindings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// One row per action, all unbound. Guessing an Xbox layout only pays off on Xbox pads and
    /// silently misfires everywhere else, so the user binds what they actually have.
    /// </summary>
    public static List<InputBinding> Defaults() =>
    [
        new() { Action = MediaAction.PlayPause },
        new() { Action = MediaAction.Next },
        new() { Action = MediaAction.Previous },
        new() { Action = MediaAction.VolumeUp },
        new() { Action = MediaAction.VolumeDown },
    ];

    /// <summary>
    /// Bumped when control indices change meaning. Raw Input numbers buttons, axes and hats from the
    /// HID report descriptor, which does not agree with what Windows.Gaming.Input reported, so
    /// earlier files are discarded rather than silently pointing at the wrong controls.
    /// </summary>
    private const int CurrentVersion = 2;

    private sealed class BindingFile
    {
        public int Version { get; set; }

        public List<InputBinding> Bindings { get; set; } = [];
    }

    public static List<InputBinding> Load()
    {
        var bindings = Defaults();

        try
        {
            if (!File.Exists(FilePath))
            {
                return bindings;
            }

            // A version 1 file is a bare array and fails to bind here, which is the intended outcome.
            var file = JsonSerializer.Deserialize<BindingFile>(File.ReadAllText(FilePath), Options);
            if (file is null || file.Version != CurrentVersion)
            {
                return bindings;
            }

            var saved = file.Bindings;

            // Keep the defaults as the skeleton so a stale or partial file can never drop an action.
            foreach (var binding in bindings)
            {
                var match = saved.FirstOrDefault(s => s.Action == binding.Action);
                if (match is null)
                {
                    continue;
                }

                // Axes are no longer bindable; an old one would sit in the list doing nothing.
                if (match.Control?.Kind == ControlKind.Axis)
                {
                    continue;
                }

                binding.Control = match.Control;
                binding.DeviceName = match.DeviceName;
            }
        }
        catch (Exception)
        {
            // Unreadable or corrupt settings are not worth failing startup over.
        }

        return bindings;
    }

    public static void Save(IEnumerable<InputBinding> bindings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            var file = new BindingFile { Version = CurrentVersion, Bindings = bindings.ToList() };
            File.WriteAllText(FilePath, JsonSerializer.Serialize(file, Options));
        }
        catch (Exception)
        {
            // Read-only profile or roaming hiccup; bindings still apply for this session.
        }
    }
}