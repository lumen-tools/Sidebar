using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// The keyboard shortcut that opens the panel. Windows' own shortcuts (RegisterHotKey) need Ctrl, Alt, Shift or Win,
/// which games react to; this one can be any keys (KeyChord). For that Windows shows each key press to Sidebar first (a
/// keyboard hook). Sidebar only compares it with the shortcut: nothing is kept or written down. The last key of the
/// shortcut does not reach the program in front. The second of two presses
/// Windows makes of one press of a controller is stopped here, too (PadKeys). On a thread of its own, so a busy Sidebar never
/// holds up the keyboard.
/// </summary>
public sealed class PanelShortcut : IDisposable
{
    private readonly Thread _thread;
    private readonly HookProc _proc;
    private volatile uint[] _keys;
    private volatile List<uint>? _capture; // asked for a new shortcut: the keys pressed so far
    private uint _swallowed, _threadId;
    private long _swallowedAt;

    /// <summary>Raised on the shortcut's own thread.</summary>
    public event Action? Pressed;
    /// <summary>A new shortcut was pressed; null: cancelled with Esc; empty: these keys cannot be one. On the shortcut's own thread.</summary>
    public event Action<uint[]?>? Captured;

    public PanelShortcut(uint[] keys)
    {
        _keys = keys;
        _proc = OnKey;
        _thread = new Thread(Run) { IsBackground = true, Name = "Sidebar.Shortcut", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public uint[] Keys { get => _keys; set => _keys = value; }
    public void Capture(bool on) => _capture = on ? new List<uint>() : null;

    private void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        var hook = SetWindowsHookExW(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandleW(null), 0);
        if (hook == IntPtr.Zero) { Log.Error($"[shortcut] the keyboard shortcut does not work (Windows error {Marshal.GetLastWin32Error()})"); return; }
        while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
        UnhookWindowsHookEx(hook);
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code == 0)
        {
            var key = KeyChord.Plain((uint)Marshal.ReadInt32(data));
            var down = message.ToInt32() is 0x0100 or 0x0104; // WM_KEYDOWN, WM_SYSKEYDOWN
            if (PadKeys.IsSecond((uint)Marshal.ReadInt32(data), down, (uint)Marshal.ReadInt32(data, 12))) return 1;
            if (PadKeys.Takes((uint)Marshal.ReadInt32(data), down)) return 1;
            if (!KeyChord.OnNumberPad(key, (uint)Marshal.ReadInt32(data, 8)) && OnKey(key, down)) return 1;
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    /// <summary>True: the key stays with Sidebar.</summary>
    private bool OnKey(uint key, bool down)
    {
        if (_capture is { } capture) { Record(capture, key, down); return down || capture.Contains(key); }
        var now = Environment.TickCount64;
        if (key == _swallowed)
        {
            // Its repeats while it is held, and its release. (A release that never came is forgotten.)
            if (!down) { _swallowed = 0; return true; }
            if (now - _swallowedAt < 1500) { _swallowedAt = now; return true; }
            _swallowed = 0;
        }
        if (!down || !KeyChord.Matches(_keys, key, Held)) return false;
        (_swallowed, _swallowedAt) = (key, now);
        ThreadPool.QueueUserWorkItem(_ => Pressed?.Invoke());
        return true;
    }

    private void Record(List<uint> capture, uint key, bool down)
    {
        if (down) { if (!capture.Contains(key)) capture.Add(key); return; }
        if (!capture.Contains(key)) return; // held since before
        var keys = capture.ToArray();
        _capture = null;
        var result = keys.Contains(KeyChord.Escape) ? null : KeyChord.Allowed(keys) ? keys : [];
        ThreadPool.QueueUserWorkItem(_ => Captured?.Invoke(result));
    }

    private static bool Held(uint key) => key == KeyChord.Win ? Down(0x5B) || Down(0x5C) : Down((int)key);
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    public void Dispose() => PostThreadMessageW(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
