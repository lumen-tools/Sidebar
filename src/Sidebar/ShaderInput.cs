using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Sidebar;

/// <summary>What the shader needs to know about windows and screens.</summary>
internal static class ShaderInput
{
    public static string Title(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>The name of the screen a window is on (\\.\DISPLAYn).</summary>
    public static string DisplayOf(IntPtr window)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfoW(MonitorFromWindow(window, 2 /* MONITOR_DEFAULTTONEAREST */), ref info) ? info.szDevice ?? "" : "";
    }

    public static double DpiScale => GetDpiForSystem() / 96.0;

    public static ShaderInputs Inputs() => new(d => FrameGen.Presenter.Displays().Any(x => x.Device == d), DpiScale);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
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
