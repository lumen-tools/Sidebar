using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// The controller as a mouse, made by Sidebar itself: right stick moves, left stick is the wheel, right
/// trigger is the left button, left trigger the right one. Windows' own gamepad cursor (Game Bar) does not get along with
/// a hidden controller and a virtual one beside it; this one reads the real controller, which Sidebar always sees.
/// It waits while the panel is out and works everywhere, also in games and in Xbox mode. Never beside the Game Bar's own
/// cursor: as soon as that one runs, this one goes off, and it cannot be switched on until the other is off.
/// </summary>
internal sealed class GamepadCursor : IDisposable
{
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _on, _running = true, _windowsCursor;
    private readonly LeftStickCursor _watch = new();
    private PointerWatch? _pointer;     // only while this cursor is on
    private volatile string? _other;    // another program moves the pointer: how
    private long _seen;                 // when the Game Bar's cursor was last seen moving
    private bool _left, _right; // mouse buttons held down by the triggers

    public volatile bool PanelOpen;
    /// <summary>Whether the Game Bar's own cursor is on (then this one is off).</summary>
    public bool WindowsCursor => _windowsCursor;
    public event Action? Changed;

    public GamepadCursor()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.GamepadCursor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public bool On
    {
        get => _on;
        set { if (_on == value) return; _on = value; Log.Info("[cursor] gamepad cursor " + (value ? "on" : "off")); _wake.Set(); }
    }

    private const double DeadZone = 0.16;
    private const int Pressed = 90, Released = 50; // triggers, 0 to 255

    private void Loop()
    {
        double restX = 0, restY = 0, wheel = 0;
        long last = 0, moved = 0, sampled = 0;
        while (_running)
        {
            try
            {
                var tick = Environment.TickCount64;
                double x = 0, y = 0, scroll = 0, leftX = 0, leftY = 0;
                byte rightTrigger = 0, leftTrigger = 0;
                var connected = false;
                for (uint slot = 0; slot < 4; slot++)
                {
                    if (ControllerBridge.IsVirtual((int)slot) || RealPad.Read(slot, out var state) != 0) continue;
                    connected = true;
                    var pad = state.Gamepad;
                    var (px, py) = Stick(pad.sThumbRX, pad.sThumbRY);
                    if (Math.Abs(px) + Math.Abs(py) > Math.Abs(x) + Math.Abs(y)) (x, y) = (px, py);
                    var (_, w) = Stick(0, pad.sThumbLY);
                    if (Math.Abs(w) > Math.Abs(scroll)) scroll = w;
                    double lx = pad.sThumbLX / 32767.0, ly = pad.sThumbLY / 32767.0;
                    if (Math.Abs(lx) + Math.Abs(ly) > Math.Abs(leftX) + Math.Abs(leftY)) (leftX, leftY) = (lx, ly);
                    rightTrigger = Math.Max(rightTrigger, pad.bRightTrigger);
                    leftTrigger = Math.Max(leftTrigger, pad.bLeftTrigger);
                }

                // The Game Bar's cursor: looked for all the time, also while this one is off.
                if (x != 0 || y != 0) moved = tick;
                if (tick - moved < 200) _watch.Pause();
                else if (tick - sampled >= 15)
                {
                    sampled = tick;
                    if (Watch(tick, leftX, leftY))
                    {
                        Found(_watch.On, _watch.On ? "the pointer follows the left stick" : "the pointer stays");
                    }
                }

                if (_other is { } how) { _other = null; if (!_windowsCursor) { _watch.Set(true); Found(true, "pointer " + how); } }
                // Not seen moving for a while (its switch says nothing): free again; it goes off anew with the first move.
                if (_windowsCursor && tick - _seen > 30_000) { _watch.Set(false); Found(false, "not seen for 30 s"); }

                if (_on && _pointer is null)
                {
                    _other = null;
                    _pointer = new PointerWatch();
                    _pointer.Other += text => { _other = text; _wake.Set(); };
                }
                else if (!_on && _pointer is { } done) { _pointer = null; done.Dispose(); Log.Info("[cursor] while it was on: " + done.Summary); }

                if (!_on || PanelOpen)
                {
                    Let();
                    last = 0;
                    // Nothing to do: seldom. The left stick is pushed: often enough to see what the pointer does.
                    _wake.WaitOne(!connected ? 500 : Math.Abs(leftX) + Math.Abs(leftY) > 0.3 ? 16 : 40);
                    continue;
                }

                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var seconds = last == 0 ? 0 : Math.Min(0.05, System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalSeconds);
                last = now;
                if (x != 0 || y != 0)
                {
                    var speed = GetSystemMetrics(1 /* CYSCREEN */) * 1.3; // pixels a second with the stick pushed all the way
                    restX += x * speed * seconds;
                    restY -= y * speed * seconds;
                    int dx = (int)restX, dy = (int)restY;
                    restX -= dx; restY -= dy;
                    if (dx != 0 || dy != 0) Move(dx, dy);
                }
                else restX = restY = 0;

                wheel = scroll == 0 ? 0 : wheel + scroll * 1800 * seconds; // 15 notches a second at most
                if (Math.Abs(wheel) >= 30) { var step = (int)(wheel / 30) * 30; wheel -= step; Send(0x0800 /* WHEEL */, data: step); }

                Button(ref _left, rightTrigger, 0x0002, 0x0004);
                Button(ref _right, leftTrigger, 0x0008, 0x0010);
                Thread.Sleep(x != 0 || y != 0 || scroll != 0 ? 4 : 8);
            }
            catch (Exception ex) { Log.Once("cursor", "[cursor] " + ex.Message); Thread.Sleep(500); }
        }
        Let();
    }

    private bool Watch(long now, double stickX, double stickY)
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info)) { _watch.Pause(); return false; }
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), right = left + GetSystemMetrics(78), bottom = top + GetSystemMetrics(79);
        var (x, y) = (info.at.X, info.at.Y);
        // Far enough from the edge the stick points to, on both axes that are pushed.
        var room = (stickX > 0.3 ? x < right - 8 : stickX > -0.3 || x > left + 8) && (stickY > 0.3 ? y > top + 8 : stickY > -0.3 || y < bottom - 8);
        _pointer?.Sample(x, y, (info.flags & 1) != 0);
        var changed = _watch.Feed(now, stickX, stickY, x, y, (info.flags & 1) != 0, room);
        if (_watch.Moving) _seen = now;
        return changed;
    }

    private void Found(bool on, string how)
    {
        _windowsCursor = on;
        if (on) _seen = Environment.TickCount64;
        Log.Info($"[cursor] the Game Bar's gamepad cursor is {(on ? "on" : "off")} ({how}){(on && _on ? ": Desktop Mode goes off" : "")}");
        if (on) _on = false;
        Changed?.Invoke();
    }

    /// <summary>-1 to 1, 0 inside the dead zone; small movements are finer.</summary>
    private static (double X, double Y) Stick(short x, short y)
    {
        double fx = x / 32767.0, fy = y / 32767.0, length = Math.Sqrt(fx * fx + fy * fy);
        if (length < DeadZone) return (0, 0);
        var strength = Math.Min(1, (length - DeadZone) / (1 - DeadZone));
        strength *= strength;
        return (fx / length * strength, fy / length * strength);
    }

    private static void Button(ref bool held, byte trigger, uint down, uint up)
    {
        if (!held && trigger >= Pressed) { held = true; Send(down); }
        else if (held && trigger <= Released) { held = false; Send(up); }
    }

    /// <summary>No button stays pressed when the cursor stops.</summary>
    private void Let()
    {
        if (_left) { _left = false; Send(0x0004); }
        if (_right) { _right = false; Send(0x0010); }
    }

    /// <summary>To an exact place, so Windows' pointer acceleration does not change the speed.</summary>
    private static void Move(int dx, int dy)
    {
        if (!GetCursorPos(out var at)) return;
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width < 2 || height < 2) return;
        var x = Math.Clamp(at.X + dx, left, left + width - 1) - left;
        var y = Math.Clamp(at.Y + dy, top, top + height - 1) - top;
        Send(0x0001 | 0x8000 | 0x4000 /* MOVE, ABSOLUTE, VIRTUALDESK */, (int)(((long)x * 65536 + width - 1) / width), (int)(((long)y * 65536 + height - 1) / height));
    }

    private static void Send(uint flags, int x = 0, int y = 0, int data = 0)
    {
        var input = new[] { new INPUT { type = 0 /* MOUSE */, dx = x, dy = y, mouseData = data, dwFlags = flags, dwExtraInfo = PointerWatch.Own } };
        SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        _on = false;
        _running = false;
        _wake.Set();
        _thread.Join(500);
        _pointer?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; private readonly uint _align; public int dx, dy, mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr cursor; public POINT at; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
