using System.Diagnostics;

namespace Sidebar;

/// <summary>
/// Windows steers its own apps, the task view and its questions with a controller by turning every press into a key
/// (VK_GAMEPAD_...) for the window with the focus. Its window manager (dwm) does that for every controller it has open, also
/// for the real one if it opened it before it was hidden. Then every press comes twice,
/// from the real and from the virtual controller, a few milliseconds apart. A controller at a USB port of its own is connected
/// anew for that (PadLink), and nothing comes twice. For the others (Bluetooth, receivers, Xbox One and later) the second one is stopped here, for every key and
/// every window. Which of the two it is does not matter. Held keys are repeated by Windows, first after 850 ms and then every
/// 95 ms: they go on, once each.
/// </summary>
internal static class PadKeys
{
    private const uint First = 0xC3, Last = 0xDA;
    // Between the two when a key is pressed anew, for repeats of a held one, and until a held one can be repeated at all.
    private const int Together = 45, Repeats = 60, BeforeRepeats = 700;

    /// <summary>Windows has a real controller beside its virtual one. Otherwise nothing can come twice.</summary>
    public static volatile bool Beside;

    /// <summary>The panel lies over the task view, which keeps the focus: what would steer the view goes to the panel. The controller Sidebar reads itself.</summary>
    public static volatile bool ForPanel;
    /// <summary>up, down, left, right, a, b: from the keyboard, while it is for the panel.</summary>
    public static event Action<string>? Pressed;

    /// <summary>True: the key does not go on.</summary>
    public static bool Takes(uint key, bool down)
    {
        if (!ForPanel) return false;
        if (key is >= First and <= Last) return true;
        var to = key switch { 0x26 => "up", 0x28 => "down", 0x25 => "left", 0x27 => "right", 0x0D => "a", 0x1B or 0x08 => "b", _ => null };
        if (to is null) return false;
        if (down) ThreadPool.QueueUserWorkItem(_ => Pressed?.Invoke(to));
        return true;
    }

    private sealed class Key { public bool Held, Long; public Moment Pressed, Down, Up; } // Pressed: anew; Down, Up: the last ones that went on
    private readonly record struct Moment(long Here, uint Windows)
    {
        // By the clock here and by Windows' own, which moves in steps of up to 16 ms but tells two presses apart that only waited here.
        public bool Within(int ms, Moment now) => Here != 0 && now.Here - Here < ms && unchecked(now.Windows - Windows) < ms + 32;
    }
    private static readonly Key[] Keys = Enumerable.Range(0, (int)(Last - First + 1)).Select(_ => new Key()).ToArray();

    /// <summary>True: this one is the second of the two. Asked by the keyboard hook's thread only.</summary>
    public static bool IsSecond(uint key, bool down, uint time)
    {
        if (key is < First or > Last || !Beside) return false;
        if (!IsSecond(Keys[key - First], down, new Moment(Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency, time))) return false;
        Log.Once("pad-twice", "[controller] Windows gives its own windows every press twice, from the real and the virtual controller: the second one is stopped");
        return true;
    }

    private static bool IsSecond(Key key, bool down, Moment now)
    {
        if (down)
        {
            // Held already: it cannot be pressed again, and it is too early for a repeat. The second one can be late when Windows is busy.
            if (key.Held ? key.Pressed.Within(BeforeRepeats, now) || key.Down.Within(Repeats, now) : key.Down.Within(Together, now)) return true;
            // Just released after a long hold: a last repeat of the second one, not a new press.
            if (!key.Held && key.Long && key.Up.Within(Together, now)) return true;
            // Not held, or its release never came and it is a new press, not a repeat.
            if (!key.Held || !key.Down.Within(1200, now)) key.Pressed = now;
            key.Held = true;
            key.Down = now;
            return false;
        }
        if (!key.Held && key.Up.Within(2000, now)) return true; // released already, and not pressed since
        key.Long = !key.Pressed.Within(BeforeRepeats, now);
        key.Held = false;
        key.Up = now;
        return false;
    }
}
