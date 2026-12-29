using System.IO;
using System.Windows.Automation;

namespace Sidebar;

/// <summary>
/// Windows' questions on the way into and out of Xbox mode ("Restart for better performance") are ordinary windows of the
/// Game Bar, and Windows steers them with every controller it knows, also with a real one that is hidden from the programs:
/// beside the virtual one every press makes two steps. Which way the real one takes there depends on the controller, so it is
/// not asked for. It is looked at what happens: a direction is given to the virtual controller only if the chosen button has
/// not changed by itself.
/// </summary>
internal static class GameBarQuestion
{
    private const int Patience = 150, Short = 50, Tap = 80;
    private const ushort Directions = 0x000F;
    private static IntPtr _known, _other;
    private static long _otherAt;

    /// <summary>
    /// The question that is in front (zero: none). It is shown in the Game Bar's own window: as the Game Bar that window lies over
    /// the others and never becomes the active one, as a question it is an active window like any other.
    /// </summary>
    public static IntPtr InFront
    {
        get
        {
            var front = Native.GetForegroundWindow();
            if (front == IntPtr.Zero || !Native.IsAppFrame(front)) return _known = IntPtr.Zero;
            if (front != _known)
            {
                // Another app: asked again now and then only, the same frame can show the Game Bar a moment later.
                if (front == _other && Environment.TickCount64 - _otherAt < 100) return IntPtr.Zero;
                (_other, _otherAt) = (front, Environment.TickCount64);
                var name = Path.GetFileName(Native.GetProcessPath(Native.PidOf(front)) ?? "");
                if (name.Length == 0 || name.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero; // still empty
                if (!name.Equals("GameBar.exe", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
                _known = front;
            }
            return ((long)Native.GetWindowLongPtr(front, Native.GWL_EXSTYLE) & Native.WS_EX_NOACTIVATE) == 0 ? front : IntPtr.Zero;
        }
    }

    /// <summary>One controller in front of one question.</summary>
    private sealed class Pad
    {
        public bool Held, Moves, Alone;             // a direction is held; the virtual one is needed; the real one is enough
        public long Since, Sent;                    // the press that is waited for (0: none), and when it was given to the virtual one
        public string? Chosen;
        public Native.XINPUT_GAMEPAD Pressed;
    }
    private static readonly Pad[] Pads = [new(), new(), new(), new()];
    private static IntPtr _question;

    /// <summary>What the virtual controller may show of the real one's state while this question is in front. By one thread.</summary>
    public static Native.XINPUT_GAMEPAD Let(IntPtr question, int place, Native.XINPUT_GAMEPAD now)
    {
        if (question != _question)
        {
            _question = question;
            for (var i = 0; i < Pads.Length; i++) Pads[i] = new Pad { Held = true }; // what is held already does not count
            Watch(question);
        }
        var pad = Pads[place];
        var time = Environment.TickCount64;
        var held = Points(now);
        var pressed = held && !pad.Held;
        pad.Held = held;
        var rest = Without(now, all: pad.Alone);
        if (pressed)
        {
            // Also while the one before is still waited for: this one counts.
            (pad.Since, pad.Sent, pad.Chosen, pad.Pressed) = (time, 0, _chosen, now);
            // Windows can be faster than Sidebar: the choice has changed just before the press was seen here.
            if (pad.Chosen is not null && time - Interlocked.Read(ref _changed) < 60) return Alone(pad, place, time);
            return rest;
        }
        if (pad.Since == 0) return rest;
        if (pad.Chosen is null && pad.Sent == 0 && _chosen is not null) { pad.Since = 0; return rest; } // just opened: not known what this one did
        var moved = pad.Chosen is not null && _chosen is { } its && its != pad.Chosen;
        if (pad.Sent == 0)
        {
            if (moved) return Alone(pad, place, time);
            // Only once it was really looked after the press; if Windows does not answer at all, it is passed on in the end.
            // Where the virtual one was needed before, it is waited for less, but never not at all: the real one may do it again.
            var patience = pad.Moves ? Short : Patience;
            if (time - pad.Since >= patience && Interlocked.Read(ref _looked) - pad.Since >= patience / 2 || time - pad.Since >= 1500) pad.Sent = time;
            return rest;
        }
        // Its press shows within a few milliseconds; what moves later was another press.
        if (moved && !pad.Moves && time - pad.Sent <= 60)
        {
            Log.Info($"[controller] place {place + 1}: Windows' question is steered by the virtual controller ({time - pad.Sent} ms after its press)");
            (pad.Moves, pad.Alone) = (true, false);
        }
        if (time - pad.Sent >= Patience) { pad.Since = 0; return rest; }
        if (held) return now;
        if (time - pad.Sent >= Tap) return rest;
        var tap = pad.Pressed;
        tap.wButtons = (ushort)(tap.wButtons & Directions | rest.wButtons);
        return tap;
    }

    private static Native.XINPUT_GAMEPAD Alone(Pad pad, int place, long time)
    {
        if (!pad.Alone) Log.Info($"[controller] place {place + 1}: Windows' question is steered by the real controller ({time - pad.Since} ms after the press), the virtual one is silent");
        (pad.Alone, pad.Moves, pad.Since) = (true, false, 0);
        return default;
    }

    private static bool Points(Native.XINPUT_GAMEPAD p) => (p.wButtons & Directions) != 0 || Math.Abs((int)p.sThumbLX) > 12000 || Math.Abs((int)p.sThumbLY) > 12000;

    /// <summary>Without its directions; with all, only the Xbox button is left.</summary>
    private static Native.XINPUT_GAMEPAD Without(Native.XINPUT_GAMEPAD p, bool all)
    {
        if (all) return new Native.XINPUT_GAMEPAD { wButtons = (ushort)(p.wButtons & 0x0400) };
        p.wButtons &= unchecked((ushort)~Directions);
        p.sThumbLX = p.sThumbLY = 0;
        return p;
    }

    private static volatile string? _chosen;
    private static long _changed, _looked; // when the choice last changed, and when the last look at it began

    /// <summary>Keeps looking which button is chosen, as long as this question is in front.</summary>
    private static void Watch(IntPtr question)
    {
        _chosen = null;
        if (question == IntPtr.Zero) return;
        new Thread(() =>
        {
            Log.Info("[controller] Windows' question is in front");
            while (_question == question)
            {
                try
                {
                    var began = Environment.TickCount64;
                    var chosen = AutomationElement.FocusedElement is { } its ? string.Join(".", its.GetRuntimeId()) : null;
                    if (_question != question) break;
                    if (chosen is not null && _chosen is { } before && chosen != before) Interlocked.Exchange(ref _changed, Environment.TickCount64);
                    _chosen = chosen;
                    Interlocked.Exchange(ref _looked, began);
                }
                catch { } // it closes at this moment
                Thread.Sleep(15);
            }
        }) { IsBackground = true, Name = "Sidebar.Question" }.Start();
    }

    /// <summary>No question is in front any more.</summary>
    public static void Gone() => _question = IntPtr.Zero;
}
