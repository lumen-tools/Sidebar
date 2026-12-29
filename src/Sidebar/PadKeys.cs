using System.Diagnostics;

namespace Sidebar;

/// <summary>
/// Windows steers its own apps, the task view and its questions with a controller by turning every press into a key
/// (VK_GAMEPAD_...) for the window with the focus. Its window manager (dwm) does that for every controller it has open, also
/// for the real one if it opened it before it was hidden, and it cannot be taken from it. Then every press comes twice,
/// from the real and from the virtual controller, a few milliseconds apart. The second one is stopped here, for every key and
/// every window. Held keys are repeated by Windows every 95 ms: they go on.
/// </summary>
internal static class PadKeys
{
    private const uint First = 0xC3, Last = 0xDA;
    private const int Together = 45;

    /// <summary>There are virtual controllers beside the real ones. Without them nothing can come twice.</summary>
    public static volatile bool Beside;

    // For each key, pressed and released: when the last one that went on came, by the clock here and by Windows' own.
    private static readonly (long Here, uint Windows)[] Passed = new (long, uint)[(Last - First + 1) * 2];

    /// <summary>True: this one is the second of the two. Asked by the keyboard hook's thread only.</summary>
    public static bool IsSecond(uint key, bool down, uint time)
    {
        if (key is < First or > Last || !Beside) return false;
        return IsSecond(key, down, Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency, time);
    }

    internal static bool IsSecond(uint key, bool down, long here, uint time)
    {
        ref var passed = ref Passed[(key - First) * 2 + (down ? 0 : 1)];
        var (since, between) = (here - passed.Here, unchecked(time - passed.Windows));
        // Windows' clock moves in steps of up to 16 ms. It tells two presses apart that only waited here for each other.
        if (passed.Here != 0 && since < Together && between < Together + 32)
        {
            Log.Once("pad-twice", "[controller] Windows gives its own windows every press twice, from the real and the virtual controller: the second one is stopped");
            return true;
        }
        passed = (here, time);
        return false;
    }
}
