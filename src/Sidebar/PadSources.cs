namespace Sidebar;

/// <summary>
/// Xbox mode: the controller for Desktop Mode from every way there is. Windows does not keep to one of them while a game
/// stays in front: raw input can fall silent although the panel's page, or Windows' usual way, still gets everything.
/// What is pressed on any way that is alive counts; one that has stopped while the others go on is left out, so nothing
/// it saw last stays pressed.
/// </summary>
internal static class PadSources
{
    public const int Raw = 0, XInput = 1, Page = 2, Device = 3, GameInput = 4;
    private static readonly string[] Names = ["raw input", "XInput", "the panel's page", "the device itself", "GameInput"];
    private static readonly object Gate = new();
    private static readonly Native.XINPUT_GAMEPAD[] Pads = new Native.XINPUT_GAMEPAD[5];
    // What each controller has pressed, by way: one that lies still (a handheld's own) must not wipe out what another one does.
    private static readonly Dictionary<string, Native.XINPUT_GAMEPAD>[] Each = [new(), new(), new(), new(), new()];
    private static readonly long[] Changed = new long[5];
    private static readonly int[] Seen = new int[5];
    private static readonly long[] AskAgain = new long[4]; // empty slots are slow to ask
    private const int Alive = 250; // ms behind the way that changed last

    public static void Set(int way, Native.XINPUT_GAMEPAD pad, string device = "")
    {
        lock (Gate)
        {
            // Any controller's news shows that this way is alive, also where another one's stick is further out and hides it.
            if (Same(pad, Each[way].GetValueOrDefault(device))) return;
            Pads[way] = pad = Together(Each[way], device, pad);
            Changed[way] = Environment.TickCount64;
            if (Used(pad).Any) Seen[way]++;
        }
    }

    /// <summary>This controller is so now: what all of them together have pressed.</summary>
    internal static Native.XINPUT_GAMEPAD Together(Dictionary<string, Native.XINPUT_GAMEPAD> each, string device, Native.XINPUT_GAMEPAD pad)
    {
        if (Same(pad, default)) each.Remove(device);
        else each[device] = pad;
        var all = new Native.XINPUT_GAMEPAD();
        foreach (var one in each.Values) Add(ref all, one);
        return all;
    }

    /// <summary>A controller that is no longer there has nothing pressed.</summary>
    public static void Keep(HashSet<string> there)
    {
        lock (Gate)
            foreach (var way in new[] { Raw, Device })
                foreach (var device in Each[way].Keys.Where(d => !there.Contains(d)).ToList()) Set(way, default, device);
    }

    public static Native.XINPUT_GAMEPAD Read()
    {
        AskXInput();
        RawPad.Read(out _); // starts it
        GameInputPad.Read(out var windows);
        Set(GameInput, windows);
        lock (Gate)
        {
            var all = new Native.XINPUT_GAMEPAD();
            var newest = Changed.Max();
            for (var i = 0; i < Pads.Length; i++) if (newest - Changed[i] <= Alive) Add(ref all, Pads[i]);
            return all;
        }
    }

    /// <summary>Which ways something came on since the last time this was asked.</summary>
    public static string TakeSeen()
    {
        lock (Gate)
        {
            var text = string.Join(", ", Enumerable.Range(0, Pads.Length).Select(i => $"{Names[i]} {Seen[i]}"));
            Array.Clear(Seen);
            return text;
        }
    }

    private static void AskXInput()
    {
        var pad = new Native.XINPUT_GAMEPAD();
        var now = Environment.TickCount64;
        for (uint slot = 0; slot < 4; slot++)
        {
            if (now < Interlocked.Read(ref AskAgain[slot])) continue;
            if (Native.XInputGetState(slot, out var state) == 0) Add(ref pad, state.Gamepad);
            else Interlocked.Exchange(ref AskAgain[slot], now + 1500);
        }
        Set(XInput, pad);
    }

    /// <summary>Whether a button (or trigger) is held, and whether anything at all is used.</summary>
    public static (bool Buttons, bool Any) Used(Native.XINPUT_GAMEPAD pad)
    {
        static bool Far(short axis) => axis is > 9000 or < -9000;
        var buttons = pad.wButtons != 0 || pad.bLeftTrigger > 40 || pad.bRightTrigger > 40;
        return (buttons, buttons || Far(pad.sThumbLX) || Far(pad.sThumbLY) || Far(pad.sThumbRX) || Far(pad.sThumbRY));
    }

    internal static void Add(ref Native.XINPUT_GAMEPAD all, Native.XINPUT_GAMEPAD pad)
    {
        static short Further(short a, short b) => Math.Abs((int)b) > Math.Abs((int)a) ? b : a;
        all.wButtons |= pad.wButtons;
        all.bLeftTrigger = Math.Max(all.bLeftTrigger, pad.bLeftTrigger);
        all.bRightTrigger = Math.Max(all.bRightTrigger, pad.bRightTrigger);
        (all.sThumbLX, all.sThumbLY) = (Further(all.sThumbLX, pad.sThumbLX), Further(all.sThumbLY, pad.sThumbLY));
        (all.sThumbRX, all.sThumbRY) = (Further(all.sThumbRX, pad.sThumbRX), Further(all.sThumbRY, pad.sThumbRY));
    }

    internal static bool Same(Native.XINPUT_GAMEPAD a, Native.XINPUT_GAMEPAD b) =>
        a.wButtons == b.wButtons && a.bLeftTrigger == b.bLeftTrigger && a.bRightTrigger == b.bRightTrigger
        && a.sThumbLX == b.sThumbLX && a.sThumbLY == b.sThumbLY && a.sThumbRX == b.sThumbRX && a.sThumbRY == b.sThumbRY;
}
