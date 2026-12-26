namespace Sidebar;

/// <summary>
/// Reads the real controller: through XInput, and in Xbox mode, where Windows gives a controller's input only to the
/// program in front, through raw input and the panel's own page (RawPad). Only reading: nothing is changed on it.
/// </summary>
internal static class RealPad
{
    private static long _modeAsked = -10_000;
    private static volatile bool _xbox;

    /// <summary>For tests on a Windows without Xbox mode.</summary>
    public static bool Always { get; set; }

    /// <summary>Xbox mode, asked of Windows twice a second.</summary>
    public static bool InXboxMode
    {
        get
        {
            if (Always) return true;
            var now = Environment.TickCount64;
            if (now - _modeAsked >= 500) { _modeAsked = now; _xbox = XboxMode.Active; }
            return _xbox;
        }
    }

    /// <summary>Like XInputGetState (0 = connected), for a slot that holds a real controller.</summary>
    public static uint Read(uint slot, out Native.XINPUT_STATE state)
    {
        if (!InXboxMode) return Native.XInputGetStateWithGuide(slot, out state);
        if (slot == 0) { RawPad.Read(out state); return 0; }
        state = default;
        return 1167; // not connected
    }
}
