using System.Windows.Interop;

namespace Sidebar;

/// <summary>The system-wide shortcut for "Reset 1% low", if the user sets one, through a hidden message window. (The panel's own: PanelShortcut.)</summary>
public sealed class HotkeyService : IDisposable
{
    private const int ResetId = 0x5151;
    private readonly HwndSource _source;

    public event Action? ResetPressed;

    public HotkeyService()
    {
        // HWND_MESSAGE. Without a style of its own WPF makes it a visible window: Windows then gave it the focus when Sidebar
        // started, and the keyboard and the controller went nowhere until another window was chosen.
        _source = new HwndSource(new HwndSourceParameters("Sidebar.Hotkey") { ParentWindow = new IntPtr(-3), WindowStyle = 0, ExtendedWindowStyle = (int)Native.WS_EX_NOACTIVATE });
        _source.AddHook(WndProc);
    }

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

    /// <summary>A shortcut as text, such as "Ctrl + Alt + P".</summary>
    public static string Describe(uint modifiers, uint key)
    {
        var parts = new List<string>();
        if ((modifiers & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((modifiers & Native.MOD_ALT) != 0) parts.Add("Alt");
        if ((modifiers & Native.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((modifiers & Native.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(NameOf(key));
        return string.Join(" + ", parts);
    }

    /// <summary>The panel's shortcut as text: "Insert".</summary>
    public static string Describe(IEnumerable<uint> keys) => string.Join(" + ", keys.Select(NameOf));

    private static string NameOf(uint key) => key switch
        {
            >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)key).ToString(),
            >= 0x60 and <= 0x69 => "Num " + (key - 0x60),
            >= 0x70 and <= 0x87 => "F" + (key - 0x6F),
            0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x13 => "Pause", 0x14 => "Caps Lock", 0x20 => "Space",
            0x21 => "Page Up", 0x22 => "Page Down", 0x23 => "End", 0x24 => "Home", 0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
            0x2C => "Print", 0x2D => "Insert", 0x2E => "Delete", 0x6A => "Num *", 0x6B => "Num +", 0x6D => "Num -", 0x6E => "Num .", 0x6F => "Num /",
            KeyChord.Shift => "Shift", KeyChord.Ctrl => "Ctrl", KeyChord.Alt => "Alt", KeyChord.Win => "Win",
            _ => KeyName(key),
        };

    private static string KeyName(uint key)
    {
        var character = MapVirtualKeyW(key, 2 /* MAPVK_VK_TO_CHAR */) & 0x7FFF; // what the key types on this keyboard
        return character > 32 ? char.ToUpperInvariant((char)character).ToString() : $"Key {key}";
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == ResetId)
        {
            handled = true;
            ResetPressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        SetReset(0, 0);
        _source.Dispose();
    }
}
