using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// The controller for the panel in Xbox mode, from two sources: Windows' raw input, which also reaches a program that is
/// not in front, and the panel's own page, whose web process is what Windows takes for the program in front while the
/// panel is out. For the panel and Desktop Mode; games have the real controller themselves.
/// </summary>
internal static class RawPad
{
    private static readonly object Gate = new();
    private static Native.XINPUT_GAMEPAD _pad; // of all controllers together
    private static readonly Dictionary<string, Native.XINPUT_GAMEPAD> Each = new(); // by controller (NameOf)
    private static uint _packet;
    private static bool _started;
    private static readonly Dictionary<IntPtr, (IntPtr Description, string Name)> Devices = new(); // raw input device -> its HID description (0: no Xbox controller)

    public static void Read(out Native.XINPUT_STATE state)
    {
        lock (Gate)
        {
            HidPad.Start();
            Start();
            state = new Native.XINPUT_STATE { dwPacketNumber = _packet, Gamepad = _pad };
            if (Environment.TickCount64 < _pageUntil) state.Gamepad.wButtons |= _page;
        }
    }

    private static readonly ManualResetEventSlim Listening = new();

    private static void Start()
    {
        lock (Gate) { if (_started) return; _started = true; }
        new Thread(Loop) { IsBackground = true, Name = "Sidebar.RawPad" }.Start();
    }

    /// <summary>
    /// Listens from now on, for as long as Sidebar runs. Windows closes a controller as soon as the last program that listens
    /// has gone, and cannot open one that is hidden: then nobody hears it again until it connects anew. So Sidebar listens
    /// itself before it hides anything, and does not rely on Steam or a game doing it.
    /// </summary>
    public static void Listen()
    {
        Start();
        if (!Listening.Wait(3000)) Log.Info("[controller] raw input has not started within 3 s");
    }

    private static ushort _page;
    private static long _pageUntil;

    /// <summary>What the panel's page sees pressed. It repeats itself while something is held, so a lost end cannot stick.</summary>
    public static void FromPage(ushort buttons)
    {
        lock (Gate) { _page = buttons; _pageUntil = Environment.TickCount64 + 300; }
        if (buttons != 0) Log.Once("rawpad-page", "[controller] Xbox mode: input through the panel's page");
    }

    private static void Loop()
    {
        try
        {
            var window = CreateWindowExW(0, "STATIC", "Sidebar.RawPad", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            // Game pad (1/5), also while another program is in front.
            var ask = new RAWINPUTDEVICE[] { new() { UsagePage = 1, Usage = 5, Flags = 0x100 /* RIDEV_INPUTSINK */, Target = window } };
            if (window == IntPtr.Zero || !RegisterRawInputDevices(ask, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            {
                Log.Info($"[controller] raw input not available ({Marshal.GetLastWin32Error()})");
                return;
            }
            Listening.Set();
            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == 0x00FF /* WM_INPUT */)
                    try { Input(msg.lParam); } catch (Exception ex) { Log.Once("rawpad", "[controller] raw input: " + ex.Message); }
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex) { Log.Error("[controller] raw input ended", ex); }
    }

    private static void Input(IntPtr handle)
    {
        const int header = 24, data = header + 8; // 64 bit: type, size, device, wParam; then the size and number of reports
        uint size = 0;
        GetRawInputData(handle, 0x10000003 /* RID_INPUT */, null, ref size, header);
        if (size <= data) return;
        var buffer = new byte[size];
        if (GetRawInputData(handle, 0x10000003, buffer, ref size, header) != size || BitConverter.ToInt32(buffer, 0) != 2 /* HID */) return;
        var (description, device) = DescriptionOf((IntPtr)BitConverter.ToInt64(buffer, 8));
        if (description == IntPtr.Zero) return;
        var length = BitConverter.ToInt32(buffer, header);
        var count = BitConverter.ToInt32(buffer, header + 4);
        if (length <= 0 || count <= 0 || data + (long)length * count > size) return;
        var report = new byte[length];
        Buffer.BlockCopy(buffer, data + (count - 1) * length, report, 0, length); // the latest one
        var pad = Decode(report, description);
        Take(device, pad);
        PadSources.Set(PadSources.Raw, pad, device);
        if (pad.wButtons != 0 && RealPad.InXboxMode) Log.Once("rawpad-input", "[controller] Xbox mode: input through raw input");
    }

    /// <summary>The latest state of one controller, from raw input or from the device itself (HidPad): they bring the same.</summary>
    internal static void Take(string device, Native.XINPUT_GAMEPAD pad)
    {
        lock (Gate)
        {
            pad = PadSources.Together(Each, device, pad);
            if (PadSources.Same(pad, _pad)) return;
            _pad = pad;
            _packet++;
        }
    }

    /// <summary>A controller has the same name whichever way it is read.</summary>
    internal static string NameOf(string path) => PadArrivals.InstanceId(path) ?? path.ToUpperInvariant();

    /// <summary>These controllers are there: one that has gone has nothing pressed any more.</summary>
    internal static void Keep(IEnumerable<string> paths)
    {
        var there = paths.Select(NameOf).ToHashSet();
        lock (Gate) foreach (var device in Each.Keys.Where(d => !there.Contains(d)).ToList()) Take(device, default);
        PadSources.Keep(there);
    }

    /// <summary>Whether Windows listens to this device (raw input). Not if it was hidden when it connected.</summary>
    public static bool Knows(string instanceId)
    {
        var entry = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        uint count = 0;
        if (GetRawInputDeviceList(null, ref count, entry) == uint.MaxValue) return true; // cannot be told: leave it alone
        var list = new RAWINPUTDEVICELIST[count + 16];
        count = (uint)list.Length;
        var got = GetRawInputDeviceList(list, ref count, entry);
        if (got == uint.MaxValue) return true;
        var part = instanceId.Replace('\\', '#');
        for (var i = 0; i < got; i++)
        {
            uint size = 0;
            GetRawInputDeviceInfoW(list[i].Device, 0x20000007 /* name */, IntPtr.Zero, ref size);
            if (size == 0) continue;
            var name = Marshal.AllocHGlobal((int)size * 2 + 2);
            try
            {
                if (GetRawInputDeviceInfoW(list[i].Device, 0x20000007, name, ref size) is not (0 or uint.MaxValue)
                    && (Marshal.PtrToStringUni(name) ?? "").Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
            }
            finally { Marshal.FreeHGlobal(name); }
        }
        return false;
    }

    private static (IntPtr Description, string Name) DescriptionOf(IntPtr device)
    {
        if (Devices.TryGetValue(device, out var known)) return known;
        var result = IntPtr.Zero;
        var path = "";
        uint size = 0;
        GetRawInputDeviceInfoW(device, 0x20000007 /* name */, IntPtr.Zero, ref size);
        if (size > 0)
        {
            var name = Marshal.AllocHGlobal((int)size * 2 + 2);
            GetRawInputDeviceInfoW(device, 0x20000007, name, ref size);
            path = Marshal.PtrToStringUni(name) ?? "";
            var xbox = path.Contains("IG_", StringComparison.OrdinalIgnoreCase) && IsReal(path);
            Marshal.FreeHGlobal(name);
            size = 0;
            GetRawInputDeviceInfoW(device, 0x20000005 /* HID description */, IntPtr.Zero, ref size);
            if (xbox && size > 0)
            {
                result = Marshal.AllocHGlobal((int)size); // kept: a controller is plugged in seldom
                if (GetRawInputDeviceInfoW(device, 0x20000005, result, ref size) == uint.MaxValue) { Marshal.FreeHGlobal(result); result = IntPtr.Zero; }
            }
        }
        return Devices[device] = (result, NameOf(path));
    }

    /// <summary>Not Sidebar's own virtual controller for a PlayStation one: everything would count twice.</summary>
    private static bool IsReal(string path)
    {
        try { return DriverPad.IsReal(Nefarius.Utilities.DeviceManagement.PnP.PnPDevice.GetDeviceByInterfaceId(path)); }
        catch { return true; }
    }

    // Buttons 1 to 10 of an Xbox controller: A B X Y LB RB View Menu left stick right stick; the D-pad is a hat switch.
    private static readonly ushort[] Bits = [0x1000, 0x2000, 0x4000, 0x8000, 0x0100, 0x0200, 0x0020, 0x0010, 0x0040, 0x0080];
    private static readonly ushort[] Hat = [0, 0x1, 0x1 | 0x8, 0x8, 0x8 | 0x2, 0x2, 0x2 | 0x4, 0x4, 0x4 | 0x1];

    internal static Native.XINPUT_GAMEPAD Decode(byte[] report, IntPtr description)
    {
        var pad = new Native.XINPUT_GAMEPAD();
        var usages = new ushort[32];
        var count = (uint)usages.Length;
        if (HidP_GetUsages(0, 9, 0, usages, ref count, description, report, (uint)report.Length) == Success)
            for (var i = 0; i < count; i++)
                if (usages[i] is >= 1 and <= 10) pad.wButtons |= Bits[usages[i] - 1];
        uint? Value(ushort usage) => HidP_GetUsageValue(0, 1, 0, usage, out var v, description, report, (uint)report.Length) == Success ? v : null;
        if (Value(0x39) is uint hat && hat < Hat.Length) pad.wButtons |= Hat[hat];
        if (Value(0x30) is uint x and <= 65535) pad.sThumbLX = (short)((int)x - 32768);
        if (Value(0x31) is uint y and <= 65535) pad.sThumbLY = (short)(32767 - (int)y);
        if (Value(0x33) is uint rx and <= 65535) pad.sThumbRX = (short)((int)rx - 32768);
        if (Value(0x34) is uint ry and <= 65535) pad.sThumbRY = (short)(32767 - (int)ry);
        // Both triggers share one axis: the left one pulls it up from the middle, the right one down (both at once cancel out).
        if (Value(0x32) is uint z and <= 65535)
        {
            var pull = ((int)z - 32768) * 255 / 32640;
            pad.bLeftTrigger = (byte)Math.Clamp(pull, 0, 255);
            pad.bRightTrigger = (byte)Math.Clamp(-pull, 0, 255);
        }
        return pad;
    }

    private const int Success = 0x00110000; // HIDP_STATUS_SUCCESS

    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICELIST { public IntPtr Device; public uint Type; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? list, ref uint count, uint size);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr input, uint command, [Out] byte[]? data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, IntPtr data, ref uint size);
    [DllImport("hid.dll")] private static extern int HidP_GetUsages(int type, ushort page, ushort collection, [Out] ushort[] usages, ref uint count, IntPtr description, byte[] report, uint length);
    [DllImport("hid.dll")] private static extern int HidP_GetUsageValue(int type, ushort page, ushort collection, ushort usage, out uint value, IntPtr description, byte[] report, uint length);
}
