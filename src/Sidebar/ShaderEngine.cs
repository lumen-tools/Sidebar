using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Sidebar;

/// <summary>One adjustable parameter of a shader preset, as WinGlass knows it.</summary>
public sealed record ShaderParam(string Name, string Description, double Min, double Max, double Default, double Step, int[] Passes);

/// <summary>
/// RetroArch shaders over the game: Sidebar's own instance of WinGlass, started with -embedded. In that mode it
/// has its own registry key and default profile and no taskbar button; only the shaded picture is visible.
/// For each game and preset Sidebar writes a profile (preset, pixel size, bilinear filter, parameters) that captures
/// the game window and starts WinGlass with it. Parameters, pixel size and filter change live,
/// as in Decky Glass.
/// Scope "global" captures the whole primary screen instead (Windows included, with or without a game), as WinGlass
/// does on the desktop. Sidebar's panel never goes through the shader: while the screen is shaded it is excluded from
/// screen capture (DesktopShadingChanged) and kept above WinGlass, so it stays sharp on top.
/// </summary>
internal sealed class ShaderEngine : IEngine, IDisposable, IDesktopCounterpart
{
    private sealed record PresetInfo(string Category, string Name, int[] Passes, Dictionary<string, double> Overrides);

    private sealed record Catalog(List<PresetInfo> Presets, List<(string Name, string Desc, double Min, double Max, double Def, double Step)[]> Shaders);

    private static readonly Lazy<Catalog> Data = new(LoadCatalog);

    /// <summary>All presets WinGlass ships (written by the build from WinGlass's sources).</summary>
    public static IReadOnlyList<(string Category, string Name)> Presets => Data.Value.Presets.Select(p => (p.Category, p.Name)).ToList();

    private static Catalog LoadCatalog()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "engines", "shader", "presets.json");
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var shaders = doc.RootElement.GetProperty("shaders").EnumerateArray().Select(s => s.EnumerateArray().Select(p =>
                (p[0].GetString() ?? "", p[1].GetString() ?? "", p[2].GetDouble(), p[3].GetDouble(), p[4].GetDouble(), p[5].GetDouble())).ToArray()).ToList();
            var presets = doc.RootElement.GetProperty("presets").EnumerateArray().Select(e => new PresetInfo(
                    e.GetProperty("category").GetString() ?? "",
                    e.GetProperty("name").GetString() ?? "",
                    e.GetProperty("passes").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                    e.GetProperty("overrides").EnumerateObject().ToDictionary(o => o.Name, o => o.Value.GetDouble())))
                .Where(p => p.Category != "" && p.Name != "").ToList();
            return new Catalog(presets, shaders);
        }
        catch (Exception ex)
        {
            Log.Error("shader preset list could not be read", ex);
            return new Catalog([new PresetInfo("crt-vibe", "notexture-any-game", [], [])], []);
        }
    }

    private static PresetInfo Resolve(string id)
    {
        if (ShaderImports.Is(id)) return new PresetInfo(ShaderImports.Category, ShaderImports.PathOf(id), [], []);
        var slash = id.LastIndexOf('/');
        var list = Data.Value.Presets;
        if (slash > 0)
        {
            var (cat, name) = (id[..slash], id[(slash + 1)..]);
            var found = list.FirstOrDefault(p => p.Category == cat && p.Name == name);
            if (found is not null) return found;
        }
        return list.FirstOrDefault(p => p.Category == "crt-vibe" && p.Name == "notexture-any-game") ?? list[0];
    }

    /// <summary>The adjustable parameters of a preset with its own defaults, in pass order, each name once.</summary>
    public static List<ShaderParam> Parameters(string presetId)
    {
        if (ShaderImports.Is(presetId)) return ShaderImports.Params(ShaderImports.PathOf(presetId));
        var preset = Resolve(presetId);
        var result = new List<ShaderParam>();
        var byName = new Dictionary<string, int>();
        for (var pass = 0; pass < preset.Passes.Length; pass++)
        {
            var index = preset.Passes[pass];
            if (index < 0 || index >= Data.Value.Shaders.Count) continue;
            foreach (var p in Data.Value.Shaders[index])
            {
                if (byName.TryGetValue(p.Name, out var at))
                {
                    var known = result[at];
                    if (!known.Passes.Contains(pass)) result[at] = known with { Passes = [.. known.Passes, pass] };
                    continue;
                }
                var def = preset.Overrides.TryGetValue(p.Name, out var o) ? o : p.Def;
                byName[p.Name] = result.Count;
                result.Add(new ShaderParam(p.Name, p.Desc.Length > 0 ? p.Desc : p.Name, p.Min, p.Max, def, p.Step, [pass]));
            }
        }
        return result;
    }

    /// <summary>WinGlass's "Advanced" options, in its own registry key (only Sidebar's copy reads it).</summary>
    private static void WritePresentation(PanelSettings s)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\lumen-tools\Sidebar\Shader");
            k.SetValue("Use Flip Mode", s.ShaderFlipMode || s.ShaderHdr ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("Allow Tearing", s.ShaderTearing ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("Max Capture Rate", s.ShaderMaxCaptureRate ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("Use HDR", s.ShaderHdr ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            k.DeleteValue("Remember FPS", false); // the profile's FrameSkip decides
            k.SetValue("Keep Awake", s.ShaderKeepAwake ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("Global Hotkeys", s.ShaderHotkeys ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            // Full screen and WinGlass's menu are Sidebar's: these two keys would take the picture off the game.
            foreach (var (name, key) in new[] { ("Screenshot Key", s.ShaderKeyScreenshot), ("Active Key", s.ShaderKeyActive), ("Cursor Key", s.ShaderKeyCursor),
                                                ("Pause Key", s.ShaderKeyPause), ("Fullscreen Key", 0), ("Menu Key", 0) })
                k.SetValue(name, key, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Error("[shader] presentation options could not be written", ex); }
    }

    /// <summary>Set by hand: 1 is the input's own resolution.</summary>
    public static double PixelSize(PanelSettings s) =>
        double.TryParse(s.ShaderPixelSize, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) ? Math.Clamp(px, 1, 20) : 1;

    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "engines", "shader", "WinGlass.exe");
    private readonly string _dataDir = Path.Combine(AppPaths.DataDir, "shader");
    private Process? _process;
    private string? _runningFor;    // window handle + preset the running instance was started for
    private List<string> _sentLook = []; // everything of the loaded profile that is changed live, but the parameters
    private Dictionary<string, double> _sentParams = [];

    public string Name => "shader";
    public bool Active => _process is { HasExited: false };
    public string[] DesktopNames { get; } = [DesktopCloser.WinGlass];

    /// <summary>True while the whole screen is shaded (scope "global"), false when that stops. Raised on the engine thread.</summary>
    public static event Action<bool>? DesktopShadingChanged;
    private bool _shadingDesktop;

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var global = settings.ShaderScope == "global";
        // The input, as in WinGlass: the desktop, the game's window, another window or a capture device.
        var window = settings.ShaderScope switch { "game" => game?.Window ?? IntPtr.Zero, "window" => settings.Shader ? ChosenWindow(settings.ShaderWindowTitle) : IntPtr.Zero, _ => IntPtr.Zero };
        var device = settings.ShaderScope == "device";
        var want = settings.Shader && (global || (device ? settings.ShaderDevice.Length > 0 && settings.ShaderDeviceFormat.Length > 0 : window != IntPtr.Zero && Native.IsWindow(window)));
        // WinGlass reads its presentation options only when it starts: a change restarts it.
        var presentation = $"{settings.ShaderFlipMode}|{settings.ShaderTearing}|{settings.ShaderMaxCaptureRate}|{settings.ShaderHdr}|{settings.ShaderKeepAwake}|{settings.ShaderHotkeys}|{settings.ShaderKeyScreenshot}|{settings.ShaderKeyActive}|{settings.ShaderKeyCursor}|{settings.ShaderKeyPause}|{ShaderProfile.Clone(settings)}|{settings.ShaderOutput}";
        if (want && ShaderImports.Is(settings.ShaderPreset))
        {
            // A shader of the user's own: compiled again when it was imported again; not started when it does not work.
            var file = ShaderImports.PathOf(settings.ShaderPreset);
            if (ShaderImports.Ensure(file) is { } problem)
            {
                Log.Once("shader-import", $"[shader] {file}: {problem}");
                want = false;
            }
            else { Log.Clear("shader-import"); presentation += "|" + ShaderImports.Compiled(file); }
        }
        var input = global ? "desktop|" + DisplayFor(settings) : device ? $"device|{settings.ShaderDevice}|{settings.ShaderDeviceFormat}" : window.ToString();
        var key = !want ? null : $"{input}|{settings.ShaderPreset}|{presentation}";
        var target = global || device ? null : game is not null && game.Window == window ? game : new GameInfo("window", settings.ShaderWindowTitle, "", window);
        if (key == _runningFor && key is not null && _process is { HasExited: false })
        {
            Update(target, settings);
            return;
        }
        if (key == _runningFor && key is null) return;

        Stop();
        if (!want) return;
        if (!File.Exists(_exe))
        {
            Log.Error($"shader engine missing: {_exe}");
            return;
        }

        try
        {
            var profile = WriteProfile(target, settings, out var screen);
            if (profile is null) return;
            var look = Look(settings);
            var focus = target?.Window ?? Native.GetForegroundWindow();
            DesktopCloser.Close(DesktopCloser.WinGlass);
            _process = Process.Start(new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_exe)!,
                ArgumentList = { "-embedded", _dataDir, "-monitor", screen, "-fullscreen", profile },
            });
            ChildProcesses.Add(_process, "WinGlass");
            _runningFor = key;
            _sentLook = look;
            _sentParams = new Dictionary<string, double>(settings.ShaderParams);
            Log.Info($"[shader] {Describe(target)}: {settings.ShaderPreset}, {string.Join(", ", look)}, {settings.ShaderParams.Count} changed parameters");
            if (global) SetDesktopShading(true);

            // WinGlass shows its window when it starts: give the focus back (to the game, or to what had it before),
            // and put the panel back above WinGlass's window.
            var process = _process;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(1500);
                if (focus != IntPtr.Zero) Native.SetForegroundWindow(focus);
                if (global && process == _process) DesktopShadingChanged?.Invoke(true);
                // Some games minimize themselves when WinGlass's window takes the focus for a moment; the shader then
                // shows the last picture, frozen. Such a game is brought back for the first seconds.
                for (var i = 0; i < 12 && focus != IntPtr.Zero && process == _process; i++)
                {
                    if (IsIconic(focus))
                    {
                        ShowWindow(focus, 9 /* SW_RESTORE */);
                        Native.SetForegroundWindow(focus);
                        Log.Info("[shader] the game minimized itself when the shader started; brought back");
                    }
                    Thread.Sleep(500);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Error("shader engine could not start", ex);
        }
    }

    /// <summary>Same game and preset: parameters, pixel size and filter go to WinGlass live.</summary>
    private void Update(GameInfo? game, PanelSettings settings)
    {
        if (WriteProfile(game, settings, out _) is null) return;
        // Changed live, as in WinGlass's own menu. (Loading the whole profile again could end WinGlass.)
        var look = Look(settings);
        var lines = look.Except(_sentLook).ToList();
        // A changed ratio, scale or crop belong together: WinGlass's menu changes one with the other.
        if (lines.Any(l => l.StartsWith("aspect ") || l.StartsWith("scale "))) lines = look.Where(l => lines.Contains(l) || l.StartsWith("aspect ") || l.StartsWith("scale ")).ToList();
        if (lines.Count > 0) Log.Info($"[shader] {Describe(game)}: {string.Join(", ", lines)}");
        _sentLook = look;
        var parameters = Parameters(settings.ShaderPreset).ToDictionary(p => p.Name);
        // First what is no longer set, then the new values: a pass's own value ("#2-NAME") can give way to one for all.
        foreach (var name in _sentParams.Keys.Where(n => !settings.ShaderParams.ContainsKey(n)))
            if (parameters.TryGetValue(ShaderProfile.ParamName(name), out var p)) lines.Add($"param {name} {p.Default.ToString(CultureInfo.InvariantCulture)}");
        foreach (var (name, value) in settings.ShaderParams)
            if (!_sentParams.TryGetValue(name, out var old) || old != value) lines.Add($"param {name} {value.ToString(CultureInfo.InvariantCulture)}");
        if (lines.Count == 0) return;
        Send(string.Join("\n", lines));
        _sentParams = new Dictionary<string, double>(settings.ShaderParams);
    }

    /// <summary>The settings as Sidebar's WinGlass gets them: bilinear (on by default) only matters when the picture is scaled down.</summary>
    private static PanelSettings ForEngine(PanelSettings settings)
    {
        var s = settings.Clone();
        s.ShaderPixelSize = PixelSize(settings).ToString("0.###", CultureInfo.InvariantCulture);
        s.ShaderBilinear = settings.ShaderBilinear && PixelSize(settings) * (settings.ShaderDpi ? ShaderInput.DpiScale : 1) > 1.01;
        // Clone of a screen on itself would show the picture in the picture without end: then it is Glass.
        if (s.ShaderScope == "global" && ShaderProfile.Clone(s) && OutputFor(settings, DisplayFor(settings)) == DisplayFor(settings)) s.ShaderMode = "glass";
        return s;
    }

    /// <summary>What is changed live, as commands for WinGlass's embedded mode, in the order its menu needs.</summary>
    private static List<string> Look(PanelSettings settings)
    {
        var s = ForEngine(settings);
        string Bit(bool v) => v ? "1" : "0";
        return
        [
            "dpi " + Bit(s.ShaderDpi), "pixelsize " + s.ShaderPixelSize, "bilinear " + Bit(s.ShaderBilinear), "fps " + s.ShaderFps,
            "vertical " + Bit(s.ShaderVertical), "aspect " + s.ShaderAspect, "scale " + ShaderProfile.Scale(s),
            "fliph " + Bit(s.ShaderFlipH), "flipv " + Bit(s.ShaderFlipV), "cursor " + Bit(s.ShaderCursor),
            "crop " + (s.ShaderScope == "global" ? "0 0 0 0" : s.ShaderCrop), "area " + s.ShaderArea,
        ];
    }

    /// <summary>The screen the picture is shown on: the chosen one, otherwise the input's. Glass on the desktop lies over its own screen.</summary>
    private static string OutputFor(PanelSettings s, string input) =>
        s.ShaderOutput.Length > 0 && !(s.ShaderScope == "global" && !ShaderProfile.Clone(s)) && FrameGen.Presenter.Displays().Any(d => d.Device == s.ShaderOutput) ? s.ShaderOutput : input;

    /// <summary>
    /// The input as WinGlass's profiles name it, for "Save profile as..." too; null if there is none now. window: the game's
    /// or the chosen one.
    /// </summary>
    public static List<(string Key, string Value)>? Source(PanelSettings s, IntPtr window)
    {
        if (s.ShaderScope == "device") return s.ShaderDevice.Length == 0 ? null : [("CaptureDevice", s.ShaderDevice), ("CaptureFormat", s.ShaderDeviceFormat)];
        if (s.ShaderScope == "global") return DisplayFor(s) is { Length: > 0 } display ? [("CaptureDesktop", display)] : null;
        var title = window != IntPtr.Zero ? ShaderInput.Title(window) : s.ShaderScope == "window" ? s.ShaderWindowTitle : "";
        return title.Length == 0 ? null : [("CaptureWindow", title)];
    }

    /// <summary>Writes the profile Sidebar's WinGlass starts with; screen: the one to show the picture on.</summary>
    private string? WriteProfile(GameInfo? game, PanelSettings settings, out string screen)
    {
        screen = "";
        var source = Source(settings, game?.Window ?? IntPtr.Zero);
        if (source is null)
        {
            Log.Error($"[shader] {Describe(game)}: nothing to capture (no window title, screen or device)");
            return null;
        }
        screen = OutputFor(settings, game is not null ? ShaderInput.DisplayOf(game.Window) : DisplayFor(settings));
        Directory.CreateDirectory(_dataDir);
        var profile = Path.Combine(_dataDir, "sidebar.sgp");
        var s = ForEngine(settings);
        if (!ShaderImports.Is(s.ShaderPreset)) { var p = Resolve(s.ShaderPreset); s.ShaderPreset = p.Category + "/" + p.Name; }
        WritePresentation(settings);
        File.WriteAllText(profile, ShaderProfile.Write(s, source, Parameters(settings.ShaderPreset), engine: true), new UTF8Encoding(false));
        return profile;
    }

    /// <summary>Sends a command to the running WinGlass (its embedded mode reads WM_COPYDATA).</summary>
    private void Send(string text)
    {
        if (_process is not { HasExited: false }) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        var pid = (uint)_process.Id;
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            var data = new COPYDATASTRUCT { dwData = new IntPtr(0x53424152), cbData = bytes.Length, lpData = buffer };
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var owner);
                if (owner == pid) SendMessageTimeoutW(hwnd, 0x004A /* WM_COPYDATA */, IntPtr.Zero, ref data, 0x2 /* ABORTIFHUNG */, 1000, out _);
                return true;
            }, IntPtr.Zero);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void Stop()
    {
        if (_shadingDesktop) SetDesktopShading(false);
        if (_runningFor is not null) Log.Info("[shader] off");
        _runningFor = null;
        _sentLook = [];
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                _process.CloseMainWindow();
                if (!_process.WaitForExit(1500)) _process.Kill();
            }
        }
        catch { }
        _process = null;
    }

    private void SetDesktopShading(bool on)
    {
        _shadingDesktop = on;
        DesktopShadingChanged?.Invoke(on);
    }

    private static string Describe(GameInfo? game) => game?.Exe ?? "screen or device";

    private (string Title, IntPtr Window) _chosen;

    /// <summary>The window chosen as input; it stays the input when its title changes meanwhile.</summary>
    private IntPtr ChosenWindow(string title)
    {
        if (_chosen.Title != title || !Native.IsWindow(_chosen.Window)) _chosen = (title, ShaderInput.Find(title));
        return _chosen.Window;
    }

    /// <summary>"Take Snapshot...": the shaded picture as a PNG, without the panel. False if the shader is off.</summary>
    public bool Snapshot(string file)
    {
        if (!Active) return false;
        Send("snapshot " + file);
        return true;
    }

    /// <summary>The screen of the input Desktop: the chosen one while it is there, otherwise the primary one.</summary>
    private static string DisplayFor(PanelSettings s) =>
        s.ShaderDisplay.Length > 0 && FrameGen.Presenter.Displays().Any(d => d.Device == s.ShaderDisplay) ? s.ShaderDisplay : PrimaryDisplay();

    /// <summary>The device name of the primary screen (\\.\DISPLAYn), as WinGlass lists its displays.</summary>
    private static string PrimaryDisplay()
    {
        var monitor = MonitorFromPoint(new POINT(), 1 /* MONITOR_DEFAULTTOPRIMARY */);
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfoW(monitor, ref info) ? info.szDevice ?? "" : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFOEX info);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT data, uint flags, uint timeout, out IntPtr result);

    public void Dispose() => Stop();

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
}
