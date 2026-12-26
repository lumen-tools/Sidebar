using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// The controller as a mouse, made by Sidebar itself: right stick moves, left stick is the wheel, right
/// trigger is the left button, left trigger the right one. It reads the real controller, which Sidebar always sees. It waits
/// while the panel is out, works everywhere, also in games and in Xbox mode, and goes on and off only by its switch.
/// </summary>
internal sealed class GamepadCursor : IDisposable
{
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _on, _running = true;
    private bool _left, _right; // mouse buttons held down by the triggers

    public volatile bool PanelOpen;
    /// <summary>A game is in front (it may read the mouse's movements themselves, not the pointer's place).</summary>
    public Func<bool>? InGame { get; set; }
    /// <summary>Something is about to be sent after a rest of at least half a second.</summary>
    public event Action? Starts;
    private long _sentAt;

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
        long last = 0;
        while (_running)
        {
            if (!_on) { Let(); Tell(); _wake.WaitOne(); last = 0; continue; }
            try
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (PanelOpen) { Let(); Tell(); last = 0; Thread.Sleep(50); continue; }

                var seconds = last == 0 ? 0 : Math.Min(0.05, System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalSeconds);
                last = now;
                _told = false;
                double x = 0, y = 0, scroll = 0;
                byte rightTrigger = 0, leftTrigger = 0;
                var xbox = RealPad.InXboxMode;
                for (uint slot = 0; slot < (xbox ? 1 : 4); slot++)
                {
                    Native.XINPUT_GAMEPAD pad;
                    if (xbox) pad = PadSources.Read();
                    else if (ControllerBridge.IsVirtual((int)slot) || RealPad.Read(slot, out var state) != 0) continue;
                    else pad = state.Gamepad;
                    var (px, py) = Stick(pad.sThumbRX, pad.sThumbRY);
                    if (Math.Abs(px) + Math.Abs(py) > Math.Abs(x) + Math.Abs(y)) (x, y) = (px, py);
                    var (_, w) = Stick(0, pad.sThumbLY);
                    if (Math.Abs(w) > Math.Abs(scroll)) scroll = w;
                    rightTrigger = Math.Max(rightTrigger, pad.bRightTrigger);
                    leftTrigger = Math.Max(leftTrigger, pad.bLeftTrigger);
                }

                if (x != 0 || y != 0 || scroll != 0 || rightTrigger >= Pressed || leftTrigger >= Pressed)
                {
                    if (Environment.TickCount64 - _sentAt > 500 && !_left && !_right) { Starts?.Invoke(); Thread.Sleep(20); }
                    _sentAt = Environment.TickCount64;
                }
                if (x != 0 || y != 0)
                {
                    var speed = GetSystemMetrics(1 /* CYSCREEN */) * 1.3; // pixels a second with the stick pushed all the way
                    restX += x * speed * seconds;
                    restY -= y * speed * seconds;
                    int dx = (int)restX, dy = (int)restY;
                    restX -= dx; restY -= dy;
                    if (dx != 0 || dy != 0) { Move(dx, dy); _moves++; }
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

    private int _moves;
    private bool _told = true;
    private void Tell()
    {
        if (_told) return;
        _told = true;
        if (RealPad.InXboxMode) Log.Info($"[cursor] moved the mouse {_moves} times; the controller came through: {PadSources.TakeSeen()}");
        _moves = 0;
    }

    /// <summary>No button stays pressed when the cursor stops.</summary>
    private void Let()
    {
        if (_left) { _left = false; Send(0x0004); }
        if (_right) { _right = false; Send(0x0010); }
    }

    /// <summary>
    /// To an exact place, so Windows' pointer acceleration does not change the speed. In a game as a movement, like a real
    /// mouse: games that read the mouse directly do not understand places.
    /// </summary>
    private void Move(int dx, int dy)
    {
        if (InGame?.Invoke() == true) { Send(0x0001 /* MOVE */, dx, dy); return; }
        if (!GetCursorPos(out var at)) return;
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width < 2 || height < 2) return;
        var x = Math.Clamp(at.X + dx, left, left + width - 1) - left;
        var y = Math.Clamp(at.Y + dy, top, top + height - 1) - top;
        Send(0x0001 | 0x8000 | 0x4000 /* MOVE, ABSOLUTE, VIRTUALDESK */, (int)(((long)x * 65536 + width - 1) / width), (int)(((long)y * 65536 + height - 1) / height));
    }

    private static void Send(uint flags, int x = 0, int y = 0, int data = 0)
    {
        var input = new[] { new INPUT { type = 0 /* MOUSE */, dx = x, dy = y, mouseData = data, dwFlags = flags } };
        SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        _on = false;
        _running = false;
        _wake.Set();
        _thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; private readonly uint _align; public int dx, dy, mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
