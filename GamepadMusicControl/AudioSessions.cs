using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GamepadMusicControl;

/// <summary>
/// Per-application volume via the Core Audio session API. Windows keeps one volume slider per
/// audio session — the same ones the Volume Mixer shows — so the music app can be nudged without
/// touching the master level.
/// </summary>
/// <remarks>
/// The interfaces below are declared only as far as the methods actually called: COM dispatch is by
/// vtable order, so every preceding method must still be present and in the right place, but the
/// trailing ones can be left off.
/// <para>
/// Every method needs <see cref="PreserveSigAttribute"/>. Without it the runtime treats the declared
/// int as a [retval] out-param and swallows the HRESULT, which quietly breaks the one method whose
/// answer *is* its HRESULT: IsSystemSoundsSession reports S_OK for every session, so nothing ever
/// matches.
/// </para>
/// </remarks>
internal static class AudioSessions
{
    private const int Render = 0;
    private const int Multimedia = 1;
    private const uint ClsCtxAll = 23;
    private const int Ok = 0;

    /// <summary>
    /// Shifts the volume of every audio session belonging to <paramref name="appUserModelId"/>.
    /// Returns false when the app owns no audio session, which is the caller's cue to fall back to
    /// the system volume.
    /// </summary>
    public static bool TryAdjust(string appUserModelId, float delta)
    {
        // A UWP id looks like "Package_hash!App"; the session identifier only carries the first half.
        var identity = appUserModelId.Split('!')[0];
        if (identity.Length == 0)
        {
            return false;
        }

        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out var device) != Ok)
            {
                return false;
            }

            var iid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var activated) != Ok)
            {
                return false;
            }

            var manager = (IAudioSessionManager2)activated;
            if (manager.GetSessionEnumerator(out var sessions) != Ok || sessions.GetCount(out var count) != Ok)
            {
                return false;
            }

            var adjusted = false;
            for (var i = 0; i < count; i++)
            {
                // Browsers and chat apps hold several sessions at once; move all of them together.
                if (sessions.GetSession(i, out var session) == Ok && Adjust(session, identity, delta))
                {
                    adjusted = true;
                }
            }

            return adjusted;
        }
        catch (Exception)
        {
            // COM is best-effort here; the system-volume fallback covers us.
            return false;
        }
    }

    private static bool Adjust(IAudioSessionControl session, string identity, float delta)
    {
        if (session is not IAudioSessionControl2 control || !Matches(control, identity))
        {
            return false;
        }

        if (control is not ISimpleAudioVolume volume || volume.GetMasterVolume(out var level) != Ok)
        {
            return false;
        }

        var context = Guid.Empty;
        return volume.SetMasterVolume(Math.Clamp(level + delta, 0f, 1f), ref context) == Ok;
    }

    private static bool Matches(IAudioSessionControl2 control, string identity)
    {
        // S_OK means this *is* the system sounds session, which is never the music app.
        if (control.IsSystemSoundsSession() == Ok)
        {
            return false;
        }

        if (control.GetProcessId(out var pid) == Ok && pid != 0)
        {
            try
            {
                // "Spotify.exe" from the media session vs "Spotify" from the process.
                var name = Process.GetProcessById((int)pid).ProcessName;
                if (name.Length > 0 && identity.Contains(name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Process already gone, or not ours to inspect.
            }
        }

        // Packaged apps run under a host process whose name matches nothing; their session
        // identifier carries the package family name instead.
        return control.GetSessionIdentifier(out var sessionId) == Ok &&
               sessionId is not null &&
               sessionId.Contains(identity, StringComparison.OrdinalIgnoreCase);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IntPtr sessionControl);

        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out IntPtr audioVolume);

        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);

        [PreserveSig] int GetSession(int index, out IAudioSessionControl session);
    }

    /// <summary>Never called directly — only ever queried up to <see cref="IAudioSessionControl2"/>.</summary>
    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl;

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);

        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);

        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);

        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig] int GetGroupingParam(out Guid groupingParam);

        [PreserveSig] int SetGroupingParam(ref Guid grouping, ref Guid eventContext);

        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

        [PreserveSig] int GetProcessId(out uint pid);

        [PreserveSig] int IsSystemSoundsSession();

        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);

        [PreserveSig] int GetMasterVolume(out float level);

        [PreserveSig] int SetMute(bool mute, ref Guid eventContext);

        [PreserveSig] int GetMute(out bool mute);
    }
}
