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
    /// <summary>All presets WinGlass ships, from presets.json (written by the build from WinGlass's sources).</summary>
    public static readonly Lazy<List<(string Category, string Name)>> Presets = new(LoadPresets);

    private static List<(string Category, string Name)> LoadPresets()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "engines", "shader", "presets.json");
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.EnumerateArray()
                .Select(e => (e.GetProperty("category").GetString() ?? "", e.GetProperty("name").GetString() ?? ""))
                .Where(p => p.Item1 != "" && p.Item2 != "").ToList();
        }
        catch (Exception ex)
        {
            Log.Error("shader preset list could not be read", ex);
            return [("crt-vibe", "notexture-any-game")];
        }
    }

    private static (string Category, string Name) Resolve(string id)
    {
        var slash = id.LastIndexOf('/');
        if (slash > 0)
        {
            var wanted = (id[..slash], id[(slash + 1)..]);
            if (Presets.Value.Contains(wanted)) return wanted;
        }
        return ("crt-vibe", "notexture-any-game");
    }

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
            var (category, preset) = Resolve(settings.ShaderPreset);
            File.WriteAllText(profile, string.Join("\r\n",
                "ProfileVersion \"1.1\"",
                "PixelSize \"1\"",
                "Bilinear \"0\"",
                $"ShaderCategory \"{category}\"",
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
            Log.Info($"[shader] {game.Exe}: {category}/{preset}");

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
