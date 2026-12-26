using System.Numerics;

namespace Sidebar;

/// <summary>
/// The rules of the controller's shortcut for the panel (chosen under Settings, or none), without Windows, so they can be
/// tested. Buttons are XInput's bits; the triggers, which XInput has as numbers, get two bits of their own.
/// </summary>
public static class PadChord
{
    public const int View = 0x0020, B = 0x2000, Y = 0x8000, LeftTrigger = 0x10000, RightTrigger = 0x20000;
    public const int Default = View | Y, None = 0;
    private const int DPad = 0x000F, All = 0x0000F3FF | LeftTrigger | RightTrigger; // not the Xbox button: Windows' own

    private static readonly (int Bit, string Name)[] Names =
    [
        (0x0020, "View"), (0x0010, "Menu"), (0x0100, "LB"), (0x0200, "RB"), (LeftTrigger, "LT"), (RightTrigger, "RT"), (0x0040, "Left stick"), (0x0080, "Right stick"),
        (0x0001, "D-pad up"), (0x0002, "D-pad down"), (0x0004, "D-pad left"), (0x0008, "D-pad right"), (0x1000, "A"), (B, "B"), (0x4000, "X"), (Y, "Y"),
    ];

    public static int Buttons(ushort buttons, byte leftTrigger, byte rightTrigger) =>
        (buttons | (leftTrigger > 100 ? LeftTrigger : 0) | (rightTrigger > 100 ? RightTrigger : 0)) & All;

    /// <summary>Two to four buttons, and not only the D-pad (its diagonals are two at once). Or none.</summary>
    public static bool Allowed(int chord) =>
        chord == None || (chord & ~All) == 0 && BitOperations.PopCount((uint)chord) is >= 2 and <= 4 && (chord & ~DPad) != 0;

    /// <summary>The last button of it just went down.</summary>
    public static bool Completed(int chord, int buttons, int pressed) => chord != None && (buttons & chord) == chord && (pressed & chord) != 0;

    public static string Describe(int chord) => string.Join(" + ", Names.Where(n => (chord & n.Bit) != 0).Select(n => n.Name));
}

/// <summary>Keeps the shortcut from the game: the button that completes it, and after closing the panel everything still held, until it is let go.</summary>
public sealed class PadShortcut
{
    private int _last, _hidden;
    private bool _wasOpen;

    /// <summary>What the game may see of the buttons. To be asked for every state of the controller, also while the panel is out.</summary>
    public int ForGame(int buttons, int chord, bool panelOpen)
    {
        var pressed = buttons & ~_last;
        _last = buttons;
        if (PadChord.Completed(chord, buttons, pressed)) _hidden |= panelOpen ? chord : pressed & chord;
        if (_wasOpen && !panelOpen) _hidden |= buttons; // what closed the panel (A, B) is not a press in the game
        _wasOpen = panelOpen;
        _hidden &= buttons; // let go: the game's again
        return buttons & ~_hidden;
    }
}

/// <summary>Asked for a new shortcut: what is pressed together, from the first button until one is let go.</summary>
public sealed class PadCapture
{
    public const int Refused = -1, Cancelled = -2;
    private bool _ready; // the button that asked for it (A) was let go
    private int _most;

    /// <summary>Null while it goes on, then the shortcut, Refused or Cancelled (B alone).</summary>
    public int? Feed(int buttons)
    {
        if (!_ready) { _ready = buttons == 0; return null; }
        _most |= buttons;
        if ((_most & ~buttons) == 0) return null; // nothing pressed yet, or all still held
        return _most == PadChord.B ? Cancelled : PadChord.Allowed(_most) ? _most : Refused;
    }
}
