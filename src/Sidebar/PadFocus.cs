using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Xbox mode: keeps the controller from a game that stays in front. There Windows gives a controller's input to one program
/// only: not simply the one in front, but the one that has the keyboard focus. So a tiny window of Sidebar's inside the
/// game's window takes the keyboard focus: the game stays the active window, in full screen too, and the controller goes to
/// Sidebar (which reads it as raw input in any case). While the panel is out over a game, and while Desktop Mode is on.
/// Nothing is put into the game, and nothing is hidden or plugged out: it works at once, both ways.
/// </summary>
internal sealed class PadFocus : IDisposable
{
    /// <summary>The panel is out over a game that keeps the focus, or the controller is the mouse.</summary>
    public volatile bool Wanted;
    /// <summary>The running game's process (0: none).</summary>
    public Func<uint> Game { get; set; } = () => 0;
    /// <summary>For tests on a Windows without Xbox mode.</summary>
    public bool Always { get; set; }
    /// <summary>What is pressed on the controller, on whatever way it is seen: buttons, and whether anything at all.</summary>
    public Func<(bool Buttons, bool Any)> Pressed { get; set; } = () => RealPad.InXboxMode ? PadSources.Used(PadSources.Read()) : (false, false);
    /// <summary>
    /// Desktop Mode over a game, the panel closed: the mouse is for the game. Windows gives it the mouse, but tells it that it
    /// has lost the keyboard focus, and many games then ignore the mouse until they are told otherwise. So the game is told that
    /// it has the focus. The controller goes by who really has it, and stays with Sidebar.
    /// </summary>
    public volatile bool Mouse;

    /// <summary>The mouse starts to move after a rest.</summary>
    public void MouseStarts() => _tell = true;

    private volatile bool _tell;
    private readonly List<long> _tellAt = new(); // Windows still sends the game a few changes of the focus after one was made

    private void FocusChanged()
    {
        var now = Environment.TickCount64;
        _tellAt.Clear();
        foreach (var ms in new[] { 40, 200, 600 }) _tellAt.Add(now + ms);
    }

    private void TellGame()
    {
        if (Mouse != _wasMouse) { _wasMouse = Mouse; _told = false; _grabs = 0; FocusChanged(); }
        var due = _tell;
        _tell = false;
        var now = Environment.TickCount64;
        while (_tellAt.Count > 0 && now >= _tellAt[0]) { _tellAt.RemoveAt(0); due = true; }
        if (!due || !Mouse || GetFocus() != _child) return;
        if (!_told) Log.Info("[controller] Desktop Mode: the game keeps taking the mouse");
        _told = true;
        _toldAt = now;
        PostMessageW(_game, 0x0007 /* WM_SETFOCUS */, IntPtr.Zero, IntPtr.Zero);
    }
    private bool _wasMouse, _told;
    private long _toldAt = long.MinValue / 2;
    private int _grabs;

    private readonly Thread _thread;
    private volatile bool _running = true;
    private IntPtr _game, _child;
    private uint _attached;
    private bool _elsewhere; // the game is not in front at the moment

    public PadFocus()
    {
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
        var front = Native.GetForegroundWindow();
        var game = (Wanted || StillPressed()) && (Always || RealPad.InXboxMode) ? Game() : 0;
        // Another program is in front for a moment (Lossless Scaling while it starts): the place in the game is kept, and looked
        // at more often. A game that sees the stick move for only a moment goes over to the controller and puts its pointer away.
        _elsewhere = false;
        if (Wanted) _heldSince = Environment.TickCount64;
        if (game != 0 && _child != IntPtr.Zero && Native.IsWindow(_child) && Native.PidOf(_game) == game && !Native.IsIconic(_game)
            && (front == IntPtr.Zero || Native.PidOf(front) != game)) { _elsewhere = true; return; }
        if (game == 0 || front == IntPtr.Zero || Native.PidOf(front) != game || Native.IsIconic(front) || IsHungAppWindow(front)) { Release(); return; }
        if (front != _game || !Native.IsWindow(_child)) { Release(); Take(front); }
        if (_child == IntPtr.Zero) return;
        // A click can give the focus back to the game's own window.
        if (GetFocus() != _child)
        {
            SetFocus(_child);
            // A game that takes it back whenever it is told so is not told again and again.
            _grabs = Environment.TickCount64 - _toldAt < 300 ? _grabs + 1 : 0;
            if (_grabs < 4) FocusChanged();
        }
        TellGame();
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
        (_game, _child) = (game, child);
        SetFocus(child);
        FocusChanged();
        Log.Info($"[controller] Xbox mode: the controller goes to Sidebar, the game stays in front ({(GetFocus() == child ? "focus taken" : "the game kept the focus")})");
    }

    private void Release()
    {
        if (_child == IntPtr.Zero) return;
        var had = GetFocus() == _child;
        if (Native.IsWindow(_child)) DestroyWindow(_child);
        if (had && Native.IsWindow(_game) && !IsHungAppWindow(_game)) SetFocus(_game); // after it: a window that goes takes the focus along
        if (_attached != 0) Native.AttachThreadInput(Native.GetCurrentThreadId(), _attached, false);
        (_game, _child, _attached) = (IntPtr.Zero, IntPtr.Zero, 0);
        Log.Info("[controller] the game has the controller again");
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjects(uint count, IntPtr handles, bool all, uint ms, uint mask);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
}
