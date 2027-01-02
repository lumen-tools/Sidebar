using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Sidebar;

/// <summary>
/// The programs that already use the real controller. One that opened it before it was hidden keeps it, whatever it is: a
/// launcher, a home app of Xbox mode, a game. A virtual controller beside it would count every press twice there. Told by
/// what a program has loaded (Windows' controller libraries), not by a list of names.
/// </summary>
internal static class PadUsers
{
    private static readonly string[] Libraries = ["xinput", "gameinput", "windows.gaming.input"];

    /// <summary>Programs with a window that use a controller, as (process, start) pairs. Windows' own surfaces and Sidebar do not count.</summary>
    public static List<(uint Pid, DateTime Started, string Name)> Find()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        var pids = new HashSet<uint>();
        EnumWindows((hwnd, _) => { if (IsProgramWindow(hwnd)) pids.Add(Native.PidOf(hwnd)); return true; }, IntPtr.Zero);
        var found = new List<(uint, DateTime, string)>();
        foreach (var pid in pids)
        {
            if (pid == 0 || pid == (uint)Environment.ProcessId) continue;
            try
            {
                var path = Native.GetProcessPath(pid);
                if (path is null || path.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase)
                    || path.Contains("\\Microsoft.XboxGamingOverlay_", StringComparison.OrdinalIgnoreCase)) continue;
                using var process = Process.GetProcessById((int)pid);
                if (Uses(pid) is true) found.Add((pid, process.StartTime.ToUniversalTime(), Path.GetFileName(path)));
            }
            catch { } // ended just now
        }
        // Steam reads controllers past Windows' libraries, and mostly without a window.
        if (SteamInput.Steam() is { } steam)
            using (steam)
                try { if (found.All(f => f.Item1 != (uint)steam.Id)) found.Add(((uint)steam.Id, steam.StartTime.ToUniversalTime(), "steam.exe")); } catch { }
        return found;
    }

    public static bool Runs(uint pid, DateTime started)
    {
        try { using var p = Process.GetProcessById((int)pid); return !p.HasExited && p.StartTime.ToUniversalTime() == started; }
        catch { return false; }
    }

    private sealed record Known(uint Pid, IntPtr Window);
    private static volatile Known? _byFront; // the last one found; asked from two threads

    /// <summary>
    /// A program that takes the controller for as long as its window is the one in front, whoever has the keyboard focus: SDL
    /// reads controllers past Windows and asks for the window in front only (WIN_UpdateFocus). Many launchers and emulators use
    /// it, EmulationStation among them. Told by SDL's own windows, not by names: the one to be seen, or the unseen one with
    /// which SDL waits for controllers (also in programs that have SDL built in). The program itself is not touched.
    /// </summary>
    public static bool GoesByFront(IntPtr window)
    {
        var pid = Native.PidOf(window);
        if (pid == 0) return false;
        if (_byFront is { } known && known.Pid == pid && known.Window == window) return true;
        var yes = Native.ClassOf(window) == "SDL_app";
        for (var h = IntPtr.Zero; !yes && (h = FindWindowExW(new IntPtr(-3) /* HWND_MESSAGE */, h, "SDL_HIDAPI_DEVICE_DETECTION", null)) != IntPtr.Zero;)
            yes = Native.PidOf(h) == pid;
        if (yes) { _byFront = new(pid, window); Log.Once("by-front-" + pid, "[controller] the program in front takes the controller for as long as it is there (SDL): in Xbox mode the panel takes the front from it"); }
        return yes;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? name, string? title);
    /// <summary>A window one works in. The makers' tools of handhelds wait in the background with none, or a hidden one.</summary>
    private static bool IsProgramWindow(IntPtr window)
    {
        if (!IsWindowVisible(window) || (Native.GetWindowLongPtr(window, Native.GWL_EXSTYLE).ToInt64() & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0) return false;
        if (DwmGetWindowAttribute(window, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0) return false;
        return Native.IsIconic(window) || Native.GetWindowRect(window, out var r) && r.Right - r.Left >= 640 && r.Bottom - r.Top >= 360;
    }

    private static bool? Uses(uint pid)
    {
        var process = OpenProcess(0x0410 /* query, read */, false, pid);
        if (process == IntPtr.Zero) return null; // a protected game does not tell
        try
        {
            var modules = new IntPtr[1024];
            if (!K32EnumProcessModulesEx(process, modules, modules.Length * IntPtr.Size, out var needed, 3 /* 32 and 64 bit */)) return null;
            var name = new StringBuilder(260);
            for (var i = 0; i < Math.Min(modules.Length, needed / IntPtr.Size); i++)
            {
                name.Clear();
                if (K32GetModuleBaseNameW(process, modules[i], name, 260) == 0) continue;
                var dll = name.ToString();
                if (Libraries.Any(l => dll.StartsWith(l, StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }
        finally { CloseHandle(process); }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool K32EnumProcessModulesEx(IntPtr process, [Out] IntPtr[] modules, int size, out int needed, uint filter);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint K32GetModuleBaseNameW(IntPtr process, IntPtr module, StringBuilder name, uint size);
}
