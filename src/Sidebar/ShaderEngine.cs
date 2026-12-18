using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Sidebar;

/// <summary>
/// RetroArch shaders over the game: Sidebar's own instance of WinGlass, started with -embedded. In that mode it
/// has its own registry key and default profile and no taskbar button; only the shaded picture is visible.
/// For each game and preset Sidebar writes a profile that captures the game window and starts WinGlass with it.
/// </summary>
internal sealed class ShaderEngine : IEngine, IDisposable
{
    public static readonly IReadOnlyDictionary<string, string> Presets = new Dictionary<string, string>
    {
        ["any"] = "notexture-any-game",
        ["3d"] = "grille-3d-modern",
        ["2d"] = "grille-2d-modern",
        ["pixel"] = "grille-pixelart",
    };

    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "engines", "shader", "WinGlass.exe");
    private readonly string _dataDir = Path.Combine(AppPaths.DataDir, "shader");
    private Process? _process;
    private string? _runningFor; // window handle + preset the running instance was started for

    public string Name => "shader";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var want = settings.Shader && game is not null && Native.IsWindow(game.Window);
        var key = want ? $"{game!.Window}|{settings.ShaderPreset}" : null;
        if (key == _runningFor && (key is null || _process is { HasExited: false })) return;

        Stop();
        if (!want) return;
        if (!File.Exists(_exe))
        {
            Log.Error($"shader engine missing: {_exe}");
            return;
        }

        var title = WindowTitle(game!.Window);
        if (string.IsNullOrWhiteSpace(title))
        {
            Log.Error($"[shader] {game.Exe} has no window title to capture");
            return;
        }

        try
        {
            Directory.CreateDirectory(_dataDir);
            var profile = Path.Combine(_dataDir, "sidebar.sgp");
            var preset = Presets.TryGetValue(settings.ShaderPreset, out var p) ? p : Presets["any"];
            File.WriteAllText(profile, string.Join("\r\n",
                "ProfileVersion \"1.1\"",
                "PixelSize \"1\"",
                "Bilinear \"0\"",
                "ShaderCategory \"crt-vibe\"",
                $"ShaderName \"{preset}\"",
                $"CaptureWindow \"{title.Replace("\"", "")}\"",
                "Transparent \"1\"",
                "") , new UTF8Encoding(false));

            _process = Process.Start(new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_exe)!,
                ArgumentList = { "-embedded", _dataDir, "-fullscreen", profile },
            });
            _runningFor = key;
            Log.Info($"[shader] {game.Exe}: {preset}");

            // WinGlass shows its window when it starts: give the focus back to the game.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(1500);
                Native.SetForegroundWindow(game.Window);
            });
        }
        catch (Exception ex)
        {
            Log.Error("shader engine could not start", ex);
        }
    }

    private void Stop()
    {
        _runningFor = null;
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

    private static string WindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    public void Dispose() => Stop();
}
