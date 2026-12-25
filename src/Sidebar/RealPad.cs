using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// Reads the real controller straight from its driver. In Xbox mode (full screen experience) Windows' XInput reports a
/// controller as connected but with nothing pressed to every program it does not take for the one being used, so neither
/// the panel nor the virtual controller got any input there. The driver is asked the same question XInput asks it; if it
/// has nothing either, the controller's HID reports are read. Only reading: nothing is changed on the controller.
/// XInput stays for what cannot be read this way and for more than one controller (whose slots only XInput knows).
/// </summary>
internal static class RealPad
{
    /// <summary>The device paths of the real controllers: the XInput (XUSB) and the HID one. Set by ControllerBridge.</summary>
    public static Func<(List<string> Xusb, List<string> Hid)>? Paths;

    private static readonly object Gate = new();
    private static SafeFileHandle? _xusb;
    private static byte _index;
    private static HidPad? _hid;
    private static DateTime _nextOpen = DateTime.MinValue, _heldUntil = DateTime.MinValue;
    private static bool _single;
    private static Native.XINPUT_GAMEPAD _last;
    private static uint _packet;

    /// <summary>Like XInputGetState (0 = connected), for a slot that holds a real controller.</summary>
    public static uint Read(uint slot, out Native.XINPUT_STATE state)
    {
        var result = Native.XInputGetStateWithGuide(slot, out state);
        if (result != 0) return result;
        lock (Gate)
        {
            if (DateTime.UtcNow < _heldUntil) return result;
            Open();
            if (!_single) return result;
            var viaXInput = state.Gamepad;
            var source = "XInput";
            if (ReadDriver(out var pad)) { source = "driver"; }
            else pad = viaXInput;
            if (Empty(pad) && !Empty(viaXInput)) { pad = viaXInput; source = "XInput"; }
            if (Empty(pad) && _hid?.Read(out var hid) == true && !Empty(hid)) { pad = hid; source = "HID"; }
            if (!Empty(pad)) Log.Once("pad-" + source + Empty(viaXInput), $"[controller] input read through: {source}{(source != "XInput" && Empty(viaXInput) ? " (XInput has none: Xbox mode)" : "")}");
            if (!Same(pad, _last)) { _last = pad; _packet++; }
            state.Gamepad = pad;
            state.dwPacketNumber = _packet;
            return 0;
        }
    }

    /// <summary>Lets go of the controller for a moment: an open one cannot be switched off.</summary>
    public static void Release(TimeSpan time)
    {
        lock (Gate) { _heldUntil = DateTime.UtcNow + time; Close(); }
    }

    private static void Close()
    {
        _xusb?.Dispose(); _xusb = null;
        _hid?.Dispose(); _hid = null;
        _single = false;
        _nextOpen = DateTime.MinValue;
    }

    private static void Open()
    {
        if (_xusb is not null || DateTime.UtcNow < _nextOpen) return;
        _nextOpen = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        try
        {
            if (Paths?.Invoke() is not { } paths) return;
            _single = paths.Xusb.Count == 1;
            if (!_single) { _hid?.Dispose(); _hid = null; return; }
            var handle = CreateFileW(paths.Xusb[0], 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            if (handle.IsInvalid) { Log.Once("pad-open", $"[controller] driver cannot be read directly ({Marshal.GetLastWin32Error()})"); handle.Dispose(); }
            else _xusb = handle;
            if (_hid is null || _hid.Closed) _hid = HidPad.Open(paths.Hid);
        }
        catch (Exception ex) { Log.Once("pad-open", "[controller] real controller could not be opened: " + ex.Message); }
    }

    // XUSB's "get gamepad state", version 1.1: 3 bytes in (version, controller of a wireless receiver), 29 bytes out.
    private static readonly byte[] Out = new byte[29];
    private static bool ReadDriver(out Native.XINPUT_GAMEPAD pad)
    {
        pad = default;
        if (_xusb is null) return false;
        for (var tries = 0; tries < 4; tries++)
        {
            if (!DeviceIoControl(_xusb, 0x8000E00C, [0x01, 0x01, _index], 3, Out, Out.Length, out var got, IntPtr.Zero))
            {
                if (tries == 0 && _index == 0) { Log.Once("pad-ioctl", $"[controller] driver gives no state ({Marshal.GetLastWin32Error()})"); _xusb.Dispose(); _xusb = null; return false; }
                _index = 0;
                return false;
            }
            if (got >= 23 && Out[2] == 1)
            {
                pad.wButtons = BitConverter.ToUInt16(Out, 11);
                pad.bLeftTrigger = Out[13]; pad.bRightTrigger = Out[14];
                pad.sThumbLX = BitConverter.ToInt16(Out, 15); pad.sThumbLY = BitConverter.ToInt16(Out, 17);
                pad.sThumbRX = BitConverter.ToInt16(Out, 19); pad.sThumbRY = BitConverter.ToInt16(Out, 21);
                return true;
            }
            _index = (byte)((_index + 1) % 4);
        }
        return false;
    }

    private static bool Empty(Native.XINPUT_GAMEPAD p) => Same(p, default);

    private static bool Same(Native.XINPUT_GAMEPAD a, Native.XINPUT_GAMEPAD b) =>
        a.wButtons == b.wButtons && a.bLeftTrigger == b.bLeftTrigger && a.bRightTrigger == b.bRightTrigger
        && a.sThumbLX == b.sThumbLX && a.sThumbLY == b.sThumbLY && a.sThumbRX == b.sThumbRX && a.sThumbRY == b.sThumbRY;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>The controller's HID reports. An Xbox controller's two triggers share one axis there, so it is the last resort.</summary>
    private sealed class HidPad : IDisposable
    {
        private readonly FileStream _stream;
        private readonly IntPtr _data;
        private readonly int _length;
        private readonly object _gate = new();
        private Native.XINPUT_GAMEPAD _pad;
        private DateTime _at = DateTime.MinValue;
        private volatile bool _closed;

        public static HidPad? Open(List<string> paths)
        {
            foreach (var path in paths)
            {
                var handle = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000 /* overlapped */, IntPtr.Zero);
                if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out var data)) { handle.Dispose(); continue; }
                var caps = new ushort[32];
                // Usage 5 = game pad, 4 = joystick; the length of an input report comes third.
                if (HidP_GetCaps(data, caps) != Success || caps[1] != 1 || caps[0] is not (4 or 5) || caps[2] == 0)
                {
                    HidD_FreePreparsedData(data); handle.Dispose(); continue;
                }
                return new HidPad(handle, data, caps[2]);
            }
            return null;
        }

        private HidPad(SafeFileHandle handle, IntPtr data, int length)
        {
            _data = data; _length = length;
            _stream = new FileStream(handle, FileAccess.Read, 0, isAsync: true);
            new Thread(Loop) { IsBackground = true, Name = "Sidebar.HidPad" }.Start();
        }

        public bool Closed => _closed;

        public bool Read(out Native.XINPUT_GAMEPAD pad)
        {
            lock (_gate) { pad = _pad; return !_closed && _at != DateTime.MinValue; }
        }

        private void Loop()
        {
            var report = new byte[_length];
            try
            {
                while (!_closed)
                {
                    var got = _stream.Read(report, 0, report.Length);
                    if (got <= 0) break;
                    var pad = Decode(report, got);
                    lock (_gate) { _pad = pad; _at = DateTime.UtcNow; }
                }
            }
            catch { } // unplugged or closed
            _closed = true;
            HidD_FreePreparsedData(_data);
        }

        // Buttons 1 to 10 of an Xbox controller: A B X Y LB RB View Menu left stick right stick.
        private static readonly ushort[] Bits = [0x1000, 0x2000, 0x4000, 0x8000, 0x0100, 0x0200, 0x0020, 0x0010, 0x0040, 0x0080];
        private static readonly ushort[] Hat = [0, 0x1, 0x1 | 0x8, 0x8, 0x8 | 0x2, 0x2, 0x2 | 0x4, 0x4, 0x4 | 0x1];

        private Native.XINPUT_GAMEPAD Decode(byte[] report, int length)
        {
            var pad = new Native.XINPUT_GAMEPAD();
            var usages = new ushort[32];
            var count = (uint)usages.Length;
            if (HidP_GetUsages(0, 9, 0, usages, ref count, _data, report, (uint)length) == Success)
                for (var i = 0; i < count; i++)
                    if (usages[i] is >= 1 and <= 10) pad.wButtons |= Bits[usages[i] - 1];
            uint? Value(ushort usage) => HidP_GetUsageValue(0, 1, 0, usage, out var v, _data, report, (uint)length) == Success ? v : null;
            if (Value(0x39) is uint hat && hat < Hat.Length) pad.wButtons |= Hat[hat];
            static short X(uint v) => (short)((int)v - 32768);
            static short Y(uint v) => (short)(32767 - (int)v);
            if (Value(0x30) is uint lx) pad.sThumbLX = X(lx);
            if (Value(0x31) is uint ly) pad.sThumbLY = Y(ly);
            if (Value(0x33) is uint rx) pad.sThumbRX = X(rx);
            if (Value(0x34) is uint ry) pad.sThumbRY = Y(ry);
            if (Value(0x32) is uint z)
            {
                var both = (int)z - 32768;
                pad.bLeftTrigger = (byte)Math.Clamp(both / 128, 0, 255);
                pad.bRightTrigger = (byte)Math.Clamp(-both / 128, 0, 255);
            }
            // At rest the middle of 0 to 65535 is not exactly 0.
            if (Math.Abs((int)pad.sThumbLX) < 256) pad.sThumbLX = 0; if (Math.Abs((int)pad.sThumbLY) < 256) pad.sThumbLY = 0;
            if (Math.Abs((int)pad.sThumbRX) < 256) pad.sThumbRX = 0; if (Math.Abs((int)pad.sThumbRY) < 256) pad.sThumbRY = 0;
            return pad;
        }

        public void Dispose() { _closed = true; try { _stream.Dispose(); } catch { } }

        private const int Success = 0x00110000; // HIDP_STATUS_SUCCESS
        [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
        [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);
        [DllImport("hid.dll")] private static extern int HidP_GetUsages(int type, ushort page, ushort collection, [Out] ushort[] usages, ref uint count, IntPtr data, byte[] report, uint length);
        [DllImport("hid.dll")] private static extern int HidP_GetUsageValue(int type, ushort page, ushort collection, ushort usage, out uint value, IntPtr data, byte[] report, uint length);
    }
}
