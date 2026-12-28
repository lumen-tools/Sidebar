using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Windows' questions on the way into and out of Xbox mode ("Restart for better performance") are ordinary windows of the
/// Game Bar. Windows' window manager (dwm) steers them with every controller it has open, also with a real one it opened
/// before that was hidden: beside the virtual one every press makes two steps. It cannot be taken from dwm, that ends it.
/// So while such a question is in front and dwm has the real controller, the virtual one is silent.
/// </summary>
internal static class GameBarQuestion
{
    private static IntPtr _known, _asked;
    private static bool _isOne;
    private static long _askedAt;
    private static volatile bool _answers, _asking;

    /// <summary>The question that is in front (zero: none). The Game Bar itself lies in a band of its own above all windows.</summary>
    public static IntPtr InFront
    {
        get
        {
            var front = Native.GetForegroundWindow();
            if (front == IntPtr.Zero || !Native.IsAppFrame(front)) return _known = IntPtr.Zero;
            if (front == _known) return _isOne ? front : IntPtr.Zero;
            var name = Path.GetFileName(Native.GetProcessPath(Native.PidOf(front)) ?? "");
            if (name.Length == 0 || name.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero; // still empty
            _isOne = name.Equals("GameBar.exe", StringComparison.OrdinalIgnoreCase) && GetWindowBand(front, out var band) && band == 1 /* desktop */;
            _known = front;
            return _isOne ? front : IntPtr.Zero;
        }
    }

    /// <summary>A question is in front, and the real controllers steer it by themselves. Asked all the time, by one thread.</summary>
    public static bool RealAnswers(Func<List<string>> paths)
    {
        var question = InFront;
        if (question == IntPtr.Zero) { _asked = IntPtr.Zero; _answers = false; return false; }
        var now = Environment.TickCount64;
        if (_asking || question == _asked && now - _askedAt < 1000) return _answers && question == _asked;
        var first = question != _asked;
        if (first) _answers = false;
        (_asked, _askedAt, _asking) = (question, now, true);
        Task.Run(() =>
        {
            try
            {
                var has = ManagerHas(paths());
                if (first || has != _answers) Log.Info($"[controller] Windows' question is in front: {(has ? "its window manager has the real controller, the virtual one is silent" : "only the virtual controller answers it")}");
                _answers = has;
            }
            catch (Exception ex) { _answers = false; Log.Once("question", "[controller] Windows' question: " + ex.Message); }
            finally { _asking = false; }
        });
        return !first && _answers;
    }

    /// <summary>The window manager has every one of these controllers open. It is only looked at.</summary>
    internal static bool ManagerHas(List<string> paths)
    {
        if (paths.Count == 0) return false;
        var pids = Process.GetProcessesByName("dwm").Select(p => { using (p) return (uint)p.Id; }).ToList();
        Process.EnterDebugMode(); // it runs as a user of its own
        try { return paths.All(path => Handles.At([path], pids, close: false).Any(who => who.Equals("dwm.exe", StringComparison.OrdinalIgnoreCase))); }
        finally { Process.LeaveDebugMode(); }
    }

    [DllImport("user32.dll")] private static extern bool GetWindowBand(IntPtr hwnd, out uint band);
}
