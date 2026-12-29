using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Mouse and keyboard for the panel while the game keeps the focus. A game in (seemingly) exclusive full screen minimizes
/// itself, or worse, as soon as another window becomes the active one. So the panel does not become it, and the input is
/// fetched here instead:
/// - The mouse is captured by a window of Sidebar's that shares the game's input queue (AttachThreadInput, SetCapture):
///   Windows then sends the game nothing of it, not even the raw input most shooters read. The movements themselves come
///   to Sidebar as raw input. A mouse hook keeps the pointer where it was.
/// - The keyboard comes through a keyboard hook. Alt and the Windows key stay Windows' own (Alt + Tab works).
/// Nothing is put into the game. On a thread of its own, so neither a busy panel nor a hanging game holds up the other.
/// </summary>
internal sealed class InputGuard : IDisposable
{
    public readonly record struct KeyPress(uint Key, uint Scan, bool Down, bool Extended, bool Shift, bool Ctrl, bool CapsLock);

    /// <summary>All raised on the guard's own thread. Movements are in pixels, buttons 0 left, 1 right, 2 middle.</summary>
    public event Action<int, int>? Moved;
    /// <summary>The pointer was put to this place on the screen: a touch, a pen.</summary>
    public event Action<int, int>? Placed;
    public event Action<int, bool>? Button;
    public event Action<int>? Wheel;
    public event Action<KeyPress>? Key;
    /// <summary>The game is no longer in front (Alt + Tab, it ended).</summary>
    public event Action? Lost;

    private readonly IntPtr _game;
    private readonly uint _gamePid;
    private readonly Func<uint, bool> _leaveToOthers; // keys that belong to the panel's shortcut
    private readonly Thread _thread;
    private readonly HashSet<uint> _swallowed = new();
    private readonly HookProc _keyProc, _mouseProc;
    private readonly WndProc _wndProc;
    private uint _threadId, _attachedTo;
    private IntPtr _hwnd;
    private bool _captured, _shift, _ctrl;
    private double _restX, _restY;
    private double _speed = 1;
    private volatile bool _stop;
    private long _leftAt = long.MinValue / 2;

    /// <summary>Alt or the Windows key was pressed a moment ago: the user goes elsewhere, the game did not go by itself.</summary>
    public bool UserLeaves => Environment.TickCount64 - Interlocked.Read(ref _leftAt) < 4000;

    public InputGuard(IntPtr game, Func<uint, bool> leaveToOthers)
    {
        _game = game;
        _gamePid = Native.PidOf(game);
        _leaveToOthers = leaveToOthers;
        _keyProc = OnKey;
        _mouseProc = OnMouse;
        _wndProc = OnMessage;
        _thread = new Thread(Run) { IsBackground = true, Name = "Sidebar.InputGuard", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        var keys = IntPtr.Zero;
        var mouse = IntPtr.Zero;
        var name = "";
        try
        {
            // A name of its own each time: Windows gives thread numbers out again, and a window of an old class would call the
            // procedure of a guard that is long gone (no mouse, or the end of Sidebar).
            name = "SidebarInput" + Interlocked.Increment(ref _count);
            var wc = new WNDCLASS { lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc), hInstance = GetModuleHandleW(null), lpszClassName = name };
            RegisterClassW(ref wc);
            _hwnd = CreateWindowExW(0x08000080 /* NOACTIVATE, TOOLWINDOW */, name, "", 0x80000000 /* POPUP */, -32000, -32000, 1, 1, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) { Log.Error($"[panel] no window for the mouse (Windows error {Marshal.GetLastWin32Error()})"); return; }
            _speed = Speed();
            keys = SetWindowsHookExW(13, _keyProc, wc.hInstance, 0);
            SetTimer(_hwnd, 1, 15, IntPtr.Zero);
            mouse = SetWindowsHookExW(14, _mouseProc, wc.hInstance, 0);
            while (!_stop && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref msg);
            // Closed while a button is held: the game would only see it let go, or go on as pressed.
            var until = Environment.TickCount64 + 2000;
            while (_buttons != 0 && Environment.TickCount64 < until && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref msg);
        }
        catch (Exception ex) { Log.Error("[panel] mouse and keyboard over the game stopped", ex); }
        finally
        {
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
            if (keys != IntPtr.Zero) UnhookWindowsHookEx(keys);
            Release();
            if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
            UnregisterClassW(name, GetModuleHandleW(null));
            GC.KeepAlive(this);
        }
    }

    private static int _count;

    private void Take()
    {
        // A button the game saw go down belongs to it until it is let go.
        if (!_captured)
        {
            foreach (var b in new[] { 1, 2, 4 }) if ((GetAsyncKeyState(b) & 0x8000) != 0) return;
            var raw = new RAWINPUTDEVICE { page = 1, usage = 2, flags = 0x100 /* INPUTSINK */, target = _hwnd };
            if (!RegisterRawInputDevices(ref raw, 1, Marshal.SizeOf<RAWINPUTDEVICE>())) Log.Error("[panel] the mouse could not be read");
            _captured = true;
        }
        var thread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        if (thread != 0 && thread != _attachedTo)
        {
            if (_attachedTo != 0) Native.AttachThreadInput(_threadId, _attachedTo, false);
            _attachedTo = Native.AttachThreadInput(_threadId, thread, true) ? thread : 0;
        }
        if (GetCapture() != _hwnd) SetCapture(_hwnd);
    }

    private void Release()
    {
        if (_captured)
        {
            if (GetCapture() == _hwnd) ReleaseCapture();
            var raw = new RAWINPUTDEVICE { page = 1, usage = 2, flags = 0x1 /* REMOVE */, target = IntPtr.Zero };
            RegisterRawInputDevices(ref raw, 1, Marshal.SizeOf<RAWINPUTDEVICE>());
            _captured = false;
        }
        if (_attachedTo != 0) Native.AttachThreadInput(_threadId, _attachedTo, false);
        _attachedTo = 0;
    }

    private IntPtr OnMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x0113: // WM_TIMER
                if (_stop) return IntPtr.Zero;
                var front = Native.GetForegroundWindow();
                if (front != IntPtr.Zero && Native.PidOf(front) == 0) front = IntPtr.Zero; // a window that is just going
                if (NotTheUser(front)) { Release(); return IntPtr.Zero; }
                if (front != IntPtr.Zero && Native.PidOf(front) != _gamePid || !Native.IsWindow(_game) && front == IntPtr.Zero) { Release(); _stop = true; Lost?.Invoke(); return IntPtr.Zero; }
                if (front != IntPtr.Zero) Take();
                return IntPtr.Zero;
            case 0x00FF: // WM_INPUT
                Raw(lParam);
                break;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Lossless Scaling, being closed for the panel while it was still starting, has put itself in front (and leaves Explorer
    /// there when it goes): that is not the user leaving. The game gets the focus back, and the panel stays.
    /// </summary>
    private bool NotTheUser(IntPtr front)
    {
        var now = Environment.TickCount64;
        if (UserLeaves || !Native.IsWindow(_game) || Native.IsIconic(_game)) return false;
        var pid = Native.PidOf(front);
        if (pid == _gamePid) { _lastOther = IntPtr.Zero; _losslessSince = 0; return false; }
        if (front == IntPtr.Zero)
        {
            // Nobody at all is in front once it is gone: Windows does not always bring the game back by itself.
            if (now - _losslessAt > 1500) return false;
        }
        else
        {
            if (front != _lastOther) { _lastOther = front; _otherSince = now; _otherIsLossless = LsController.IsLossless(front); }
            if (_otherIsLossless)
            {
                if (_losslessSince == 0) _losslessSince = now;
                _losslessAt = now;
                if (now - _losslessSince > 4000) return false; // does not go: no fight for the front
            }
            // A window that is only there for a blink was not chosen by the user.
            else if (now - _losslessAt > 1500 || Native.IsTaskView(front, RealPad.InXboxMode) || !Native.IsWindowsOwn(front)) return now - _otherSince < 150;
        }
        if (now - _gaveBackAt < 100) return true;
        _gaveBackAt = now;
        Log.Info($"[panel] {(front == IntPtr.Zero ? "nobody was in front after Lossless Scaling" : "Lossless Scaling had taken the front")}: given back to the game, the panel stays");
        PanelWindow.GiveFocus(_game);
        return true;
    }
    private IntPtr _lastOther;
    private bool _otherIsLossless;
    private long _otherSince, _losslessSince, _losslessAt = long.MinValue / 2, _gaveBackAt = long.MinValue / 2;
    /// <summary>The front is just being given back to the game.</summary>
    public bool Settling => Environment.TickCount64 - Interlocked.Read(ref _gaveBackAt) < 600;

    private int _buttons;

    private unsafe void Raw(IntPtr handle)
    {
        var data = stackalloc byte[64];
        var size = 64u;
        if (GetRawInputData(handle, 0x10000003 /* RID_INPUT */, data, ref size, 8 + 2 * IntPtr.Size) == uint.MaxValue || *(uint*)data != 0) return;
        var m = data + 8 + 2 * IntPtr.Size;
        var flags = *(ushort*)m;
        var buttons = *(ushort*)(m + 4);
        var amount = *(short*)(m + 6);
        double x = *(int*)(m + 12), y = *(int*)(m + 16);
        if ((flags & 1) != 0)
        {
            // A touch beside the panel, pen, remote desktop, virtual machine: a place on the screen, not a movement.
            var all = (flags & 2) != 0; // of all screens together
            Placed?.Invoke((int)((all ? GetSystemMetrics(76) : 0) + x * GetSystemMetrics(all ? 78 : 0) / 65535), (int)((all ? GetSystemMetrics(77) : 0) + y * GetSystemMetrics(all ? 79 : 1) / 65535));
            (x, y) = (0, 0);
        }
        else (x, y) = (x * _speed, y * _speed);
        (_restX, _restY) = (_restX + x, _restY + y);
        var (dx, dy) = ((int)_restX, (int)_restY);
        (_restX, _restY) = (_restX - dx, _restY - dy);
        if (dx != 0 || dy != 0) Moved?.Invoke(dx, dy);
        for (var b = 0; b < 3; b++)
        {
            if ((buttons & 1 << 2 * b) != 0) { _buttons |= 1 << b; Button?.Invoke(b, true); }
            if ((buttons & 2 << 2 * b) != 0 && (_buttons & 1 << b) != 0) { _buttons &= ~(1 << b); Button?.Invoke(b, false); }
        }
        if ((buttons & 0x0400) != 0) Wheel?.Invoke(amount);
    }

    /// <summary>The pointer speed set in Windows (1 to 20, 10 is one pixel per step).</summary>
    private static double Speed()
    {
        var speed = 10;
        SystemParametersInfoW(0x0070 /* SPI_GETMOUSESPEED */, 0, ref speed, 0);
        return speed switch { <= 1 => 0.03125, 2 => 0.0625, < 10 => (speed - 2) * 0.125, _ => 1 + (speed - 10) * 0.25 };
    }

    // The pointer itself stays where the game has it, and nobody else sees the buttons.
    private IntPtr OnMouse(int code, IntPtr message, IntPtr data) =>
        code == 0 && _captured ? 1 : CallNextHookEx(IntPtr.Zero, code, message, data);

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        // First everybody else: the panel's shortcut closes it.
        var others = CallNextHookEx(IntPtr.Zero, code, message, data);
        if (code != 0 || others != IntPtr.Zero) return others;
        var key = (uint)Marshal.ReadInt32(data);
        var down = message.ToInt32() is 0x0100 or 0x0104;
        var plain = KeyChord.Plain(key);
        if (plain == KeyChord.Shift) _shift = down;
        if (plain == KeyChord.Ctrl) _ctrl = down;
        if (plain is KeyChord.Alt or KeyChord.Win) Interlocked.Exchange(ref _leftAt, Environment.TickCount64);
        if (!down)
        {
            if (!_swallowed.Remove(key)) return IntPtr.Zero; // the game saw it go down
        }
        else
        {
            if (_stop || plain is KeyChord.Alt or KeyChord.Win || (GetAsyncKeyState(0x12) & 0x8000) != 0 || key is >= 0xA6 and <= 0xB7 /* volume, media */ || _leaveToOthers(plain)) return IntPtr.Zero;
            // Held since before the panel opened: its repeats are the game's.
            if (!_swallowed.Contains(key) && (GetAsyncKeyState((int)key) & 0x8000) != 0) return IntPtr.Zero;
            _swallowed.Add(key);
        }
        Key?.Invoke(new KeyPress(key, (uint)Marshal.ReadInt32(data, 4), down, (Marshal.ReadInt32(data, 8) & 1) != 0, _shift, _ctrl, (GetKeyState(0x14) & 1) != 0));
        return 1;
    }

    public void Dispose()
    {
        _stop = true;
        if (_hwnd != IntPtr.Zero) PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero); // wakes the loop
    }

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASS { public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName; [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort page, usage; public uint flags; public IntPtr target; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClassW(string name, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetCapture();
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE devices, int count, int size);
    [DllImport("user32.dll")] private static extern unsafe uint GetRawInputData(IntPtr handle, uint command, byte* data, ref uint size, int header);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, ref int value, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
