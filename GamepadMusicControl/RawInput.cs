using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using Windows.Gaming.Input;

namespace GamepadMusicControl;

/// <summary>One device's controls copied out at a moment in time.</summary>
internal sealed record RawDeviceState(
    IntPtr Handle,
    ushort Vid,
    ushort Pid,
    string Name,
    bool[] Buttons,
    GameControllerSwitchPosition[] Switches,
    double[] Axes);

/// <summary>
/// Reads game controllers through Raw Input rather than Windows.Gaming.Input.
/// </summary>
/// <remarks>
/// Windows.Gaming.Input is built for the UWP model, where input is delivered only to the foreground
/// app — fine for a game, useless for a background media remote. Raw Input registered with
/// RIDEV_INPUTSINK explicitly delivers to a window that is not in the foreground, which is the whole
/// reason for the interop below. Reports are decoded with HidP_*, so any HID gamepad or joystick
/// works regardless of button, axis or hat count.
/// </remarks>
internal sealed class RawInputHub : IDisposable
{
    private const int WmInput = 0x00FF;
    private const int WmInputDeviceChange = 0x00FE;
    private const int RimTypeHid = 2;
    private const int RidInput = 0x10000003;
    private const int RidiPreparsedData = 0x20000005;
    private const int RidiDeviceName = 0x20000007;
    private const int RidiDeviceInfo = 0x2000000B;
    private const int RidevInputSink = 0x00000100;
    private const int RidevDevNotify = 0x00002000;
    private const int HidpInput = 0;
    private const int HidpStatusSuccess = 0x00110000;
    private const ushort UsagePageGeneric = 0x01;
    private const ushort UsagePageButton = 0x09;
    private const ushort UsageJoystick = 0x04;
    private const ushort UsageGamepad = 0x05;
    private const ushort UsageHatSwitch = 0x39;

    private readonly Dictionary<IntPtr, RawDevice> _devices = [];
    private readonly Lock _lock = new();

    private HwndSource? _source;
    private IntPtr _hwnd;

    public event Action? DevicesChanged;

    /// <summary>Registers for background input on <paramref name="hwnd"/> and enumerates what is already attached.</summary>
    public void Attach(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        var registrations = new[]
        {
            new RawInputDevice
            {
                UsagePage = UsagePageGeneric,
                Usage = UsageJoystick,
                Flags = RidevInputSink | RidevDevNotify,
                Target = hwnd,
            },
            new RawInputDevice
            {
                UsagePage = UsagePageGeneric,
                Usage = UsageGamepad,
                Flags = RidevInputSink | RidevDevNotify,
                Target = hwnd,
            },
        };

        RegisterRawInputDevices(registrations, registrations.Length, Marshal.SizeOf<RawInputDevice>());

        EnumerateExisting();
    }

    public RawDeviceState[] Snapshot()
    {
        lock (_lock)
        {
            return _devices.Values.Select(d => d.Snapshot()).ToArray();
        }
    }

    private void EnumerateExisting()
    {
        uint count = 0;
        var entrySize = Marshal.SizeOf<RawInputDeviceList>();

        if (GetRawInputDeviceList(null, ref count, entrySize) != 0 || count == 0)
        {
            return;
        }

        var list = new RawInputDeviceList[count];
        if (GetRawInputDeviceList(list, ref count, entrySize) == unchecked((uint)-1))
        {
            return;
        }

        var added = false;
        for (var i = 0; i < count; i++)
        {
            if (list[i].Type == RimTypeHid && TryAdd(list[i].Device))
            {
                added = true;
            }
        }

        if (added)
        {
            DevicesChanged?.Invoke();
        }
    }

    private bool TryAdd(IntPtr handle)
    {
        lock (_lock)
        {
            if (_devices.ContainsKey(handle))
            {
                return false;
            }
        }

        var device = RawDevice.TryCreate(handle);
        if (device is null)
        {
            return false;
        }

        lock (_lock)
        {
            return _devices.TryAdd(handle, device);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmInput:
                OnInput(lParam);
                break;

            case WmInputDeviceChange:
                OnDeviceChange(wParam.ToInt32(), lParam);
                break;
        }

        return IntPtr.Zero;
    }

    private void OnDeviceChange(int change, IntPtr handle)
    {
        const int arrival = 1;

        if (change == arrival)
        {
            if (TryAdd(handle))
            {
                DevicesChanged?.Invoke();
            }

            return;
        }

        bool removed;
        lock (_lock)
        {
            removed = _devices.Remove(handle, out var device);
            device?.Dispose();
        }

        if (removed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private void OnInput(IntPtr rawInputHandle)
    {
        uint size = 0;
        var headerSize = Marshal.SizeOf<RawInputHeader>();

        if (GetRawInputData(rawInputHandle, RidInput, IntPtr.Zero, ref size, headerSize) != 0 || size == 0)
        {
            return;
        }

        var buffer = new byte[size];
        if (GetRawInputData(rawInputHandle, RidInput, buffer, ref size, headerSize) != size)
        {
            return;
        }

        // Everything below indexes fixed offsets into the header and the RAWHID fields that follow
        // it; a short buffer would throw out of a WndProc hook.
        if (size < headerSize + 8)
        {
            return;
        }

        var type = BitConverter.ToInt32(buffer, 0);
        if (type != RimTypeHid)
        {
            return;
        }

        // RAWINPUTHEADER: dwType, dwSize, hDevice, wParam. The handle sits one pointer in.
        var handle = IntPtr.Size == 8
            ? (IntPtr)BitConverter.ToInt64(buffer, 8)
            : (IntPtr)BitConverter.ToInt32(buffer, 8);

        RawDevice? device;
        lock (_lock)
        {
            _devices.TryGetValue(handle, out device);
        }

        // A device can report before its arrival notification lands.
        if (device is null)
        {
            if (!TryAdd(handle))
            {
                return;
            }

            lock (_lock)
            {
                _devices.TryGetValue(handle, out device);
            }

            DevicesChanged?.Invoke();

            if (device is null)
            {
                return;
            }
        }

        // RAWHID: dwSizeHid, dwCount, then dwCount packed reports back to back.
        var reportSize = BitConverter.ToInt32(buffer, headerSize);
        var reportCount = BitConverter.ToInt32(buffer, headerSize + 4);
        var offset = headerSize + 8;

        // Widened to long deliberately: reportSize * reportCount as int can overflow to a negative
        // value, which would pass a naive bounds check and then index wildly.
        if (reportSize <= 0 || reportCount <= 0 ||
            offset + ((long)reportSize * reportCount) > buffer.Length)
        {
            return;
        }

        lock (_lock)
        {
            for (var i = 0; i < reportCount; i++)
            {
                device.Parse(buffer, offset + (i * reportSize), reportSize);
            }
        }
    }

    public void Dispose()
    {
        _source?.RemoveHook(WndProc);

        // RIDEV_REMOVE requires a null target.
        if (_hwnd != IntPtr.Zero)
        {
            var removal = new[]
            {
                new RawInputDevice { UsagePage = UsagePageGeneric, Usage = UsageJoystick, Flags = 0x00000001, Target = IntPtr.Zero },
                new RawInputDevice { UsagePage = UsagePageGeneric, Usage = UsageGamepad, Flags = 0x00000001, Target = IntPtr.Zero },
            };

            RegisterRawInputDevices(removal, removal.Length, Marshal.SizeOf<RawInputDevice>());
        }

        lock (_lock)
        {
            foreach (var device in _devices.Values)
            {
                device.Dispose();
            }

            _devices.Clear();
        }
    }

    /// <summary>
    /// A single HID controller: its preparsed report descriptor, the layout derived from it, and the
    /// most recent decoded state.
    /// </summary>
    private sealed class RawDevice : IDisposable
    {
        private IntPtr _preparsed;
        private ushort _buttonUsageMin;
        private HidpValueCaps[] _axisCaps = [];
        private HidpValueCaps[] _hatCaps = [];
        private UsageAndPage[] _usageBuffer = [];

        private RawDevice(IntPtr handle, ushort vid, ushort pid, string name)
        {
            Handle = handle;
            Vid = vid;
            Pid = pid;
            Name = name;
        }

        public IntPtr Handle { get; }

        public ushort Vid { get; }

        public ushort Pid { get; }

        public string Name { get; }

        private bool[] Buttons { get; set; } = [];

        private GameControllerSwitchPosition[] Switches { get; set; } = [];

        private double[] Axes { get; set; } = [];

        public static RawDevice? TryCreate(IntPtr handle)
        {
            try
            {
                var info = new RidDeviceInfo { Size = Marshal.SizeOf<RidDeviceInfo>() };
                var infoSize = info.Size;
                if (GetRawInputDeviceInfo(handle, RidiDeviceInfo, ref info, ref infoSize) <= 0 ||
                    info.Type != RimTypeHid)
                {
                    return null;
                }

                // Only real game controllers; the same usage page carries keyboards and pointers.
                if (info.UsagePage != UsagePageGeneric ||
                    (info.Usage != UsageJoystick && info.Usage != UsageGamepad))
                {
                    return null;
                }

                var device = new RawDevice(
                    handle,
                    (ushort)info.VendorId,
                    (ushort)info.ProductId,
                    ReadName(handle, info.VendorId, info.ProductId));

                if (device.Initialize())
                {
                    return device;
                }

                // Initialize may have allocated the preparsed buffer before giving up, and a
                // device we never return is never disposed by anyone else.
                device.Dispose();
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Derives button count, axis list and hat list from the report descriptor.</summary>
        private bool Initialize()
        {
            uint size = 0;
            if (GetRawInputDeviceInfo(Handle, RidiPreparsedData, IntPtr.Zero, ref size) != 0 || size == 0)
            {
                return false;
            }

            _preparsed = Marshal.AllocHGlobal((int)size);
            if (GetRawInputDeviceInfo(Handle, RidiPreparsedData, _preparsed, ref size) == unchecked((uint)-1))
            {
                return false;
            }

            if (HidP_GetCaps(_preparsed, out var caps) != HidpStatusSuccess)
            {
                return false;
            }

            ReadButtonLayout(caps);
            ReadValueLayout(caps);

            var maxUsages = HidP_MaxUsageListLength(HidpInput, 0, _preparsed);
            _usageBuffer = new UsageAndPage[Math.Max(maxUsages, 1)];

            return Buttons.Length > 0 || Axes.Length > 0 || Switches.Length > 0;
        }

        private void ReadButtonLayout(HidpCaps caps)
        {
            if (caps.NumberInputButtonCaps == 0)
            {
                return;
            }

            var buttonCaps = new HidpButtonCaps[caps.NumberInputButtonCaps];
            var length = caps.NumberInputButtonCaps;
            if (HidP_GetButtonCaps(HidpInput, buttonCaps, ref length, _preparsed) != HidpStatusSuccess)
            {
                return;
            }

            ushort min = ushort.MaxValue;
            ushort max = 0;

            for (var i = 0; i < length; i++)
            {
                if (buttonCaps[i].UsagePage != UsagePageButton)
                {
                    continue;
                }

                var low = buttonCaps[i].UsageMin;
                var high = buttonCaps[i].IsRange != 0 ? buttonCaps[i].UsageMax : buttonCaps[i].UsageMin;

                min = Math.Min(min, low);
                max = Math.Max(max, high);
            }

            if (min > max)
            {
                return;
            }

            _buttonUsageMin = min;
            Buttons = new bool[max - min + 1];
        }

        private void ReadValueLayout(HidpCaps caps)
        {
            if (caps.NumberInputValueCaps == 0)
            {
                return;
            }

            var valueCaps = new HidpValueCaps[caps.NumberInputValueCaps];
            var length = caps.NumberInputValueCaps;
            if (HidP_GetValueCaps(HidpInput, valueCaps, ref length, _preparsed) != HidpStatusSuccess)
            {
                return;
            }

            var axes = new List<HidpValueCaps>();
            var hats = new List<HidpValueCaps>();

            for (var i = 0; i < length; i++)
            {
                var cap = valueCaps[i];

                // Ranged value caps describe several usages at once; each becomes its own axis.
                var first = cap.UsageMin;
                var last = cap.IsRange != 0 ? cap.UsageMax : cap.UsageMin;

                for (var usage = first; usage <= last; usage++)
                {
                    var single = cap;
                    single.UsageMin = usage;
                    single.IsRange = 0;

                    if (cap.UsagePage == UsagePageGeneric && usage == UsageHatSwitch)
                    {
                        hats.Add(single);
                    }
                    else
                    {
                        axes.Add(single);
                    }
                }
            }

            _axisCaps = axes.ToArray();
            _hatCaps = hats.ToArray();
            Axes = new double[_axisCaps.Length];
            Switches = new GameControllerSwitchPosition[_hatCaps.Length];

            // Sticks rest centred; without this they read as fully deflected until first moved.
            Array.Fill(Axes, 0.5);
        }

        public void Parse(byte[] buffer, int offset, int length)
        {
            var report = new byte[length];
            Array.Copy(buffer, offset, report, 0, length);

            ParseButtons(report);
            ParseValues(report);
        }

        private void ParseButtons(byte[] report)
        {
            if (Buttons.Length == 0)
            {
                return;
            }

            Array.Clear(Buttons);

            var count = (uint)_usageBuffer.Length;
            if (HidP_GetUsagesEx(HidpInput, 0, _usageBuffer, ref count, _preparsed, report, (uint)report.Length)
                != HidpStatusSuccess)
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                if (_usageBuffer[i].UsagePage != UsagePageButton)
                {
                    continue;
                }

                var index = _usageBuffer[i].Usage - _buttonUsageMin;
                if (index >= 0 && index < Buttons.Length)
                {
                    Buttons[index] = true;
                }
            }
        }

        private void ParseValues(byte[] report)
        {
            for (var i = 0; i < _axisCaps.Length; i++)
            {
                if (TryReadValue(_axisCaps[i], report, out var raw))
                {
                    Axes[i] = Normalize(_axisCaps[i], raw);
                }
            }

            for (var i = 0; i < _hatCaps.Length; i++)
            {
                Switches[i] = TryReadValue(_hatCaps[i], report, out var raw)
                    ? ToSwitchPosition(_hatCaps[i], raw)
                    : GameControllerSwitchPosition.Center;
            }
        }

        private bool TryReadValue(HidpValueCaps cap, byte[] report, out long value)
        {
            value = 0;

            if (HidP_GetUsageValue(HidpInput, cap.UsagePage, 0, cap.UsageMin, out var raw, _preparsed, report,
                    (uint)report.Length) != HidpStatusSuccess)
            {
                return false;
            }

            value = raw;

            // Signed axes arrive as an unsigned field of BitSize bits.
            if (cap.LogicalMin < 0 && cap.BitSize is > 0 and < 32)
            {
                var signBit = 1L << (cap.BitSize - 1);
                if ((value & signBit) != 0)
                {
                    value -= 1L << cap.BitSize;
                }
            }

            return true;
        }

        /// <summary>
        /// Logical maximum, corrected for the usual HID quirk: a full-width unsigned field stores its
        /// maximum signed, so a 16-bit axis reports 65535 as -1. Without this an Xbox pad's sticks
        /// look like an empty range and read as permanently centred.
        /// </summary>
        private static long EffectiveMax(HidpValueCaps cap)
        {
            if (cap.LogicalMax >= cap.LogicalMin || cap.LogicalMin < 0 || cap.BitSize is <= 0 or > 32)
            {
                return cap.LogicalMax;
            }

            return (uint)cap.LogicalMax & ((1L << cap.BitSize) - 1);
        }

        /// <summary>Scales a raw axis onto 0..1, matching what the binding layer expects.</summary>
        private static double Normalize(HidpValueCaps cap, long value)
        {
            double min = cap.LogicalMin;
            double max = EffectiveMax(cap);

            if (max <= min)
            {
                return 0.5;
            }

            return Math.Clamp((value - min) / (max - min), 0.0, 1.0);
        }

        /// <summary>
        /// Hats report a direction index over their logical range — 8 positions on most pads, 4 on
        /// some — plus an out-of-range value when centred.
        /// </summary>
        private static GameControllerSwitchPosition ToSwitchPosition(HidpValueCaps cap, long value)
        {
            var range = EffectiveMax(cap) - cap.LogicalMin + 1;
            var offset = value - cap.LogicalMin;

            if (range <= 0 || offset < 0 || offset >= range)
            {
                return GameControllerSwitchPosition.Center;
            }

            return (offset * 8 / range) switch
            {
                0 => GameControllerSwitchPosition.Up,
                1 => GameControllerSwitchPosition.UpRight,
                2 => GameControllerSwitchPosition.Right,
                3 => GameControllerSwitchPosition.DownRight,
                4 => GameControllerSwitchPosition.Down,
                5 => GameControllerSwitchPosition.DownLeft,
                6 => GameControllerSwitchPosition.Left,
                7 => GameControllerSwitchPosition.UpLeft,
                _ => GameControllerSwitchPosition.Center,
            };
        }

        public RawDeviceState Snapshot() => new(
            Handle,
            Vid,
            Pid,
            Name,
            (bool[])Buttons.Clone(),
            (GameControllerSwitchPosition[])Switches.Clone(),
            (double[])Axes.Clone());

        /// <summary>
        /// The product string, or the ids when a device will not give one up — Bluetooth pads often
        /// refuse, and "Controller" alone cannot tell two of them apart.
        /// </summary>
        private static string ReadName(IntPtr handle, int vid, int pid)
        {
            var fallback = $"Controller {vid:X4}:{pid:X4}";

            uint size = 0;
            if (GetRawInputDeviceInfo(handle, RidiDeviceName, IntPtr.Zero, ref size) != 0 || size == 0)
            {
                return fallback;
            }

            var path = new StringBuilder((int)size + 1);
            if (GetRawInputDeviceInfo(handle, RidiDeviceName, path, ref size) == unchecked((uint)-1))
            {
                return fallback;
            }

            // The device path is unreadable; the product string is what users recognise.
            var file = CreateFile(path.ToString(), 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (file == InvalidHandle)
            {
                return fallback;
            }

            try
            {
                var product = new StringBuilder(256);
                if (HidD_GetProductString(file, product, (uint)(product.Capacity * 2)) && product.Length > 0)
                {
                    return product.ToString().Trim();
                }
            }
            finally
            {
                CloseHandle(file);
            }

            return fallback;
        }

        public void Dispose()
        {
            if (_preparsed != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_preparsed);
                _preparsed = IntPtr.Zero;
            }
        }
    }

    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public int Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDeviceList
    {
        public IntPtr Device;
        public int Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public int Type;
        public int Size;
        public IntPtr Device;
        public IntPtr Param;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct RidDeviceInfo
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(4)] public int Type;
        [FieldOffset(8)] public int VendorId;
        [FieldOffset(12)] public int ProductId;
        [FieldOffset(20)] public ushort UsagePage;
        [FieldOffset(22)] public ushort Usage;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct HidpCaps
    {
        [FieldOffset(46)] public ushort NumberInputButtonCaps;
        [FieldOffset(48)] public ushort NumberInputValueCaps;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct HidpButtonCaps
    {
        [FieldOffset(0)] public ushort UsagePage;
        [FieldOffset(12)] public byte IsRange;
        [FieldOffset(56)] public ushort UsageMin;
        [FieldOffset(58)] public ushort UsageMax;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct HidpValueCaps
    {
        [FieldOffset(0)] public ushort UsagePage;
        [FieldOffset(12)] public byte IsRange;
        [FieldOffset(18)] public ushort BitSize;
        [FieldOffset(40)] public int LogicalMin;
        [FieldOffset(44)] public int LogicalMax;
        [FieldOffset(56)] public ushort UsageMin;
        [FieldOffset(58)] public ushort UsageMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UsageAndPage
    {
        public ushort Usage;
        public ushort UsagePage;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices([In] RawInputDevice[] devices, int count, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceList([Out] RawInputDeviceList[]? list, ref uint count, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr rawInput, int command, IntPtr data, ref uint size, int headerSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr rawInput, int command, [Out] byte[] data, ref uint size, int headerSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceInfo(IntPtr device, int command, IntPtr data, ref uint size);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr device, int command, StringBuilder data, ref uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetRawInputDeviceInfo(IntPtr device, int command, ref RidDeviceInfo data, ref int size);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, out HidpCaps caps);

    [DllImport("hid.dll")]
    private static extern int HidP_GetButtonCaps(int reportType, [Out] HidpButtonCaps[] caps, ref ushort length, IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int reportType, [Out] HidpValueCaps[] caps, ref ushort length, IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsagesEx(int reportType, ushort linkCollection, [Out] UsageAndPage[] list,
        ref uint length, IntPtr preparsed, [In] byte[] report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint value, IntPtr preparsed, [In] byte[] report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern int HidP_MaxUsageListLength(int reportType, ushort usagePage, IntPtr preparsed);

    [DllImport("hid.dll", CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetProductString(IntPtr device, StringBuilder buffer, uint length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
