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
    /// <summary>The Game Bar or the task view has opened (true), or neither is open any more.</summary>
    public event Action<bool>? Changed;
    private bool _told, _taskView;
    private IntPtr _front;
    /// <summary>The setting: twice does something.</summary>
    public static volatile bool Enabled;
    public static bool Open { get; private set; }
    /// <summary>The task view is in front.</summary>
    public static bool TaskViewOpen { get; private set; }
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
            try { LookInFront(); Look(); if (_taskView) KeepFocus(); }
            catch (Exception ex) { Log.Once("game-bar", "[controller] Game Bar: " + ex.Message); }
            Thread.Sleep(10); // pressed twice very fast, it is to be seen for only 30 ms
        }
    }

    /// <summary>The task view: Windows+Tab, Alt+Tab, a swipe, in Xbox mode also the Xbox button held. It is a window in front as any other.</summary>
    private void LookInFront()
    {
        var front = Native.GetForegroundWindow();
        if (front == _front) return;
        _front = front;
        var view = Native.IsTaskView(front, RealPad.InXboxMode);
        if (view == _taskView) return;
        TaskViewOpen = _taskView = view;
        (_inner, _without, _gave, _given) = (IntPtr.Zero, 0, 0, 0);
        if (view) Log.Info($"[controller] the task view is in front ({Path.GetFileName(Native.GetProcessPath(Native.PidOf(front)) ?? "")}, {Native.ClassOf(front)})");
        Tell();
    }

    // ---------- the task view keeps the controller ----------
    //
    // The view is steered through a window inside it, which must have the keyboard focus. It can lose it although the view stays
    // in front. Windows gives it back only sometimes, and else neither the view nor
    // the game gets anything from the controller or the arrow keys. Bringing the view to the front again does not help.

    /// <summary>For tests.</summary>
    internal static bool KeepsFocus { get; set; } = true;
    private IntPtr _inner; // the window inside the view that had the focus
    private long _without, _gave;
    private int _given;
    private const int WithoutMs = 150, AgainMs = 250, MostGiven = 20;

    private void KeepFocus()
    {
        var front = Native.GetForegroundWindow();
        if (!KeepsFocus || front == IntPtr.Zero || front != _front) return;
        var thread = Native.GetWindowThreadProcessId(front, out _);
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (thread == 0 || !GetGUIThreadInfo(0, ref info)) return;
        var now = Environment.TickCount64;
        if (IsInner(info.hwndFocus)) { _inner = info.hwndFocus; _without = 0; return; }
        if (_without == 0) { _without = now; return; } // it is only just opening, or closing
        if (now - _without < WithoutMs || now - _gave < AgainMs || _given >= MostGiven || IsHungAppWindow(front)) return;
        var inner = Native.IsWindow(_inner) && IsWindowVisible(_inner) && Native.PidOf(_inner) == Native.PidOf(front) ? _inner : InnerOf(front);
        if (inner == IntPtr.Zero) return;
        var own = Native.GetCurrentThreadId();
        var its = Native.GetWindowThreadProcessId(inner, out _);
        if (its == 0 || Native.GetForegroundWindow() != front || !Native.AttachThreadInput(own, its, true)) return;
        try { SetFocus(inner); }
        finally { Native.AttachThreadInput(own, its, false); }
        _gave = now;
        if (_given++ == 0) Log.Info($"[controller] the task view had lost the focus ({(info.hwndFocus == IntPtr.Zero ? "nobody had it" : Native.ClassOf(info.hwndFocus))}): given back, it can be steered again");
    }

    private static bool IsInner(IntPtr window) => window != IntPtr.Zero && Native.ClassOf(window).Contains("InputSite", StringComparison.Ordinal);

    private static IntPtr InnerOf(IntPtr view)
    {
        var found = IntPtr.Zero;
        EnumChildWindows(view, (h, _) => { if (!IsInner(h) || !IsWindowVisible(h)) return true; found = h; return false; }, IntPtr.Zero);
        return found;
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
        Open = TaskViewOpen = false;
        _windows = new();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    private delegate bool EnumProc(IntPtr hwnd, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] private struct GUITHREADINFO { public int cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public int left, top, right, bottom; }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
