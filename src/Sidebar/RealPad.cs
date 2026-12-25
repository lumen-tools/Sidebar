using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// Reads the real controller, on the desktop straight from its driver (the same question XInput asks it; both triggers on
/// their own). Only reading: nothing is changed on the controller. In Xbox mode Windows gives its input only to the
/// program in front, whichever way it is read; there the panel gets it through raw input and its own page (RawPad).
/// XInput stays for what cannot be read this way and for more than one controller (whose slots only XInput knows).
/// </summary>
internal static class RealPad
{
    /// <summary>The device paths of the real controllers (XUSB). Set by ControllerBridge.</summary>
    public static Func<List<string>>? Paths;

    private static long _modeAsked = -10_000;
    private static volatile bool _xbox;

    /// <summary>Xbox mode, asked of Windows twice a second.</summary>
    public static bool InXboxMode
    {
        get
        {
            var now = Environment.TickCount64;
            if (now - _modeAsked >= 500) { _modeAsked = now; _xbox = XboxMode.Active; }
            return _xbox;
        }
    }

    private static readonly object Gate = new();
    private static SafeFileHandle? _xusb;
    private static byte _index;
    private static DateTime _nextOpen = DateTime.MinValue, _heldUntil = DateTime.MinValue;
    private static bool _single;
    private static Native.XINPUT_GAMEPAD _last;
    private static uint _packet;

    /// <summary>Like XInputGetState (0 = connected), for a slot that holds a real controller.</summary>
    public static uint Read(uint slot, out Native.XINPUT_STATE state)
    {
        if (InXboxMode)
        {
            if (slot == 0) { RawPad.Read(out state); return 0; }
            state = default;
            return 1167; // not connected
        }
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
            _single = paths.Count == 1;
            if (!_single) return;
            var handle = CreateFileW(paths[0], 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            if (handle.IsInvalid) { Log.Once("pad-open", $"[controller] driver cannot be read directly ({Marshal.GetLastWin32Error()})"); handle.Dispose(); }
            else _xusb = handle;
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
}
