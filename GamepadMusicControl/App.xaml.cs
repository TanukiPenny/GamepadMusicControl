using System.Runtime.InteropServices;
using System.Windows;

// Every P/Invoke in this assembly targets a Windows system library. user32 and kernel32 are
// KnownDLLs and always come from System32, but hid.dll and dwmapi.dll are not — by default they
// would be searched for next to the executable first. That matters for a single-file app people
// drop into Downloads: a planted hid.dll beside it would be loaded into the process. Pinning the
// search path to System32 removes that.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GamepadMusicControl;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
}
