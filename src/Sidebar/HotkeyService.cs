using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Sidebar;

/// <summary>
/// Sidebar's system-wide keyboard shortcuts, through a hidden message window: Ctrl+Alt+P, and one for "Reset 1% low" if the user sets it.
/// A game can switch off the shortcuts of all other programs while it is in front (raw input with RIDEV_NOHOTKEYS). So
/// Sidebar also reads the keys itself, through raw input that reaches it in the background; a press that arrives both
/// ways counts once.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int HotkeyId = 0x5150, ResetId = 0x5151;
    private const uint VK_P = 0x50;
    private readonly HwndSource _source;

    public event Action? Pressed;
    public event Action? ResetPressed;
    public string Description => "Ctrl + Alt + P";

    public HotkeyService()
    {
        _source = new HwndSource(new HwndSourceParameters("Sidebar.Hotkey") { ParentWindow = new IntPtr(-3) }); // HWND_MESSAGE
        _source.AddHook(WndProc);
        _registered = Native.RegisterHotKey(_source.Handle, HotkeyId, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, VK_P);
        if (!_registered) Log.Error($"Shortcut {Description} could not be registered, another program may use it");
        var keyboard = new[] { new RAWINPUTDEVICE { UsagePage = 1, Usage = 6, Flags = 0x100 /* RIDEV_INPUTSINK */, Target = _source.Handle } };
        if (!RegisterRawInputDevices(keyboard, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            Log.Info($"[hotkey] keys cannot be read directly ({Marshal.GetLastWin32Error()}): a game that blocks shortcuts blocks Sidebar's too");
    }

    private readonly bool _registered;
    private readonly Dictionary<uint, long> _down = new(); // key held -> when its last "down" came
    private readonly Dictionary<int, int> _lastPress = new();

    /// <summary>One press can arrive as a shortcut and as keys, both with (nearly) the same time: the second one is dropped.</summary>
    private void Press(int id, bool direct)
    {
        var time = GetMessageTime();
        if (_lastPress.TryGetValue(id, out var last) && Math.Abs((long)unchecked(time - last)) < 200) return;
        _lastPress[id] = time;
        if (id == HotkeyId) Pressed?.Invoke(); else ResetPressed?.Invoke();
        if (direct) Log.Once("hotkey-direct", "[hotkey] keys read directly");
    }

    private void Key(IntPtr handle)
    {
        const uint header = 24; // 64 bit: type, size, device, wParam
        uint size = 0;
        GetRawInputData(handle, 0x10000003 /* RID_INPUT */, null, ref size, header);
        if (size < header + 16) return;
        var data = new byte[size];
        if (GetRawInputData(handle, 0x10000003, data, ref size, header) == uint.MaxValue || BitConverter.ToInt32(data, 0) != 1 /* keyboard */) return;
        var up = (BitConverter.ToUInt16(data, 26) & 1) != 0;
        var key = BitConverter.ToUInt16(data, 30) switch
        {
            0xA0 or 0xA1 => 0x10u, 0xA2 or 0xA3 => 0x11u, 0xA4 or 0xA5 => 0x12u, 0x5C => 0x5Bu, // left and right alike
            var other => (uint)other,
        };
        if (key is 0 or 0xFF) return;
        if (up) { _down.Remove(key); return; }
        var now = Environment.TickCount64;
        var held = _down.TryGetValue(key, out var since) && now - since < 1000; // Windows repeats a held key
        _down[key] = now;
        if (held || key is 0x10 or 0x11 or 0x12 or 0x5B) return;

        uint modifiers = 0;
        if (Holds(0x11, now)) modifiers |= Native.MOD_CONTROL;
        if (Holds(0x12, now)) modifiers |= Native.MOD_ALT;
        if (Holds(0x10, now)) modifiers |= Native.MOD_SHIFT;
        if (Holds(0x5B, now)) modifiers |= Native.MOD_WIN;
        if (_registered && key == VK_P && modifiers == (Native.MOD_CONTROL | Native.MOD_ALT)) Press(HotkeyId, direct: true);
        else if (_reset.Key != 0 && key == _reset.Key && modifiers == _reset.Modifiers) Press(ResetId, direct: true);
    }

    /// <summary>Whether a modifier is held. Its "up" can be lost (Ctrl+Alt+Del, lock screen), so an older "down" is checked with Windows.</summary>
    private bool Holds(uint key, long now)
    {
        if (!_down.TryGetValue(key, out var since)) return false;
        if (now - since < 1500 || GetAsyncKeyState((int)key) < 0 || (key == 0x5B && GetAsyncKeyState(0x5C) < 0)) return true;
        _down.Remove(key);
        return false;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr input, uint command, [Out] byte[]? data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] private static extern int GetMessageTime();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    private (uint Modifiers, uint Key) _reset;

    /// <summary>The shortcut for "Reset 1% low" (key 0: none). False if another program uses it.</summary>
    public bool SetReset(uint modifiers, uint key)
    {
        if (key == 0) modifiers = 0;
        if (_reset == (modifiers, key)) return true;
        if (_reset.Key != 0) Native.UnregisterHotKey(_source.Handle, ResetId);
        _reset = default;
        if (key == 0) return true;
        if (!Native.RegisterHotKey(_source.Handle, ResetId, modifiers | Native.MOD_NOREPEAT, key)) return false;
        _reset = (modifiers, key);
        return true;
    }

    /// <summary>A shortcut as text, in the same words as "Ctrl + Alt + P".</summary>
    public static string Describe(uint modifiers, uint key)
    {
        var parts = new List<string>();
        if ((modifiers & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((modifiers & Native.MOD_ALT) != 0) parts.Add("Alt");
        if ((modifiers & Native.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((modifiers & Native.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(key switch
        {
            >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)key).ToString(),
            >= 0x60 and <= 0x69 => "Num " + (key - 0x60),
            >= 0x70 and <= 0x87 => "F" + (key - 0x6F),
            0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x13 => "Pause", 0x14 => "Caps Lock", 0x20 => "Space",
            0x21 => "Page Up", 0x22 => "Page Down", 0x23 => "End", 0x24 => "Home", 0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
            0x2C => "Print", 0x2D => "Insert", 0x2E => "Delete", 0x6A => "Num *", 0x6B => "Num +", 0x6D => "Num -", 0x6E => "Num .", 0x6F => "Num /",
            _ => KeyName(key),
        });
        return string.Join(" + ", parts);
    }

    private static string KeyName(uint key)
    {
        var character = MapVirtualKeyW(key, 2 /* MAPVK_VK_TO_CHAR */) & 0x7FFF; // what the key types on this keyboard
        return character > 32 ? char.ToUpperInvariant((char)character).ToString() : $"Key {key}";
    }

    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x00FF /* WM_INPUT */) Key(lParam); // not "handled": Windows frees the data then
        else if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Press(HotkeyId, direct: false);
        }
        else if (msg == Native.WM_HOTKEY && wParam.ToInt32() == ResetId)
        {
            handled = true;
            Press(ResetId, direct: false);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        SetReset(0, 0);
        Native.UnregisterHotKey(_source.Handle, HotkeyId);
        _source.Dispose();
    }
}
