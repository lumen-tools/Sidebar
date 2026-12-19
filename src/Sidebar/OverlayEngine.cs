using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// The performance overlay: Sidebar's own instance of LT MangoHud Windows, started with --embedded.
/// In that mode it has its own settings folder and registry key, no tray icon and no window of its own,
/// and it never touches a desktop installation of LT MangoHud Windows. Levels are set by posting the same
/// menu commands its tray menu uses.
/// </summary>
internal sealed class OverlayEngine : IEngine, IDisposable
{
    private const string WindowClass = "SidebarOverlayEngine";
    private const uint WM_COMMAND = 0x0111, WM_APP_EXIT = 0x8000 + 2;
    private const int IdmLevel0 = 1000;
    private const int IdmScaleScreen = 1060, IdmScaleLinux = 1061; // LT MangoHud's overlay size

    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "engines", "overlay", "LTMangoHudWindows.exe");
    private readonly string _dataDir = Path.Combine(AppPaths.DataDir, "overlay");
    private Process? _process;
    private int _level = -1;
    private string? _size;

    public string Name => "overlay";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var level = settings.Overlay == "off" ? 0 : int.Parse(settings.Overlay);
        if (level == _level && settings.OverlaySize == _size && IsRunning()) return;

        if (level > 0 && !EnsureStarted()) return;
        var wnd = FindEngineWindow();
        if (wnd == IntPtr.Zero)
        {
            if (level > 0) Log.Error("overlay engine window not found");
            return;
        }
        // Overlay size: like Linux (MangoHud's 24 px on every screen) or the same share of every screen.
        PostMessage(wnd, WM_COMMAND, new IntPtr(settings.OverlaySize == "screen" ? IdmScaleScreen : IdmScaleLinux), IntPtr.Zero);
        PostMessage(wnd, WM_COMMAND, new IntPtr(IdmLevel0 + level), IntPtr.Zero);
        _level = level;
        _size = settings.OverlaySize;
        Log.Info($"[overlay] level {level}, size {settings.OverlaySize}");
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
            _process = Process.Start(new ProcessStartInfo(_exe, $"--embedded \"{_dataDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(_exe)!,
            });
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
