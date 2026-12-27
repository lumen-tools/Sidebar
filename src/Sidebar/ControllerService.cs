namespace Sidebar;

/// <summary>
/// Reads Xbox-compatible controllers about 60 times a second. The shortcut (PadChord, View + Y unless
/// another one was chosen) toggles the panel; while the panel is open,
/// the D-pad, left stick, A, B, LB and RB are turned into navigation keys for the UI.
/// The game still sees the controller while the panel is open; hiding it from the game needs a driver and comes later.
/// The Xbox button is left alone on purpose: Windows already gives it too many jobs (Game Bar, Xbox mode, Steam).
/// </summary>
public sealed class ControllerService : IDisposable
{
    private const ushort Up = 0x0001, Down = 0x0002, Left = 0x0004, Right = 0x0008;
    private const ushort LB = 0x0100, RB = 0x0200, A = 0x1000, B = 0x2000;
    private const short StickThreshold = 16000;
    private const int FirstRepeatMs = 380, RepeatMs = 110;

    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly ushort[] _previous = new ushort[4];

    private ushort _held;
    private ushort _fromBefore; // directions held since before the panel opened (walking in the game): they move nothing in it
    private bool _wasOpen;
    private DateTime _heldSince, _lastRepeat;

    public event Action? ToggleRequested;
    public event Action<string>? Navigate;   // up, down, left, right, a, b, lb, rb
    public volatile bool PanelOpen;
    /// <summary>The buttons that open and close the panel (PadChord), 0: none.</summary>
    public static volatile int Shortcut = PadChord.Default;
    private readonly int[] _previousAll = new int[4];
    private volatile PadCapture[]? _capture;
    private volatile bool _quiet; // after a new shortcut was pressed: nothing counts until everything is let go

    /// <summary>A new shortcut was pressed, or PadCapture.Refused or Cancelled. On the controller's own thread.</summary>
    public event Action<int>? Captured;
    /// <summary>Asks for a new shortcut: until it came, the controller does nothing else.</summary>
    public void Capture(bool on) => _capture = on ? [new(), new(), new(), new()] : null;

    public ControllerService()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.Controller" };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            try { Poll(); }
            catch (Exception ex) { Log.Error("controller poll failed", ex); Thread.Sleep(1000); }
            Thread.Sleep(16);
        }
    }

    private void Poll()
    {
        ushort combined = 0;
        var held = 0;
        for (uint i = 0; i < 4; i++)
        {
            Native.XINPUT_STATE state;
            var result = RealPad.Read(i, out state);
            if (result != 0) { _previous[i] = 0; _previousAll[i] = 0; continue; } // not connected

            var buttons = WithStick(state.Gamepad);
            var pressed = (ushort)(buttons & ~_previous[i]);
            _previous[i] = buttons;
            combined |= buttons;

            var all = PadChord.Buttons(state.Gamepad.wButtons, state.Gamepad.bLeftTrigger, state.Gamepad.bRightTrigger);
            var pressedAll = all & ~_previousAll[i];
            _previousAll[i] = all;
            held |= all;
            if (_capture is { } capture)
            {
                if (capture[i].Feed(all) is { } chord) { _capture = null; _quiet = true; Captured?.Invoke(chord); }
                continue;
            }
            if (_quiet) continue;

            if (PadChord.Completed(Shortcut, all, pressedAll))
            {
                Log.Info($"[controller] {PadChord.Describe(Shortcut)} on slot {i + 1}");
                ToggleRequested?.Invoke();
                continue;
            }

            if (!PanelOpen || GameBarWatch.Open) continue; // the Game Bar over the panel is what the controller moves in
            if ((pressed & A) != 0) Navigate?.Invoke("a");
            if ((pressed & B) != 0) Navigate?.Invoke("b");
            if ((pressed & LB) != 0) Navigate?.Invoke("lb");
            if ((pressed & RB) != 0) Navigate?.Invoke("rb");
        }

        if (_capture is not null || _quiet) { _held = 0; if (held == 0) _quiet = false; return; }
        var open = PanelOpen;
        if (open && !_wasOpen) _fromBefore = combined;
        _wasOpen = open;
        _fromBefore &= combined;
        if (open && !GameBarWatch.Open) Directions((ushort)(combined & ~_fromBefore));
        else _held = 0;
    }

    /// <summary>Folds the left stick into the D-pad bits so both navigate the same way.</summary>
    private static ushort WithStick(Native.XINPUT_GAMEPAD pad)
    {
        var b = pad.wButtons;
        if (pad.sThumbLY > StickThreshold) b |= Up;
        if (pad.sThumbLY < -StickThreshold) b |= Down;
        if (pad.sThumbLX < -StickThreshold) b |= Left;
        if (pad.sThumbLX > StickThreshold) b |= Right;
        return b;
    }

    /// <summary>Sends a direction once when pressed, then repeats it while held, like a keyboard.</summary>
    private void Directions(ushort buttons)
    {
        var dir = (ushort)(buttons & (Up | Down | Left | Right));
        var now = DateTime.UtcNow;
        if (dir == 0) { _held = 0; return; }

        if (dir != _held)
        {
            _held = dir;
            _heldSince = _lastRepeat = now;
            Send(dir);
            return;
        }

        if ((now - _heldSince).TotalMilliseconds >= FirstRepeatMs && (now - _lastRepeat).TotalMilliseconds >= RepeatMs)
        {
            _lastRepeat = now;
            Send(dir);
        }
    }

    private void Send(ushort dir)
    {
        if ((dir & Up) != 0) Navigate?.Invoke("up");
        else if ((dir & Down) != 0) Navigate?.Invoke("down");
        else if ((dir & Left) != 0) Navigate?.Invoke("left");
        else if ((dir & Right) != 0) Navigate?.Invoke("right");
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(500);
    }
}
