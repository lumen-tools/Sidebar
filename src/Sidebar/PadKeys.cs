using System.Diagnostics;

namespace Sidebar;

/// <summary>
/// Windows steers its own apps, the task view and its questions with a controller by turning every press into a key
/// (VK_GAMEPAD_...) for the window with the focus. Its window manager (dwm) does that for every controller it has open, also
/// for the real one if it opened it before it was hidden, and it cannot be taken from it. Then every press comes twice,
/// from the real and from the virtual controller, usually a few milliseconds apart, later when the device is busy.
/// Sidebar reads the real controller itself, so it knows how often it was really pressed: every press lets one key through,
/// whichever of the two comes first, and no other one however late it is. Held keys are repeated by Windows, first after
/// 850 ms and then every 95 ms: they go on once each, and only as long as the button is really held.
/// A controller Sidebar does not read is told by the time alone.
/// </summary>
internal static class PadKeys
{
    private const uint First = 0xC3, Last = 0xDA;
    // Between the two when a key is pressed anew, for repeats of a held one, and until a held one can be repeated at all.
    private const int Together = 45, Repeats = 60, BeforeRepeats = 700;

    /// <summary>There are virtual controllers beside the real ones. Without them nothing can come twice.</summary>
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

    // ---------- what is really pressed on the real controllers ----------

    private const int KeyCount = (int)(Last - First + 1), Counts = 1500, StickAgain = 500;
    /// <summary>A button of the real controllers: presses that have not let a key through yet, and since when it is held or released.</summary>
    private sealed class Button { public readonly Queue<long> Open = new(); public int Held; public long Changed; }
    private static readonly Button[] Buttons = Enumerable.Range(0, KeyCount).Select(_ => new Button()).ToArray();
    private static readonly bool[,] Down = new bool[4, KeyCount];
    // From VK_GAMEPAD_A on: A B X Y, RB LB, (LT RT), D-pad up down left right, Menu View, left stick right stick
    private static readonly ushort[] Bits = [0x1000, 0x2000, 0x4000, 0x8000, 0x0200, 0x0100, 0, 0, 0x0001, 0x0002, 0x0004, 0x0008, 0x0010, 0x0020, 0x0040, 0x0080];
    private static long Clock => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
    /// <summary>Sticks and triggers have no exact point where they are pressed.</summary>
    private static bool Gradual(int key) => key is 6 or 7 or >= 16;

    /// <summary>The state of a real controller, told all the time by the one thread that reads it.</summary>
    public static void Real(int place, Native.XINPUT_GAMEPAD pad)
    {
        for (var key = 0; key < KeyCount; key++)
        {
            var was = Down[place, key];
            var point = was ? 5000 : 6000;
            var held = key switch
            {
                6 => pad.bLeftTrigger > 20,
                7 => pad.bRightTrigger > 20,
                16 => pad.sThumbLY > point, 17 => pad.sThumbLY < -point, 18 => pad.sThumbLX > point, 19 => pad.sThumbLX < -point,
                20 => pad.sThumbRY > point, 21 => pad.sThumbRY < -point, 22 => pad.sThumbRX > point, 23 => pad.sThumbRX < -point,
                _ => (pad.wButtons & Bits[key]) != 0,
            };
            if (held == was) continue;
            Down[place, key] = held;
            var button = Buttons[key];
            lock (button)
            {
                button.Changed = Clock;
                button.Held += held ? 1 : -1;
                if (!held) continue;
                while (button.Open.TryPeek(out var at) && button.Changed - at > Counts) button.Open.Dequeue(); // in a game Windows makes no keys
                button.Open.Enqueue(button.Changed);
            }
        }
    }

    /// <summary>One of the presses that have not let a key through yet.</summary>
    private static bool TakePress(Button button)
    {
        lock (button)
        {
            while (button.Open.TryPeek(out var at) && Clock - at > Counts) button.Open.Dequeue(); // Windows made no key of it
            return button.Open.TryDequeue(out _);
        }
    }

    /// <summary>The key belongs to a button that Sidebar reads: it is held, or was a moment ago.</summary>
    private static (bool Known, bool Held) Look(Button button) { lock (button) return (button.Held > 0 || button.Changed != 0 && Clock - button.Changed < Counts, button.Held > 0); }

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
        if (!IsSecond((int)(key - First), down, new Moment(Clock, time))) return false;
        Log.Once("pad-twice", "[controller] Windows gives its own windows every press twice, from the real and the virtual controller: the second one is stopped");
        return true;
    }

    private static bool IsSecond(int number, bool down, Moment now)
    {
        var key = Keys[number];
        if (down)
        {
            // Held already: it cannot be pressed again, and it is too early for a repeat. The second one can be late when Windows is busy.
            if (key.Held ? key.Pressed.Within(BeforeRepeats, now) || key.Down.Within(Repeats, now) : key.Down.Within(Together, now)) return true;
            var button = Buttons[number];
            var anew = !key.Held || !key.Down.Within(1200, now); // not held, or its release never came
            if (anew)
            {
                var pressed = TakePress(button);
                // The key can be here a moment before Sidebar has read the controller.
                for (var i = 0; i < 3 && !pressed; i++) { Thread.Sleep(1); pressed = TakePress(button); }
                if (!pressed)
                {
                    if (Look(button).Known && (!Gradual(number) || key.Down.Within(StickAgain, now))) return true;
                    // Just released after a long hold: a last repeat of the second one, not a new press.
                    if (key.Long && key.Up.Within(Together, now)) return true;
                }
                key.Pressed = now;
            }
            // A repeat that comes after the button was let go.
            else if (!Gradual(number) && Look(button) is { Known: true, Held: false }) return true;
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
