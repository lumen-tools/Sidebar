using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// The performance overlay: Sidebar's own instance of LT MangoHud Windows, started with --embedded.
/// In that mode it has its own settings folder and registry key, no tray icon and no window of its own,
/// and it never touches a desktop installation of LT MangoHud Windows. Levels are set by posting the same
/// menu commands its tray menu uses.
/// </summary>
internal sealed class OverlayEngine : IEngine, IDisposable, IDesktopCounterpart
{
    private const string WindowClass = "SidebarOverlayEngine";
    private const uint WM_COMMAND = 0x0111, WM_APP_EXIT = 0x8000 + 2;
    private const int IdmLevel0 = 1000;
    private const int IdmScaleScreen = 1060, IdmScaleLinux = 1061; // LT MangoHud's overlay size
    private const int IdmModeGames = 1050, IdmModeAlways = 1051;
    private const int IdmFeedOff = 1120, IdmFeedOn = 1121; // embedded only: frame times for the RTSS overlay
    private const int IdmOnePct = 1104, IdmSmoothLs = 1105, IdmResetPct = 1106; // toggles and the 1% low reset
    private const string RegKey = @"Software\lumen-tools\Sidebar\Overlay"; // the embedded engine's own settings

    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "engines", "overlay", "LTMangoHudWindows.exe");
    private readonly string _dataDir = Path.Combine(AppPaths.DataDir, "overlay");
    private Process? _process;
    private int _level = -1;
    private string? _applied;

    public string Name => "overlay";
    public bool Active => _process is { HasExited: false };
    public string[] DesktopNames { get; } = [DesktopCloser.MangoHud, DesktopCloser.GeneratedFrames];

    /// <summary>The RTSS overlay shows the frames LT MangoHud counts (generated ones too): it runs unseen for that.</summary>
    public static bool FeedsRtss(PanelSettings settings) =>
        settings.OverlayOn && settings.OverlayEngine == "rtss" && settings.OverlayGeneratedFrames && settings.Overlay != "0";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        // With the RTSS overlays chosen, LT MangoHud stays hidden (RtssEngine shows the overlay instead).
        var level = !settings.OverlayOn || settings.Overlay == "off" || settings.OverlayEngine == "rtss" ? 0 : int.Parse(settings.Overlay);
        var feed = FeedsRtss(settings);
        var all = $"{level}|{settings.OverlaySize}|{settings.OverlayMode}|{settings.OverlayOnePct}{(feed ? "|frames for RTSS" : "")}";
        if (all == _applied && IsRunning()) return;

        // It always runs, unseen at level 0: it also tells Sidebar which programs are games (DetectedGames).
        if (!EnsureStarted()) return;
        var wnd = FindEngineWindow();
        if (wnd == IntPtr.Zero)
        {
            Log.Error("overlay engine window not found");
            return;
        }
        // Overlay size: like Linux (MangoHud's 24 px on every screen) or the same share of every screen.
        PostMessage(wnd, WM_COMMAND, new IntPtr(settings.OverlaySize == "screen" ? IdmScaleScreen : IdmScaleLinux), IntPtr.Zero);
        PostMessage(wnd, WM_COMMAND, new IntPtr(settings.OverlayMode == "always" ? IdmModeAlways : IdmModeGames), IntPtr.Zero);
        // Drawing on the CPU (smooth while Lossless Scaling keeps the GPU busy) is always on, there is no switch for it.
        // These two are toggles in LT MangoHud: send them only when its stored state differs.
        if (ReadFlag("OnePercentLow", false) != settings.OverlayOnePct) PostMessage(wnd, WM_COMMAND, new IntPtr(IdmOnePct), IntPtr.Zero);
        if (!ReadFlag("SmoothLosslessScaling", true)) PostMessage(wnd, WM_COMMAND, new IntPtr(IdmSmoothLs), IntPtr.Zero);
        PostMessage(wnd, WM_COMMAND, new IntPtr(IdmLevel0 + level), IntPtr.Zero);
        PostMessage(wnd, WM_COMMAND, new IntPtr(feed ? IdmFeedOn : IdmFeedOff), IntPtr.Zero);
        _level = level;
        _applied = all;
        Log.Info($"[overlay] {all}");
    }

    /// <summary>Starts the 1% low over, also the one the RTSS overlay shows for generated frames.</summary>
    public void ResetOnePercentLow()
    {
        var wnd = FindEngineWindow();
        if (wnd != IntPtr.Zero) PostMessage(wnd, WM_COMMAND, new IntPtr(IdmResetPct), IntPtr.Zero);
    }

    private static bool ReadFlag(string name, bool fallback)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegKey);
            return key?.GetValue(name) is int v ? v != 0 : fallback;
        }
        catch { return fallback; }
    }

    private bool IsRunning() => _process is { HasExited: false } || FindEngineWindow() != IntPtr.Zero;

    private bool EnsureStarted()
    {
        if (IsRunning()) return true;
        if (!File.Exists(_exe))
        {
            Log.Error($"overlay engine missing: {_exe}");
            return false;
        }
        try
        {
            LogUnexpectedEnd();
            Directory.CreateDirectory(_dataDir);
            DesktopCloser.Close(DesktopCloser.MangoHud);
            _process = Process.Start(new ProcessStartInfo(_exe, $"--embedded \"{_dataDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(_exe)!,
            });
            ChildProcesses.Add(_process, "LT MangoHud");
            // Wait until its message window exists (normally well under a second).
            for (var i = 0; i < 50 && FindEngineWindow() == IntPtr.Zero; i++) Thread.Sleep(40);
            Log.Info("[overlay] engine started");
            return FindEngineWindow() != IntPtr.Zero;
        }
        catch (Exception ex)
        {
            Log.Error("overlay engine could not start", ex);
            return false;
        }
    }

    /// <summary>The engine ended without being told to: how, and the last lines of its own log, once per session.</summary>
    private void LogUnexpectedEnd()
    {
        if (_process is not { HasExited: true } ended) return;
        try
        {
            using var file = new FileStream(Path.Combine(_dataDir, "MangoHud", "app.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            var last = reader.ReadToEnd().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(25);
            Log.Once("overlay-ended", $"[overlay] the engine had ended by itself (exit code 0x{ended.ExitCode:X}); its log:" + string.Concat(last.Select(l => Environment.NewLine + "    " + l)));
        }
        catch (Exception ex) { Log.Once("overlay-ended", $"[overlay] the engine had ended by itself: {ex.Message}"); }
    }

    private static IntPtr FindEngineWindow() => FindWindow(WindowClass, null);

    /// <summary>
    /// The programs LT MangoHud never shows in: its own exception list ("Bypass", file names). It reads the list when it
    /// starts, so a running engine is restarted.
    /// </summary>
    public void SetHidden(IReadOnlyList<string> exes)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegKey);
            var old = key.GetValue("Bypass") as string[] ?? [];
            if (old.SequenceEqual(exes, StringComparer.OrdinalIgnoreCase)) return;
            key.SetValue("Bypass", exes.Count == 0 ? new[] { "" } : exes.ToArray(), Microsoft.Win32.RegistryValueKind.MultiString);
        }
        catch (Exception ex) { Log.Error("[overlay] exception list could not be written", ex); return; }
        if (!IsRunning()) return;
        Dispose();
        _process = null;
        _applied = null; // the next Apply starts it again with the list
    }

    public void Dispose()
    {
        var wnd = FindEngineWindow();
        if (wnd != IntPtr.Zero) PostMessage(wnd, WM_APP_EXIT, IntPtr.Zero, IntPtr.Zero);
        try { if (_process is { } p && !p.WaitForExit(3000)) p.Kill(); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
