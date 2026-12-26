namespace Sidebar;

/// <summary>
/// View + Y, the controller's shortcut for the panel, is kept from the game: Y does not reach it (and after closing the
/// panel View neither) until the button is let go. Only while the shortcut is Sidebar's (see RetroBat).
/// </summary>
public sealed class PadShortcut
{
    public const ushort View = 0x0020, Y = 0x8000;
    private ushort _last, _hidden;

    /// <summary>What the game may see of the buttons. To be asked for every state of the controller, also while the panel is out.</summary>
    public ushort ForGame(ushort buttons, bool panelOpen, Func<bool> ours)
    {
        var pressed = buttons & ~_last;
        _last = buttons;
        if ((pressed & Y) != 0 && (buttons & View) != 0 && (panelOpen || ours())) _hidden = panelOpen ? (ushort)(View | Y) : Y;
        _hidden &= buttons; // let go: the game's again
        return (ushort)(buttons & ~_hidden);
    }
}

/// <summary>
/// While RetroBat runs (its menu, EmulationStation, stays open behind every emulator), View + Y belongs to it: there it
/// loads the save state. Every other button together with View has a job there too. The keyboard shortcut stays.
/// </summary>
internal static class RetroBat
{
    private static bool _running;
    private static long _checked = long.MinValue / 2;
    private static readonly object Gate = new();

    public static bool Running
    {
        get
        {
            lock (Gate)
            {
                if (Environment.TickCount64 - _checked < 1000) return _running;
                var found = System.Diagnostics.Process.GetProcessesByName("emulationstation");
                foreach (var p in found) p.Dispose();
                (_running, _checked) = (found.Length > 0, Environment.TickCount64);
                return _running;
            }
        }
    }
}
