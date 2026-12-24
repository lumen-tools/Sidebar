using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// Live Meter with the LT MangoHud overlay: Sidebar's own copy of the real program, started with --embedded (no tray
/// icon, no shortcut, no settings of its own). It shows its meter by itself whenever the window of Sidebar's LT MangoHud
/// overlay is on the screen, so the level, "In games" and the exceptions count for it too. (With the RTSS overlay the
/// meter is drawn inside the game, see RtssMeter.)
/// </summary>
internal sealed class LiveMeterEngine : IEngine, IDisposable, IDesktopCounterpart
{
    private const string WindowClass = "SidebarLiveMeter";
    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "engines", "live-meter", "LiveMeter.exe");
    private Process? _process;

    public string Name => "live-meter";
    public bool Active => _process is { HasExited: false };
    /// <summary>The portable program (as downloaded, or renamed) and the two of its setup.</summary>
    public string[] DesktopNames { get; } = ["Live.Meter", "Live Meter", "LiveMeterUIAccess"];

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var want = settings.OverlayOn && settings.OverlayEngine != "rtss" && settings.Overlay != "off" && settings.OverlayLiveMeter;
        if (want == Active) return;
        if (!want) { Stop(); Log.Info("[live-meter] off"); return; }
        if (!File.Exists(_exe)) { Log.Once("live-meter", $"[live-meter] missing: {_exe}"); return; }
        try
        {
            foreach (var name in DesktopNames) DesktopCloser.Close(name);
            _process = Process.Start(new ProcessStartInfo(_exe, "--embedded")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_exe)!,
            });
            ChildProcesses.Add(_process, "Live Meter");
            Log.Info("[live-meter] on");
        }
        catch (Exception ex) { Log.Error("[live-meter] could not start", ex); }
    }

    private void Stop()
    {
        if (_process is not { } p) return;
        _process = null;
        try
        {
            var window = FindWindow(WindowClass, null);
            if (window != IntPtr.Zero) PostMessage(window, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            if (!p.WaitForExit(2000)) p.Kill();
        }
        catch { } // already gone
        finally { p.Dispose(); }
    }

    public void Dispose() => Stop();

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
