using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Sidebar;

/// <summary>What WinGlass's Input menu offers: the open windows and the capture devices.</summary>
internal static class ShaderInput
{
    public sealed record Device(string Name, List<string[]> Formats);

    /// <summary>The windows WinGlass lists (visible, in Alt+Tab, with a title), without Sidebar's own.</summary>
    public static List<(IntPtr Window, string Title)> Windows()
    {
        var list = new List<(IntPtr, string)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero || ((long)Native.GetWindowLongPtr(hwnd, -20) & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
            if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == Environment.ProcessId) return true;
            var title = Title(hwnd);
            if (title.Length > 0) list.Add((hwnd, title));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string Title(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>The window with this title, or one whose title begins with it, as WinGlass looks for it.</summary>
    public static IntPtr Find(string title)
    {
        if (string.IsNullOrEmpty(title)) return IntPtr.Zero;
        var all = Windows();
        var at = all.FindIndex(w => w.Title == title);
        if (at < 0) at = all.FindIndex(w => w.Title.StartsWith(title, StringComparison.Ordinal));
        return at < 0 ? IntPtr.Zero : all[at].Window;
    }

    /// <summary>The name of the screen a window is on (\\.\DISPLAYn).</summary>
    public static string DisplayOf(IntPtr window)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfoW(MonitorFromWindow(window, 2 /* MONITOR_DEFAULTTONEAREST */), ref info) ? info.szDevice ?? "" : "";
    }

    public static double DpiScale => GetDpiForSystem() / 96.0;

    public static ShaderInputs For(GameInfo? game)
    {
        var title = game is null ? "" : Title(game.Window);
        return new ShaderInputs(t => title.Length > 0 && (title == t || title.StartsWith(t, StringComparison.Ordinal)), t => Find(t) != IntPtr.Zero,
            d => FrameGen.Presenter.Displays().Any(x => x.Device == d), DpiScale);
    }

    /// <summary>The capture devices with their formats, asked from Sidebar's WinGlass (takes a moment).</summary>
    public static List<Device> Devices()
    {
        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "engines", "shader", "WinGlass.exe");
            var dir = Path.Combine(AppPaths.DataDir, "shader");
            if (!File.Exists(exe)) return [];
            Directory.CreateDirectory(dir);
            var result = Path.Combine(dir, "devices.json");
            if (File.Exists(result)) File.Delete(result);
            using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "-embedded", dir, "-devices", result } });
            ChildProcesses.Add(process, "WinGlass");
            if (process is null) return [];
            if (!process.WaitForExit(20_000)) { process.Kill(); return []; }
            return !File.Exists(result) ? [] : JsonSerializer.Deserialize<List<Device>>(File.ReadAllText(result), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (Exception ex) { Log.Error("[shader] the capture devices could not be read", ex); return []; }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}

/// <summary>
/// "Personal Favorites" of the shader library, as in WinGlass ("Add Favorite", "Remove Favorite"). The first time they
/// are those of the desktop WinGlass on this PC; after that the list is Sidebar's own.
/// </summary>
internal static class ShaderFavorites
{
    private static string ListFile => Path.Combine(AppPaths.DataDir, "shaders", "favorites.json");
    private static List<string>? _list;

    public static List<string> All()
    {
        if (_list is not null) return _list;
        try
        {
            if (File.Exists(ListFile)) return _list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ListFile)) ?? [];
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WinGlass\Personal");
            var all = ShaderEngine.Presets.Select(p => p.Category + "/" + p.Name).ToList();
            _list = k is null ? [] : k.GetValueNames().Select(n => k.GetValue(n) as string ?? "").Where(v => v.Contains(':'))
                .Select(v => v[..v.IndexOf(':')] + "/" + v[(v.IndexOf(':') + 1)..].TrimEnd('\0'))
                .Select(v => all.FirstOrDefault(p => p.Equals(v, StringComparison.OrdinalIgnoreCase))).OfType<string>().Distinct().ToList();
        }
        catch (Exception ex) { Log.Error("[shader] the favorites could not be read", ex); }
        return _list ??= [];
    }

    public static void Set(string id, bool on)
    {
        var list = All().Where(x => x != id).ToList();
        if (on && ShaderEngine.Presets.Any(p => p.Category + "/" + p.Name == id)) list.Add(id);
        _list = list;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ListFile)!);
            File.WriteAllText(ListFile, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) { Log.Error("[shader] the favorites could not be saved", ex); }
    }
}
