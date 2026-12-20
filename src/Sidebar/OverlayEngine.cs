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
    private const int IdmOnePct = 1104, IdmSmoothLs = 1105, IdmResetPct = 1106; // toggles and the 1% low reset
    private const string RegKey = @"Software\lumen-tools\Sidebar\Overlay"; // the embedded engine's own settings

    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "engines", "overlay", "LTMangoHudWindows.exe");
    private readonly string _dataDir = Path.Combine(AppPaths.DataDir, "overlay");
    private Process? _process;
    private int _level = -1;
    private string? _applied;

    public string Name => "overlay";
    public bool Active => _process is { HasExited: false };
    public string[] DesktopNames { get; } = [DesktopCloser.MangoHud];

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        // With the RTSS overlays chosen, LT MangoHud stays hidden (RtssEngine shows the overlay instead).
        var level = !settings.OverlayOn || settings.Overlay == "off" || settings.OverlayEngine == "rtss" ? 0 : int.Parse(settings.Overlay);
        var all = $"{level}|{settings.OverlaySize}|{settings.OverlayMode}|{settings.OverlayOnePct}|{settings.OverlaySmoothLs}";
        if (all == _applied && IsRunning()) return;

        if (level > 0 && !EnsureStarted()) return;
        if (level == 0 && !IsRunning()) { _applied = all; return; } // nothing to hide
        var wnd = FindEngineWindow();
        if (wnd == IntPtr.Zero)
        {
            if (level > 0) Log.Error("overlay engine window not found");
            return;
        }
        // Overlay size: like Linux (MangoHud's 24 px on every screen) or the same share of every screen.
        PostMessage(wnd, WM_COMMAND, new IntPtr(settings.OverlaySize == "screen" ? IdmScaleScreen : IdmScaleLinux), IntPtr.Zero);
        PostMessage(wnd, WM_COMMAND, new IntPtr(settings.OverlayMode == "always" ? IdmModeAlways : IdmModeGames), IntPtr.Zero);
        // These two are toggles in LT MangoHud: send them only when its stored state differs.
        if (ReadFlag("OnePercentLow", false) != settings.OverlayOnePct) PostMessage(wnd, WM_COMMAND, new IntPtr(IdmOnePct), IntPtr.Zero);
        if (ReadFlag("SmoothLosslessScaling", true) != settings.OverlaySmoothLs) PostMessage(wnd, WM_COMMAND, new IntPtr(IdmSmoothLs), IntPtr.Zero);
        PostMessage(wnd, WM_COMMAND, new IntPtr(IdmLevel0 + level), IntPtr.Zero);
        _level = level;
        _applied = all;
        Log.Info($"[overlay] {all}");
    }

    /// <summary>Starts the 1% low over.</summary>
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
            Directory.CreateDirectory(_dataDir);
            DesktopCloser.Close(DesktopCloser.MangoHud);
            // Through the shell: the embedded LT MangoHud has uiAccess (its numbers above full screen games), which a
            // direct start refuses. If Windows refuses uiAccess (certificate not trusted, not in Program Files), the
            // same engine without uiAccess runs instead: below full screen games, as before.
            try
            {
                _process = Process.Start(new ProcessStartInfo(_exe, $"--embedded \"{_dataDir}\"")
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(_exe)!,
                });
                Log.Info("[overlay] engine starting with uiAccess");
            }
            catch (Exception ex)
            {
                var fallback = Path.Combine(Path.GetDirectoryName(_exe)!, "LTMangoHudWindowsNoUiAccess.exe");
                if (!File.Exists(fallback)) throw;
                Log.Error("overlay engine: Windows refused uiAccess; it runs without (below full screen games)", ex);
                _process = Process.Start(new ProcessStartInfo(fallback, $"--embedded \"{_dataDir}\"")
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(_exe)!,
                });
            }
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

    private static IntPtr FindEngineWindow() => FindWindow(WindowClass, null);

    public void Dispose()
    {
        var wnd = FindEngineWindow();
        if (wnd != IntPtr.Zero) PostMessage(wnd, WM_APP_EXIT, IntPtr.Zero, IntPtr.Zero);
        try { _process?.WaitForExit(3000); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
