namespace Sidebar;

/// <summary>Reads the real controllers: always from their driver, on the desktop as in Xbox mode (DriverPad). Only reading: nothing is changed on them.</summary>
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

    /// <summary>Like XInputGetState (0 = connected), for the place (0 to 3) of a real controller. The virtual ones are never here.</summary>
    public static uint Read(uint place, out Native.XINPUT_STATE state) => DriverPad.Read(place, out state);

    /// <summary>Whether a button (or trigger) is held on any real controller.</summary>
    public static bool ButtonHeld
    {
        get
        {
            for (uint place = 0; place < 4; place++)
                if (Read(place, out var s) == 0 && (s.Gamepad.wButtons != 0 || s.Gamepad.bLeftTrigger > 40 || s.Gamepad.bRightTrigger > 40)) return true;
            return false;
        }
    }
}
