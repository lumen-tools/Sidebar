using System.IO;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Xbox mode: keeps the controller from a game that stays in front. There Windows gives a controller's input to one program
/// only: not simply the one in front, but the one that has the keyboard focus. So a tiny window of Sidebar's inside the
/// game's window takes the keyboard focus: the game stays the active window, in full screen too, and the controller goes to
/// Sidebar. For a game that has the real controller, while the panel is out over it, and for Desktop Mode over launchers and
/// other programs: an Xbox controller with its wireless adapter reaches a program without the focus on no way at all.
/// Typing goes on as usual: the first key gives the focus back before it arrives, and it is taken again a moment later.
/// Nothing is put into the game, and nothing is hidden or plugged out: it works at once, both ways.
/// </summary>
internal sealed class PadFocus : IDisposable
{
    /// <summary>The panel is out over a game that keeps the focus, or Desktop Mode is on (not in games: many take no mouse without the focus).</summary>
    public volatile bool Wanted;
    /// <summary>The process that must not get the controller now: the running game, or in Desktop Mode the program in front (0: none).</summary>
    public Func<uint> Game { get; set; } = () => 0;
    /// <summary>For tests on a Windows without Xbox mode.</summary>
    public bool Always { get; set; }
    /// <summary>What is pressed on the controller, on whatever way it is seen: buttons, and whether anything at all.</summary>
    public Func<(bool Buttons, bool Any)> Pressed { get; set; } = () => { var held = RealPad.InXboxMode && RealPad.ButtonHeld; return (held, held); };
    /// <summary>Desktop Mode: keys belong to the program in front. Not while the panel is out, which reads them itself.</summary>
    public volatile bool KeysPass;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private IntPtr _game, _child, _had; // the window in front, Sidebar's in it, and the one in it that had the focus
    // How long the program keeps the focus after a key. On a real keyboard the next one follows soon; one from an on-screen
    // keyboard is clicked with the controller itself, which must go on at once.
    private const int TypingMs = 1500, ScreenKeyMs = 200;
    private long _typingUntil = long.MinValue / 2;
    private IntPtr _hook;
    private readonly HookProc _onKey;
    private uint _attached;
    private bool _elsewhere; // the game is not in front at the moment

    public PadFocus()
    {
        _onKey = OnKey;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.PadFocus", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            try { Step(); }
            catch (Exception ex) { Log.Once("pad-focus", "[controller] keyboard focus: " + ex.Message); }
            // The window inside the game belongs to this thread: its messages are answered here, always.
            MsgWaitForMultipleObjects(0, IntPtr.Zero, false, _child == IntPtr.Zero ? 20u : _elsewhere ? 4u : 15u, 0x04FF /* QS_ALLINPUT */);
            while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1 /* PM_REMOVE */)) DispatchMessageW(ref msg);
        }
        Release();
    }

    private void Step()
    {
        // Windows closes the Game Bar as soon as the focus moves in the program below it, which can stay the one in front.
        // Nothing is taken or given back until it is closed.
        if (GameBarWatch.IsOpenNow) return;
        var front = Native.GetForegroundWindow();
        var game = (Wanted || StillPressed()) && (Always || RealPad.InXboxMode) ? Game() : 0;
        // Another program is in front for a moment (Lossless Scaling while it starts): the place in the game is kept, and looked
        // at more often. A game that sees the stick move for only a moment goes over to the controller and puts its pointer away.
        _elsewhere = false;
        if (Wanted) _heldSince = Environment.TickCount64;
        if (game != 0 && _child != IntPtr.Zero && Native.IsWindow(_child) && Native.PidOf(_game) == game && !Native.IsIconic(_game)
            && (front == IntPtr.Zero || Native.PidOf(front) != game)) { _elsewhere = true; return; }
        if (game == 0 || front == IntPtr.Zero || Native.PidOf(front) != game || Native.IsIconic(front) || IsHungAppWindow(front)) { Release(); return; }
        // And a game that takes its focus back by itself would close it just the same: so it has the focus again before the Game
        // Bar comes, from the moment the Xbox button goes down.
        var now = Environment.TickCount64;
        if (_child != IntPtr.Zero && now >= _letGoUntil && XboxButton()) _letGoUntil = now + LetGoMs;
        if (now < _letGoUntil) { GiveBack(); return; }
        if (front != _game || !Native.IsWindow(_child)) { Release(); Take(front); }
        if (_child == IntPtr.Zero) return;
        if (KeysPass && _hook == IntPtr.Zero) _hook = SetWindowsHookExW(13 /* keyboard, low level */, _onKey, GetModuleHandleW(null), 0);
        // A click can give the focus back to the game's own window.
        if (KeysPass && now < _typingUntil) return;
        if (GetFocus() is var has && has != _child && !GameBarWatch.IsOpenNow) { if (has != IntPtr.Zero) _had = has; SetFocus(_child); }
    }

    /// <summary>The program has the focus again; Sidebar's window stays in it.</summary>
    private void GiveBack()
    {
        if (_child != IntPtr.Zero && GetFocus() == _child && !IsHungAppWindow(_game)) SetFocus(Native.IsWindow(_had) ? _had : _game);
    }

    private const int LetGoMs = 1200; // the Game Bar is there 0.2 s after the press, the first time 1.2 s
    private long _letGoUntil = long.MinValue / 2;
    /// <summary>The Xbox button is down. The driver tells it, as Sidebar has the focus here.</summary>
    public Func<bool> XboxButton { get; set; } = () =>
    {
        for (uint place = 0; place < 4; place++)
            if (DriverPad.Read(place, out var state) == 0 && (state.Gamepad.wButtons & 0x0400) != 0) return true;
        return false;
    };

    /// <summary>Asked before Windows hands the key to anyone: the program has the focus again when it arrives.</summary>
    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (KeysPass && code >= 0 && (message == 0x0100 || message == 0x0104) /* down */ && _child != IntPtr.Zero && !GameBarWatch.IsOpenNow)
            try
            {
                var byProgram = (Marshal.ReadInt32(data, 8) & 0x10 /* LLKHF_INJECTED */) != 0;
                var windowsKey = Marshal.ReadInt32(data) is 0x5B or 0x5C; // Windows+G, also from a button of a handheld: the Game Bar
                _typingUntil = Math.Max(_typingUntil, Environment.TickCount64 + (byProgram && !windowsKey ? ScreenKeyMs : TypingMs));
                GiveBack();
            }
            catch (Exception ex) { Log.Once("pad-focus-key", "[controller] keyboard focus: " + ex.Message); }
        return CallNextHookEx(_hook, code, message, data);
    }

    private long _pressedAt, _heldSince; // the last time a button was held, and since when

    /// <summary>
    /// The button that closed the panel (A on a row, B) is still down: the game gets the controller only once everything is let
    /// go, or it would take it for a press of its own.
    /// </summary>
    private bool StillPressed()
    {
        if (_child == IntPtr.Zero) return false;
        var now = Environment.TickCount64;
        if (Pressed().Buttons) _pressedAt = now;
        else _heldSince = now;
        return now - _pressedAt < 60 && now - _heldSince < 2000;
    }

    private void Take(IntPtr game)
    {
        var thread = Native.GetWindowThreadProcessId(game, out _);
        if (thread == 0) return;
        var child = CreateWindowExW(0, "STATIC", "", 0x50000000 /* CHILD, VISIBLE */, -8, -8, 1, 1, game, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (child == IntPtr.Zero) { Log.Once("pad-focus-window", $"[controller] no window in the game (Windows error {Marshal.GetLastWin32Error()})"); return; }
        _attached = Native.AttachThreadInput(Native.GetCurrentThreadId(), thread, true) ? thread : 0;
        (_game, _child, _had) = (game, child, GetFocus());
        _typingUntil = long.MinValue / 2;
        SetFocus(child);
        Log.Info($"[controller] Xbox mode: the controller goes to Sidebar, {Path.GetFileName(Native.GetProcessPath(Native.PidOf(game)) ?? "")} stays in front ({(GetFocus() == child ? "focus taken" : "the game kept the focus")})");
    }

    private void Release()
    {
        if (_child == IntPtr.Zero) return;
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
        var had = GetFocus() == _child;
        if (Native.IsWindow(_child)) DestroyWindow(_child);
        if (had && Native.IsWindow(_game) && !IsHungAppWindow(_game)) SetFocus(Native.IsWindow(_had) ? _had : _game); // after it: a window that goes takes the focus along
        if (_attached != 0) Native.AttachThreadInput(Native.GetCurrentThreadId(), _attached, false);
        (_game, _child, _had, _attached) = (IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0);
        Log.Info("[controller] the program in front has the controller again");
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjects(uint count, IntPtr handles, bool all, uint ms, uint mask);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
}
