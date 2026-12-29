using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// A PlayStation 4 or 5 controller, by cable or Bluetooth, read as if it were an Xbox controller. It has no Xbox driver: it
/// sends its reports itself, and they are read on a thread of its own.
/// </summary>
internal sealed class SonyPad : IDisposable
{
    private const string Sony = "VID_054C", SonyBluetooth = "VID&0002054C";
    private static readonly string[] Ps4 = ["05C4", "09CC", "0BA0"], Ps5 = ["0CE6", "0DF2"];

    /// <summary>4 or 5 for a PlayStation controller's HID device, 0 for anything else.</summary>
    public static int Kind(string instanceId)
    {
        if (!instanceId.Contains(Sony, StringComparison.OrdinalIgnoreCase) && !instanceId.Contains(SonyBluetooth, StringComparison.OrdinalIgnoreCase)) return 0;
        bool Has(string product) => instanceId.Contains("PID_" + product, StringComparison.OrdinalIgnoreCase) || instanceId.Contains("PID&" + product, StringComparison.OrdinalIgnoreCase);
        return Ps4.Any(Has) ? 4 : Ps5.Any(Has) ? 5 : 0;
    }

    /// <summary>No other program has it open.</summary>
    public static bool Free(string id)
    {
        for (var tries = 0; tries < 20; tries++)
        {
            foreach (var path in DriverPad.HidPaths().Where(p => Kind(p) > 0))
            {
                try { if (!Nefarius.Utilities.DeviceManagement.PnP.PnPDevice.GetDeviceByInterfaceId(path).InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)) continue; } catch { continue; }
                using var alone = CreateFileW(path, 0xC0000000, 0 /* not shared */, IntPtr.Zero, 3, 0, IntPtr.Zero);
                return !alone.IsInvalid;
            }
            Thread.Sleep(150); // it is just coming back
        }
        return true;
    }

    private readonly SafeFileHandle _handle;
    private readonly System.IO.FileStream _stream;
    private readonly int _kind, _outLength;
    private readonly bool _bluetooth;
    private readonly object _gate = new();
    private Native.XINPUT_STATE _state;
    private volatile bool _gone;
    private byte _sequence;

    public bool Gone => _gone;
    public Native.XINPUT_STATE State { get { lock (_gate) return _state; } }

    /// <summary>Null if it is no game controller, or another program (DS4Windows) keeps it for itself.</summary>
    public static SonyPad? Open(string path, int kind)
    {
        var handle = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000 /* overlapped */, IntPtr.Zero);
        if (handle.IsInvalid) { Log.Once("sony" + path, $"[controller] PlayStation controller not opened (Windows error {Marshal.GetLastWin32Error()})"); handle.Dispose(); return null; }
        var caps = new HIDP_CAPS { Reserved = new ushort[17] };
        if (HidD_GetPreparsedData(handle, out var data)) { HidP_GetCaps(data, out caps); HidD_FreePreparsedData(data); }
        if (caps is not { UsagePage: 1, Usage: 5 } || caps.InputReportByteLength == 0) { handle.Dispose(); return null; }
        return new SonyPad(handle, kind, caps.InputReportByteLength, caps.OutputReportByteLength);
    }

    private SonyPad(SafeFileHandle handle, int kind, int inLength, int outLength)
    {
        (_handle, _kind, _outLength) = (handle, kind, outLength);
        _bluetooth = inLength > 64;
        // Asked for its calibration, a controller on Bluetooth sends full reports from then on (both triggers, all buttons).
        if (_bluetooth) { var ask = new byte[64]; ask[0] = (byte)(kind == 4 ? 0x02 : 0x05); HidD_GetFeature(handle, ask, ask.Length); }
        _stream = new System.IO.FileStream(handle, System.IO.FileAccess.ReadWrite, 1 /* unbuffered */, isAsync: true);
        new Thread(() => Loop(inLength)) { IsBackground = true, Name = "Sidebar.SonyPad", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private void Loop(int length)
    {
        var report = new byte[length];
        try
        {
            while (!_gone)
            {
                var got = _stream.Read(report, 0, length);
                if (got == 0) break;
                if (Decode(report, _kind, _bluetooth) is not { } pad) continue;
                lock (_gate)
                {
                    if (Same(pad, _state.Gamepad)) continue;
                    _state.Gamepad = pad;
                    _state.dwPacketNumber++;
                }
            }
        }
        catch { } // plugged out, or closed by Sidebar
        _gone = true;
    }

    /// <summary>Null for a report that holds no buttons.</summary>
    internal static Native.XINPUT_GAMEPAD? Decode(byte[] r, int kind, bool bluetooth)
    {
        // Where the sticks begin; the PlayStation 5 has its triggers before the buttons, but not in Bluetooth's short report.
        int at; bool triggersFirst;
        switch (r[0])
        {
            case 0x01: (at, triggersFirst) = (1, kind == 5 && !bluetooth); break;
            case 0x11 when kind == 4: (at, triggersFirst) = (3, false); break;
            case 0x31 when kind == 5: (at, triggersFirst) = (2, true); break;
            default: return null;
        }
        if (r.Length < at + 10) return null;
        int buttons = at + (triggersFirst ? 7 : 4), triggers = at + (triggersFirst ? 4 : 7);
        byte a = r[buttons], b = r[buttons + 1], c = r[buttons + 2];
        ushort bits = (a & 0x0F) switch { 0 => 0x1, 1 => 0x9, 2 => 0x8, 3 => 0xA, 4 => 0x2, 5 => 0x6, 6 => 0x4, 7 => 0x5, _ => 0 };
        void Bit(byte from, int mask, ushort to) { if ((from & mask) != 0) bits |= to; }
        Bit(a, 0x20, 0x1000); Bit(a, 0x40, 0x2000); Bit(a, 0x10, 0x4000); Bit(a, 0x80, 0x8000); // cross A, circle B, square X, triangle Y
        Bit(b, 0x01, 0x0100); Bit(b, 0x02, 0x0200); Bit(b, 0x10, 0x0020); Bit(b, 0x20, 0x0010); Bit(b, 0x40, 0x0040); Bit(b, 0x80, 0x0080);
        Bit(c, 0x01, 0x0400);
        static short Axis(byte v, bool up) { var x = (v - 128) * 32767 / 127; return (short)Math.Clamp(up ? -x : x, -32768, 32767); }
        return new Native.XINPUT_GAMEPAD
        {
            wButtons = bits, bLeftTrigger = r[triggers], bRightTrigger = r[triggers + 1],
            sThumbLX = Axis(r[at], false), sThumbLY = Axis(r[at + 1], true), sThumbRX = Axis(r[at + 2], false), sThumbRY = Axis(r[at + 3], true),
        };
    }

    public bool Rumble(byte large, byte small)
    {
        if (_gone || _outLength == 0) return false;
        var report = RumbleReport(_kind, _bluetooth, Math.Max(_outLength, _bluetooth ? 78 : 0), large, small, _sequence++);
        try { lock (_stream) _stream.Write(report, 0, report.Length); return true; }
        catch { return false; }
    }

    internal static byte[] RumbleReport(int kind, bool bluetooth, int length, byte large, byte small, byte sequence)
    {
        var r = new byte[length];
        if (kind == 4)
        {
            if (bluetooth) { r[0] = 0x11; r[1] = 0xC0; r[3] = 0x01; r[6] = small; r[7] = large; }
            else { r[0] = 0x05; r[1] = 0x01; r[4] = small; r[5] = large; }
        }
        else
        {
            var at = bluetooth ? 3 : 1;
            r[0] = (byte)(bluetooth ? 0x31 : 0x02);
            if (bluetooth) { r[1] = (byte)(sequence << 4); r[2] = 0x10; }
            r[at] = 0x03; r[at + 2] = small; r[at + 3] = large; // vibration as the PlayStation 4 had it
            r[at + 38] = 0x04;                                  // the same for newer firmware
        }
        if (bluetooth)
        {
            var sum = Crc(r, 74);
            BitConverter.TryWriteBytes(r.AsSpan(74), sum);
        }
        return r;
    }

    /// <summary>CRC-32 over 0xA2 (Bluetooth's mark of an output report) and the report.</summary>
    internal static uint Crc(byte[] data, int count)
    {
        var crc = 0xFFFFFFFFu;
        void Add(byte value) { crc ^= value; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1; }
        Add(0xA2);
        for (var i = 0; i < count; i++) Add(data[i]);
        return ~crc;
    }

    private static bool Same(Native.XINPUT_GAMEPAD a, Native.XINPUT_GAMEPAD b) =>
        a.wButtons == b.wButtons && a.bLeftTrigger == b.bLeftTrigger && a.bRightTrigger == b.bRightTrigger
        && a.sThumbLX == b.sThumbLX && a.sThumbLY == b.sThumbLY && a.sThumbRX == b.sThumbRX && a.sThumbRY == b.sThumbRY;

    public void Dispose()
    {
        _gone = true;
        try { CancelIoEx(_handle, IntPtr.Zero); } catch { }
        try { _stream.Dispose(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort Nodes, InButtons, InValues, InIndices, OutButtons, OutValues, OutIndices, FeatureButtons, FeatureValues, FeatureIndices;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, out HIDP_CAPS caps);
    [DllImport("hid.dll")] private static extern bool HidD_GetFeature(SafeFileHandle device, byte[] report, int length);
}
