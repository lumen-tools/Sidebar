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
    /// <summary>Raw input gets it, too. If not, Windows has not really passed the controller on.</summary>
    public Func<bool> Arrives { get; set; } = () => PadSources.RawAlive;

    // Having the keyboard focus is not always enough: Windows sometimes leaves the controller with the game all the same
    // (seen after the panel, whose mouse shares the game's input as well). It then needs to see the focus go to the game and
    // come to Sidebar once more. So that is done after every opening and closing of the panel, with nothing pressed, and
    // whenever something is pressed that does not arrive here.
    private long _renewAt = long.MaxValue; // when the panel has come or gone for good
    private long _missingSince, _renewedAt;
    private int _tries;
    private const int MaxTries = 6; // in a row without the controller ever arriving: this Windows does not tell

    /// <summary>The panel has just come or gone.</summary>
    public void PanelChanged() { Interlocked.Exchange(ref _renewAt, Environment.TickCount64 + 150); _wake = true; }
    private volatile bool _wake;

    /// <summary>
    /// Desktop Mode was switched on over a game: the game is left for a moment and comes back, exactly as when the user goes to
    /// another window and returns. Only that makes Windows, Steam and the game itself settle anew who has the controller and
    /// the mouse; a mere change of the keyboard focus often does not. A borderless game stays in view all the while; one in
    /// exclusive full screen minimizes itself and is brought back.
    /// </summary>
    public void LeaveAndComeBack() { Interlocked.Exchange(ref _leaveAt, Environment.TickCount64 + 150); }
    private long _leaveAt = long.MaxValue;
    private static volatile bool _onTheWay;
    /// <summary>The game is being left and brought back: nobody else pulls at it.</summary>
    public static bool OnTheWay => _onTheWay;

    private void LeaveAndComeBackNow(IntPtr game)
    {
        var pid = Native.PidOf(game);
        var since = Environment.TickCount64;
        var exclusive = FullScreen.SeemsExclusive();
        var wentDown = false;
        _onTheWay = true;
        Release(quiet: true); // no longer tied to the game's input
        // Nothing to be seen and nothing to be hit, but a window that can be in front.
        var other = CreateWindowExW(0x080000A0 /* LAYERED, TOOLWINDOW, TRANSPARENT */, "STATIC", "", 0x90000000 /* POPUP, VISIBLE */, -32000, -32000, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            void Wait(int ms)
            {
                for (var until = Environment.TickCount64 + ms; Environment.TickCount64 < until;)
                {
                    MsgWaitForMultipleObjects(0, IntPtr.Zero, false, 5, 0x04FF);
                    while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1)) DispatchMessageW(ref msg);
                }
            }
            SetForegroundWindow(other);
            for (var i = 0; i < 40 && Native.GetForegroundWindow() != other; i++) { if (i % 10 == 9) SetForegroundWindow(other); Wait(5); }
            var left = Native.GetForegroundWindow() == other;
            Wait(250);
            for (long i = 0, asked = 0; i < 400 && _running && Native.IsWindow(game); i++)
            {
                var now = Environment.TickCount64;
                var down = Native.IsIconic(game);
                wentDown |= down;
                var front = Native.GetForegroundWindow();
                if (!down && front != IntPtr.Zero && Native.PidOf(front) == pid) break;
                if (now - asked >= (down ? 400 : 60))
                {
                    asked = now;
                    if (down) Native.ShowWindowAsync(game, 9 /* SW_RESTORE */);
                    Native.SetForegroundWindow(game);
                }
                Wait(5);
            }
            // At once, before the game has settled with the controller.
            var at = Native.GetForegroundWindow();
            if (Wanted && at != IntPtr.Zero && Native.PidOf(at) == pid && !Native.IsIconic(at) && !IsHungAppWindow(at)) Take(at, quiet: true);
            Log.Info($"[controller] Desktop Mode: the game was left for a moment and is {(_child != IntPtr.Zero ? "back" : "not back")} after {Environment.TickCount64 - since} ms (left {left}, exclusive {exclusive}, minimized itself {wentDown})");
        }
        finally
        {
            if (other != IntPtr.Zero) DestroyWindow(other);
            RawPad.AskAgain();
            Interlocked.Exchange(ref _renewAt, long.MaxValue); // done with this
            _renewedAt = Environment.TickCount64;
            _missingSince = 0;
            _onTheWay = false;
        }
    }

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
        if (GetFocus() != _child) SetFocus(_child);
        if (!Wanted) return;
        if (Environment.TickCount64 >= Interlocked.Read(ref _leaveAt))
        {
            if (Pressed().Buttons) return; // A is still down
            Interlocked.Exchange(ref _leaveAt, long.MaxValue);
            LeaveAndComeBackNow(_game);
            return;
        }
        SeeThatItArrives();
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

    private bool _owed; // a button did not arrive here: the focus is renewed once it is let go

    private void SeeThatItArrives()
    {
        var now = Environment.TickCount64;
        if (_wake) { _wake = false; _tries = 0; }
        var (buttons, any) = Pressed();
        if (!any)
        {
            _missingSince = 0;
            if (_owed || now >= Interlocked.Read(ref _renewAt)) { _owed = false; Interlocked.Exchange(ref _renewAt, long.MaxValue); Renew(); }
            return;
        }
        if (Arrives()) { _missingSince = 0; _tries = 0; _owed = false; Interlocked.Exchange(ref _renewAt, long.MaxValue); return; }
        if (_missingSince == 0) { _missingSince = now; return; }
        // Never with a button held: the game would take it for a press.
        if (buttons && now - _missingSince >= 30 && _tries < MaxTries && !_owed) { _owed = true; _tries++; }
        if (buttons || now - _missingSince < 100 || now - _renewedAt < 400 || _tries >= MaxTries) return;
        _tries++;
        Log.Info("[controller] Xbox mode: Windows had left the controller with the game: taken again" + (_tries > 1 ? $" ({_tries})" : ""));
        Renew(anew: _tries % 2 == 0);
    }

    /// <summary>
    /// The focus goes to the game's own window for a moment and comes back: one single change each way, as when the user comes
    /// back to the game. With the window made anew instead, the game is told four times over.
    /// </summary>
    private void Renew(bool anew = false)
    {
        var game = _game;
        RawPad.AskAgain();
        if (anew) Release(quiet: true); else SetFocus(game);
        Thread.Sleep(80); // Windows looks at it a moment later
        if (Wanted && Native.GetForegroundWindow() == game && !IsHungAppWindow(game)) { if (anew) Take(game, quiet: true); else SetFocus(_child); }
        _renewedAt = Environment.TickCount64;
        _missingSince = 0;
    }

    private void Take(IntPtr game, bool quiet = false)
    {
        var thread = Native.GetWindowThreadProcessId(game, out _);
        if (thread == 0) return;
        var child = CreateWindowExW(0, "STATIC", "", 0x50000000 /* CHILD, VISIBLE */, -8, -8, 1, 1, game, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (child == IntPtr.Zero) { Log.Once("pad-focus-window", $"[controller] no window in the game (Windows error {Marshal.GetLastWin32Error()})"); return; }
        _attached = Native.AttachThreadInput(Native.GetCurrentThreadId(), thread, true) ? thread : 0;
        (_game, _child) = (game, child);
        SetFocus(child);
        if (!quiet) Log.Info($"[controller] Xbox mode: the controller goes to Sidebar, the game stays in front ({(GetFocus() == child ? "focus taken" : "the game kept the focus")})");
    }

    private void Release(bool quiet = false)
    {
        if (_child == IntPtr.Zero) return;
        var had = GetFocus() == _child;
        if (Native.IsWindow(_child)) DestroyWindow(_child);
        if (had && Native.IsWindow(_game) && !IsHungAppWindow(_game)) SetFocus(_game); // after it: a window that goes takes the focus along
        if (_attached != 0) Native.AttachThreadInput(Native.GetCurrentThreadId(), _attached, false);
        (_game, _child, _attached) = (IntPtr.Zero, IntPtr.Zero, 0);
        if (!quiet) Log.Info("[controller] the game has the controller again");
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjects(uint count, IntPtr handles, bool all, uint ms, uint mask);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
}
