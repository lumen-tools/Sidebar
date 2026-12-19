using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// Frame generation (LSFG 3.1 from the user's own Lossless Scaling): Sidebar starts its own process for the game in
/// front (Sidebar.exe --framegen) and ends it when frame generation goes off or another game comes to the front.
/// Lossless Scaling itself never runs; only its Lossless.dll is read.
/// </summary>
internal sealed class FrameGenEngine : IEngine, IDisposable
{
    private Process? _process;
    private string? _running;

    public string Name => "frame-gen";
    public string Status { get; private set; } = "";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var multiplier = settings.FrameGen switch { "x2" => 2, "x3" => 3, "x4" => 4, _ => 0 };
        var want = multiplier > 0 && game is not null && Native.IsWindow(game.Window)
            ? $"{game.Window}|{multiplier}|{settings.FlowScale}|{settings.FgPerformance}" : null;

        if (want is not null && want == _running && _process is { HasExited: false }) return;
        if (want is null && _running is null) return;

        Stop();
        if (want is null) { Status = ""; return; }

        var dir = Components.LosslessScalingDir();
        if (dir is null)
        {
            Status = "Lossless Scaling is not installed (Steam)";
            _running = want;
            return;
        }

        try
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Sidebar.exe");
            var flow = (int.Parse(settings.FlowScale) / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true, // closing it tells the frame generation process that Sidebar ended
                ArgumentList = { "--framegen", game!.Window.ToInt64().ToString(), multiplier.ToString(), Path.Combine(dir, "Lossless.dll"), flow,
                    settings.FgPerformance ? "performance" : "quality" },
            };
            _process = Process.Start(psi);
            if (_process is not null)
            {
                _process.EnableRaisingEvents = true;
                _process.Exited += (_, _) =>
                {
                    if (_process?.ExitCode == 1) Status = "Frame Gen could not start (see log.txt)";
                };
            }
            _running = want;
            Status = "";
            Log.Info($"[frame-gen] {game.Exe}: x{multiplier}{(settings.FgPerformance ? ", performance" : "")}");
        }
        catch (Exception ex)
        {
            Status = "Frame Gen could not start";
            Log.Error("frame generation could not start", ex);
        }
    }

    private void Stop()
    {
        _running = null;
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(1500)) _process.Kill();
            }
        }
        catch { }
        _process = null;
    }

    public void Dispose() => Stop();
}
