using System.IO;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// The Xbox button pressed twice opens and closes the panel, if switched on in the settings. Once opens the Game Bar, twice
/// opens it and closes it again: Sidebar sees that from the Game Bar's window alone, whatever controller it is, on the
/// desktop as in Xbox mode. It also tells whether the Game Bar is open, for whom the controller is then.
/// </summary>
internal sealed class GameBarWatch : IDisposable
{
    /// <summary>The Game Bar was open for a moment only: the Xbox button was pressed twice.</summary>
    public event Action? Twice;
    /// <summary>The Game Bar, or in Xbox mode the task view, has opened (true), or neither is open any more.</summary>
    public event Action<bool>? Changed;
    private bool _told, _taskView;
    private IntPtr _front;
    /// <summary>The setting: twice does something.</summary>
    public static volatile bool Enabled;
    public static bool Open { get; private set; }
    /// <summary>Looked at this very moment, for what must not happen even a few milliseconds after it has opened.</summary>
    public static bool IsOpenNow => Open || _windows.Any(IsShown);
    /// <summary>The Game Bar or the task view is open: they are used with the controller.</summary>
    public static bool TakesController => Open || Native.ClassOf(Native.GetForegroundWindow()) == "XamlExplorerHostIslandWindow";

    // Measured: pressed twice with 60 to 400 ms between, it is to be seen for 110 to 500 ms.
    private const int LongestMs = 700;
    private static long _press, _pressBefore = long.MinValue / 2;

    /// <summary>The Xbox button as the driver tells it (not in Xbox mode). One press alone is never taken for two.</summary>
    public static void Pressed() { Interlocked.Exchange(ref _pressBefore, Interlocked.Exchange(ref _press, Environment.TickCount64)); }

    private readonly Thread _thread;
    private volatile bool _running = true;
    private static volatile List<IntPtr> _windows = new(); // never changed, only exchanged
    private uint _pid;
    private long _looked = long.MinValue / 2, _openedAt;

    public GameBarWatch()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.GameBarWatch" };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            try { LookInFront(); Look(); }
            catch (Exception ex) { Log.Once("game-bar", "[controller] Game Bar: " + ex.Message); }
            Thread.Sleep(10); // pressed twice very fast, it is to be seen for only 30 ms
        }
    }

    /// <summary>Xbox mode: the task view comes with the Xbox button held, or by a swipe. It is a window in front as any other.</summary>
    private void LookInFront()
    {
        var front = Native.GetForegroundWindow();
        if (front == _front) return;
        _front = front;
        var view = RealPad.InXboxMode && Native.IsTaskView(front);
        if (view == _taskView) return;
        _taskView = view;
        if (view) Log.Info($"[controller] Xbox mode: the task view is in front ({Path.GetFileName(Native.GetProcessPath(Native.PidOf(front)) ?? "")}, {Native.ClassOf(front)})");
        Tell();
    }

    private void Tell()
    {
        var any = Open || _taskView;
        if (any == _told) return;
        _told = any;
        try { Changed?.Invoke(any); } catch (Exception ex) { Log.Error("[controller] Game Bar", ex); }
    }

    private void Look()
    {
        var now = Environment.TickCount64;
        if (now - _looked >= (Open ? 1000 : 300)) { _looked = now; Find(); }
        var open = _windows.Any(IsShown);
        if (open == Open) return;
        Open = open;
        Tell();
        if (open) { _openedAt = now; return; }
        var ms = now - _openedAt;
        if (ms > LongestMs || !Enabled) return;
        // The driver has told of a press for this opening: then it must have told of two.
        var (last, before) = (Interlocked.Read(ref _press), Interlocked.Read(ref _pressBefore));
        if (_openedAt - last < 1000 && last - before > 1200) { Log.Info($"[controller] the Game Bar was open for {ms} ms only, after one press"); return; }
        Log.Info($"[controller] Xbox button twice (Game Bar open for {ms} ms)");
        Twice?.Invoke();
    }

    /// <summary>EnumWindows leaves the Game Bar out (it lies in a band of its own above the others), FindWindowEx has it.</summary>
    private void Find()
    {
        if (_pid != 0 && _windows.Count > 1 && _windows.All(Native.IsWindow)) return; // its window and the frame that shows it
        var found = new List<IntPtr>();
        foreach (var kind in new[] { "ApplicationFrameWindow", "Windows.UI.Core.CoreWindow" })
            for (IntPtr h = 0; (h = FindWindowExW(0, h, kind, null)) != 0 && found.Count < 50;)
            {
                var pid = Native.PidOf(h);
                if (pid != _pid && !string.Equals(Path.GetFileName(Native.GetProcessPath(pid) ?? ""), "GameBar.exe", StringComparison.OrdinalIgnoreCase)) continue;
                _pid = pid;
                found.Add(h);
            }
        if (found.Count == 0) _pid = 0;
        _windows = found;
    }

    private static bool IsShown(IntPtr h) => IsWindowVisible(h) && DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked == 0;

    public void Dispose()
    {
        _running = false;
        _thread.Join(500);
        Open = false;
        _windows = new();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
