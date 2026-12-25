namespace Sidebar;

/// <summary>
/// Tells whether the Game Bar's gamepad cursor is on, by what it does: the pointer follows the left stick. Sidebar's own
/// never moves with that one. (Windows has no official way to ask, and what the Game Bar notes in the registry was not
/// right on a real device.) Only calculation, no calls to Windows; GamepadCursor feeds it.
/// </summary>
internal sealed class LeftStickCursor
{
    private const int Agree = 6;            // samples in a row in which the pointer goes where the stick points
    private const double Travel = 12;       // pixels it goes meanwhile
    private const int StillMs = 250;        // the stick is pushed for this long, all in all, and the pointer stays: the cursor is off

    private bool _tracking;
    private int _x, _y, _agree;
    private double _travel;
    private long _last, _still;

    public bool On { get; private set; }

    /// <summary>Seen in another way (PointerWatch), or not seen for a while.</summary>
    public void Set(bool on) { On = on; _still = 0; _tracking = false; }

    private long _pushed; // when the stick was last pushed: Windows can send a moment of "let go" in between

    /// <summary>Right now the pointer goes where the stick points.</summary>
    public bool Moving => _tracking && _agree >= Agree;

    /// <summary>Another hand moves the pointer (Sidebar's own cursor), or the stick is let go.</summary>
    public void Pause() => _tracking = false;

    /// <param name="stickX">Left stick, -1 to 1, right is positive.</param>
    /// <param name="stickY">-1 to 1, up is positive.</param>
    /// <param name="room">The pointer could go further that way (it is not at the edge of the screens).</param>
    /// <returns>True if On changed.</returns>
    public bool Feed(long now, double stickX, double stickY, int x, int y, bool showing, bool room)
    {
        var push = Math.Sqrt(stickX * stickX + stickY * stickY);
        if (push < 0.3) { if (now - _pushed > 80) _tracking = false; return false; }
        _pushed = now;
        if (!_tracking)
        {
            _tracking = true;
            (_x, _y, _last, _agree, _travel) = (x, y, now, 0, 0);
            return false;
        }
        double dx = x - _x, dy = y - _y, distance = Math.Sqrt(dx * dx + dy * dy);
        (_x, _y) = (x, y);
        if (distance >= 1)
        {
            if ((dx * stickX - dy * stickY) / (distance * push) > (distance < 4 ? 0.6 : 0.88)) // whole pixels: short steps are less exact
            { _agree++; _travel += distance; }
            else { _agree = 0; _travel = 0; }
        }
        if (distance >= 1) _still = 0;
        else if (push >= 0.5 && room) _still += Math.Min(now - _last, 50);
        _last = now;
        if (_still >= 100) { _agree = 0; _travel = 0; }

        var on = On;
        if (_agree >= Agree && _travel >= Travel && showing) on = true;
        else if (_still >= StillMs) on = false;
        if (on == On) return false;
        On = on;
        return true;
    }
}
