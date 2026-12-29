using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// A program Sidebar starts unseen can still take the focus while it starts: HWiNFO does so about three seconds after
/// its start, when it makes its windows, and WinGlass did when it showed its picture. Programs that take the controller
/// only while they are in front (EmulationStation) then stop reacting until they are clicked. The focus goes straight
/// back to the window that had it before.
/// While the panel is out it does this itself (PanelWindow), so Sidebar's own windows are left alone here.
/// </summary>
internal static class FocusKeeper
{
    public static void Watch(Process helper, string what, TimeSpan within, Action? taken = null)
    {
        try
        {
            var helperPid = (uint)helper.Id;
            var until = DateTime.UtcNow + within;
            var before = IntPtr.Zero; // the last window in front that is not the helper's
            var seen = IntPtr.Zero;
            var tries = 0;
            var logged = false;
            while (DateTime.UtcNow < until && !helper.HasExited)
            {
                var front = Native.GetForegroundWindow();
                if (front != IntPtr.Zero && Native.PidOf(front) != helperPid)
                {
                    if (front != seen) { seen = front; if (!Native.IsShellSurface(front)) before = front; }
                    tries = 0;
                }
                else if (front != IntPtr.Zero && before != IntPtr.Zero && Native.IsWindow(before)
                         && Native.PidOf(before) != (uint)Environment.ProcessId && tries < 20)
                {
                    tries++;
                    taken?.Invoke();
                    var back = GiveBack(before, front);
                    if (back && !logged) { logged = true; Log.Info($"[{what}] had taken the focus: given back to {NameOf(before)}"); }
                    if (!back && tries == 20) Log.Info($"[{what}] has the focus, Windows did not give it back to {NameOf(before)}");
                }
                Thread.Sleep(15);
            }
        }
        catch (Exception ex) { Log.Error($"[{what}] the focus could not be watched", ex); }
    }

    private static bool GiveBack(IntPtr window, IntPtr front)
    {
        // It was in front a moment ago, so it was not minimized: a full screen game that minimized itself comes back.
        if (Native.IsIconic(window)) Native.ShowWindowAsync(window, 9 /* SW_RESTORE */);
        Native.SetForegroundWindow(window);
        if (Native.GetForegroundWindow() == window) return true;
        var own = Native.GetCurrentThreadId();
        var other = Native.GetWindowThreadProcessId(front, out _);
        if (other == 0 || !Native.AttachThreadInput(own, other, true)) return false;
        try { Native.SetForegroundWindow(window); }
        finally { Native.AttachThreadInput(own, other, false); }
        return Native.GetForegroundWindow() == window;
    }

    private static string NameOf(IntPtr window) =>
        Path.GetFileName(Native.GetProcessPath(Native.PidOf(window)) ?? "") is { Length: > 0 } name ? name : "the window before";
}
