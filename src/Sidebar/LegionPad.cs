using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// The controller of the Legion Go S on its own second channel. While the Game Bar is open, Windows gives a controller's input
/// to it alone: the driver, XInput, GameInput, raw input and the Xbox part itself tell every other program nothing (measured).
/// The Game Bar has only the virtual controller, once Windows has let go of the real one (PadLink), so it would get nothing at
/// all. The channel Lenovo has for its own program goes on (measured: 125 reports a second, before, during and after), and
/// Sidebar passes on what comes there for that time. It is only ever read, never written to: settings go through it, too.
///
/// That Windows keeps the input back is seen from the Xbox part: it sends 250 reports a second, pressed or not, and falls silent.
/// Which button is which is known from hhd (Handheld Daemon). It is checked against the driver in every normal use, and a button that
/// does not agree is left out. The places of the sticks are known from hhd and InputPlumber, and checked the same way.
/// </summary>
internal static class LegionPad
{
    private const string Device = "VID_1A86&PID_E310";
    private const int Length = 33, SilentMs = 60, FirstMs = 150, AliveMs = 100;

    /// <summary>For tests: the port of a controller that is taken for one with such a channel.</summary>
    internal static string? TestPort { get; set; }

    /// <summary>The controller at this USB port has the channel.</summary>
    public static bool Is(string port) => port.Contains(Device, StringComparison.OrdinalIgnoreCase) || port.Equals(TestPort, StringComparison.OrdinalIgnoreCase);

    /// <summary>It is to be read: hidden on the desktop, and Windows itself does not have it.</summary>
    public static volatile bool Wanted;

    private static long Now => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
    private static volatile byte[]? _report;
    private static long _ownAt, _xboxAt, _xboxOpened; // 0: not open

    internal static void Own(byte[] report) { _report = report; Interlocked.Exchange(ref _ownAt, Now); }
    internal static void Xbox() => Interlocked.Exchange(ref _xboxAt, Now);
    internal static void XboxOpened(bool open) => Interlocked.Exchange(ref _xboxOpened, open ? Now : 0);

    /// <summary>Windows keeps the input back at the moment: the Xbox part is silent and the own channel goes on.</summary>
    public static bool KeptBack
    {
        get
        {
            var now = Now;
            var opened = Interlocked.Read(ref _xboxOpened);
            // Silent from the start: the Game Bar was open already when Sidebar began to read.
            return Wanted && opened != 0 && now - opened > FirstMs && now - Interlocked.Read(ref _ownAt) < AliveMs && now - Interlocked.Read(ref _xboxAt) > SilentMs;
        }
    }

    private static bool _was;

    /// <summary>What is pressed, while Windows keeps it back. Asked by the bridge for every state the driver tells.</summary>
    public static bool Read(Native.XINPUT_GAMEPAD driver, out Native.XINPUT_GAMEPAD pad)
    {
        pad = default;
        if (!Wanted || _report is not { } report) return false;
        var buttons = Buttons(report);
        if (!KeptBack) { _was = false; Compare(driver, buttons, report); return false; }
        if (!_was)
        {
            _was = true;
            Log.Info($"[controller] Windows keeps the controller for the window in front (Game Bar {(GameBarWatch.Open ? "open" : "not seen")}): read from its own channel; buttons that agreed 0x{_agreed:X5}, left out 0x{_wrong:X5}, stick axes known {Enumerable.Range(0, 4).Count(Known)} of 4");
        }
        buttons &= ~_wrong;
        pad.wButtons = (ushort)buttons;
        pad.bLeftTrigger = (buttons & PadChord.LeftTrigger) != 0 ? (byte)255 : (byte)0;
        pad.bRightTrigger = (buttons & PadChord.RightTrigger) != 0 ? (byte)255 : (byte)0;
        (pad.sThumbLX, pad.sThumbLY, pad.sThumbRX, pad.sThumbRY) = (Axis(report, 0), Axis(report, 1), Axis(report, 2), Axis(report, 3));
        return true;
    }

    // ---------- the buttons ----------

    // Byte 0 is always 0. Bits 0 and 1 of byte 1 (Legion L and R) and of byte 3 (Y1 and Y2) are none of the Xbox buttons.
    private static readonly (int Byte, int Bit, int Button)[] Places =
    [
        (1, 2, 0x0040), (1, 3, 0x0080), (1, 4, 0x0001), (1, 5, 0x0002), (1, 6, 0x0004), (1, 7, 0x0008),
        (2, 0, 0x1000), (2, 1, 0x2000), (2, 2, 0x4000), (2, 3, 0x8000), (2, 4, 0x0100), (2, 5, PadChord.LeftTrigger), (2, 6, 0x0200), (2, 7, PadChord.RightTrigger),
        (3, 6, 0x0020), (3, 7, 0x0010),
    ];

    internal static int Buttons(byte[] report)
    {
        var buttons = 0;
        foreach (var (at, bit, button) in Places) if ((report[at] >> bit & 1) != 0) buttons |= button;
        return buttons;
    }

    private const int SteadyMs = 100;
    private static int _driver, _own, _agreed, _wrong;
    private static long _since;
    private static bool _compared;

    /// <summary>Both ways tell of the same press while Windows keeps nothing back: whether they agree, once nothing has changed for a moment.</summary>
    private static void Compare(Native.XINPUT_GAMEPAD pad, int own, byte[] report)
    {
        var now = Now;
        if (now - Interlocked.Read(ref _xboxAt) > 20 || now - Interlocked.Read(ref _ownAt) > 20) { _since = now; _compared = false; Array.Fill(StickSince, now); return; }
        CompareSticks(pad, report, now);
        var driver = pad.wButtons & 0xF3FF | (pad.bLeftTrigger > 200 ? PadChord.LeftTrigger : 0) | (pad.bRightTrigger > 200 ? PadChord.RightTrigger : 0);
        // A trigger pulled halfway: where the channel's own bit changes is not known.
        var unsure = (pad.bLeftTrigger is > 0 and <= 200 ? PadChord.LeftTrigger : 0) | (pad.bRightTrigger is > 0 and <= 200 ? PadChord.RightTrigger : 0);
        if (driver != _driver || own != _own) { (_driver, _own, _since, _compared) = (driver, own, now, false); return; }
        if (_compared || now - _since < SteadyMs) return;
        _compared = true;
        var both = driver & own;
        var against = (driver ^ own) & ~unsure;
        if ((against & ~_wrong) != 0) Log.Info($"[controller] its own channel tells of other buttons (0x{own:X5}) than the driver (0x{driver:X5}): those that differ are left out while the Game Bar is open");
        _wrong = (_wrong | against) & ~both;
        if (_agreed == 0 && both != 0) Log.Info($"[controller] its own channel agrees with the driver (0x{both:X5})");
        _agreed |= both;
    }

    // ---------- the sticks ----------
    //
    // Four bytes, -128 to 127, 0 in the middle: left X, left Y, right X, right Y, up is positive as in Windows (hhd and
    // InputPlumber, which steers this controller on Linux). So they work from the first moment. Should the driver tell otherwise,
    // the axis starts again with all eight possibilities, and what the driver tells rules them out until one is left.

    private const int FirstStick = 5, All = 0xFF, Enough = 10; // reports with the stick pushed: 80 ms
    private static string File_ => Path.Combine(AppPaths.DataDir, "legion-sticks.txt");
    private static readonly int[] Possible = [1 << 0, 1 << 2, 1 << 4, 1 << 6]; // bit: 2 * which of the four bytes, 1 more: the other way round
    private static readonly int[] Samples = [Enough, Enough, Enough, Enough];
    private static readonly int[] StickAt = new int[4];
    private static readonly long[] StickSince = new long[4];
    private static readonly int[] OwnAt = new int[4];
    private static long _ownSince;
    private static readonly int[] Doubts = new int[4]; // pushes in a row that did not fit what is known
    private static readonly long[] DoubtOf = new long[4];
    private static byte[]? _sticksOf;

    private static bool Known(int axis) => BitOperations.PopCount((uint)Possible[axis]) == 1 && Samples[axis] >= Enough;

    private static int Value(byte[] report, int possibility) => (possibility & 1) == 0 ? (sbyte)report[FirstStick + possibility / 2] : -(sbyte)report[FirstStick + possibility / 2];

    private static short Axis(byte[] report, int axis) =>
        Known(axis) ? (short)Math.Clamp(Value(report, BitOperations.TrailingZeroCount(Possible[axis])) * 258, short.MinValue, short.MaxValue) : (short)0;

    private static void CompareSticks(Native.XINPUT_GAMEPAD pad, byte[] report, long now)
    {
        if (ReferenceEquals(report, _sticksOf)) return; // once for every report
        _sticksOf = report;
        // One of the two is always a little ahead: only what both have told of for a moment is compared.
        for (var i = 0; i < 4; i++)
        {
            int its = (sbyte)report[FirstStick + i];
            if (Math.Abs(its - OwnAt[i]) > 12) { OwnAt[i] = its; _ownSince = now; }
        }
        ReadOnlySpan<short> axes = [pad.sThumbLX, pad.sThumbLY, pad.sThumbRX, pad.sThumbRY];
        for (var axis = 0; axis < 4; axis++)
        {
            int value = axes[axis];
            if (Math.Abs(value - StickAt[axis]) > 3000) { StickAt[axis] = value; StickSince[axis] = now; }
            if (now - StickSince[axis] < SteadyMs || now - _ownSince < SteadyMs || Math.Abs(value) is > 6000 and < 24000) continue;
            var before = Known(axis);
            var left = Possible[axis];
            for (var p = 0; p < 8; p++)
            {
                var its = Value(report, p);
                if (Math.Abs(value) <= 6000 ? Math.Abs(its) > 50 : value > 0 ? its < 60 : its > -60) left &= ~(1 << p);
            }
            if (left == 0)
            {
                // What is known is only given up after three separate pushes that do not fit.
                var push = Math.Max(StickSince[axis], _ownSince);
                if (before && (push == DoubtOf[axis] || ++Doubts[axis] < 3)) { DoubtOf[axis] = push; continue; }
                Possible[axis] = All; Samples[axis] = 0; Doubts[axis] = 0;
            }
            else
            {
                Possible[axis] = left;
                if (Math.Abs(value) >= 24000) { Doubts[axis] = 0; if (Samples[axis] < Enough) Samples[axis]++; }
            }
            if (Known(axis) != before) Keep();
        }
    }

    private static void Keep()
    {
        Log.Info($"[controller] its own channel: stick axes known {Enumerable.Range(0, 4).Count(Known)} of 4");
        try { File.WriteAllText(File_, string.Join(' ', Enumerable.Range(0, 4).Select(a => Known(a) ? Possible[a] : All))); } catch { }
    }

    private static void Remember()
    {
        try
        {
            if (!File.Exists(File_)) return;
            var kept = File.ReadAllText(File_).Split(' ').Select(int.Parse).ToArray();
            for (var axis = 0; axis < 4 && kept.Length == 4; axis++) if (kept[axis] is > 0 and < All && BitOperations.PopCount((uint)kept[axis]) == 1) (Possible[axis], Samples[axis]) = (kept[axis], Enough);
        }
        catch { }
    }

    // ---------- reading the two ----------

    private static readonly object Gate = new();
    private static readonly HashSet<string> Open = new(StringComparer.OrdinalIgnoreCase);
    private static bool _started;

    public static void Start()
    {
        lock (Gate) { if (_started) return; _started = true; }
        Remember();
        new Thread(() =>
        {
            while (true)
            {
                try { if (Wanted) { int open; lock (Gate) open = Open.Count; if (open < 2) Look(); } }
                catch (Exception ex) { Log.Once("legion-pad", "[controller] its own channel: " + ex.Message); }
                for (var i = 0; i < 20; i++) { var before = Wanted; Thread.Sleep(25); if (Wanted && !before) break; } // at once when it is to be read
            }
        }) { IsBackground = true, Name = "Sidebar.LegionPad" }.Start();
    }

    private static void Look()
    {
        foreach (var path in DriverPad.HidPaths())
        {
            if (!path.Contains(Device, StringComparison.OrdinalIgnoreCase)) continue;
            var own = path.Contains("&mi_06", StringComparison.OrdinalIgnoreCase);
            if (!own && !path.Contains("ig_", StringComparison.OrdinalIgnoreCase)) continue;
            lock (Gate) if (Open.Contains(path)) continue;
            var handle = CreateFileW(path, 0x80000000 /* read */, 3 /* shared */, IntPtr.Zero, 3, 0x40000000 /* overlapped */, IntPtr.Zero);
            if (handle.IsInvalid) { Log.Once("legion-pad" + own, $"[controller] {(own ? "its own channel" : "its Xbox part")} cannot be read (Windows error {Marshal.GetLastWin32Error()})"); handle.Dispose(); continue; }
            var length = 0;
            if (HidD_GetPreparsedData(handle, out var description))
            {
                var caps = new byte[64];
                HidP_GetCaps(description, caps);
                HidD_FreePreparsedData(description);
                // usage 1 of page FFA0
                if (!own || BitConverter.ToUInt16(caps, 0) == 1 && BitConverter.ToUInt16(caps, 2) == 0xFFA0 && BitConverter.ToUInt16(caps, 4) == Length) length = BitConverter.ToUInt16(caps, 4);
            }
            if (length == 0) { Log.Once("legion-pad-kind" + own, $"[controller] {(own ? "its own channel" : "its Xbox part")} is not as expected: not used"); handle.Dispose(); continue; }
            lock (Gate) Open.Add(path);
            new Thread(() => Loop(path, own, handle, length)) { IsBackground = true, Name = "Sidebar.LegionPad.Read", Priority = ThreadPriority.AboveNormal }.Start();
        }
    }

    private static void Loop(string path, bool own, SafeFileHandle handle, int length)
    {
        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, 1 /* unbuffered */, isAsync: true);
            if (!own) XboxOpened(true);
            Log.Info($"[controller] {(own ? "its own channel" : "its Xbox part")} is read");
            var report = new byte[length];
            while (Wanted && stream.Read(report, 0, length) is var read and > 0)
                if (!own) Xbox();
                else if (read == Length) Own((byte[])report.Clone());
        }
        catch { } // gone: connected anew
        if (own) _report = null; else XboxOpened(false);
        handle.Dispose();
        lock (Gate) Open.Remove(path);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, [Out] byte[] caps);
}