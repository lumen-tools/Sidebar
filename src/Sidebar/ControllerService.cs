namespace Sidebar;

/// <summary>
/// Reads Xbox-compatible controllers about 60 times a second. View + Y toggles the panel (not while RetroBat runs, see there); while the panel is open,
/// the D-pad, left stick, A, B, LB and RB are turned into navigation keys for the UI.
/// The game still sees the controller while the panel is open; hiding it from the game needs a driver and comes later.
/// The Xbox button is left alone on purpose: Windows already gives it too many jobs (Game Bar, Xbox mode, Steam).
/// </summary>
public sealed class ControllerService : IDisposable
{
    private const ushort Up = 0x0001, Down = 0x0002, Left = 0x0004, Right = 0x0008;
    private const ushort View = 0x0020, LB = 0x0100, RB = 0x0200, A = 0x1000, B = 0x2000, Y = 0x8000;
    private const short StickThreshold = 16000;
    private const int FirstRepeatMs = 380, RepeatMs = 110;

    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly ushort[] _previous = new ushort[4];

    private ushort _held;
    private DateTime _heldSince, _lastRepeat;

    public event Action? ToggleRequested;
    public event Action<string>? Navigate;   // up, down, left, right, a, b, lb, rb
    public volatile bool PanelOpen;
    /// <summary>False: the user switched View + Y off; then it is the game's alone.</summary>
    public static volatile bool ShortcutOn = true;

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
        for (uint i = 0; i < 4; i++)
        {
            if (ControllerBridge.IsVirtual((int)i)) { _previous[i] = 0; continue; } // Sidebar's own virtual controller
            Native.XINPUT_STATE state;
            var result = RealPad.Read(i, out state);
            if (result != 0) { _previous[i] = 0; continue; } // not connected

            var buttons = WithStick(state.Gamepad);
            var pressed = (ushort)(buttons & ~_previous[i]);
            _previous[i] = buttons;
            combined |= buttons;

            // View + Y: Y pressed while View is held.
            if (ShortcutOn && (pressed & Y) != 0 && (buttons & View) != 0)
            {
                if (!PanelOpen && RetroBat.Running) { Log.Info("[controller] View+Y left to RetroBat (it loads the save state)"); continue; }
                Log.Info($"[controller] View+Y on slot {i + 1}");
                ToggleRequested?.Invoke();
                continue;
            }

            if (!PanelOpen) continue;
            if ((pressed & A) != 0) Navigate?.Invoke("a");
            if ((pressed & B) != 0) Navigate?.Invoke("b");
            if ((pressed & LB) != 0) Navigate?.Invoke("lb");
            if ((pressed & RB) != 0) Navigate?.Invoke("rb");
        }

        if (PanelOpen) Directions(combined);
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
