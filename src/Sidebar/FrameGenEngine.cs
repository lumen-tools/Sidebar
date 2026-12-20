using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// Frame generation (LSFG 3.1 from the user's own Lossless Scaling): Sidebar starts its own process for the game in
/// front (Sidebar.exe --framegen) and ends it when frame generation goes off or another game comes to the front.
/// Lossless Scaling itself never runs; only its Lossless.dll is read.
/// </summary>
internal sealed class FrameGenEngine : IEngine, IDisposable, IDesktopCounterpart
{
    private Process? _process;
    private string? _running;

    public string Name => "frame-gen";
    public bool Active => _process is { HasExited: false };
    public string[] DesktopNames { get; } = [DesktopCloser.LosslessScaling];
    public string Status { get; private set; } = "";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var fg = settings.FrameGen switch
        {
            "adaptive" or "fractional" => settings.FrameGen,
            var x when x.StartsWith('x') => x[1..],
            _ => "off",
        };
        var scaling = settings.Scaling;
        // Borderless, as in Lossless Scaling: scaling "Off", mode "Custom", "Resize before scaling" on: the game window is
        // stretched to the screen and shown in Sidebar's full-screen window, without upscaling. Needs no Lossless Scaling.
        var borderless = scaling == "none" && settings.ScaleMode == "custom" && settings.ScaleResize;
        var active = settings.LsEnabled && (fg != "off" || scaling != "none" || borderless) && game is not null && Native.IsWindow(game.Window);
        var needsDll = fg != "off" || scaling == "ls1";
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        string[]? args = null;
        if (active)
        {
            // Found once, the folder is kept: Steam rewrites libraryfolders.vdf and the app manifests while games
            // run, and a lookup that hit such a moment found "no Lossless Scaling" and ended frame generation in the
            // middle of the game (Sidebar restarted it a second later, again and again).
            var dir = _lsDir is not null && File.Exists(Path.Combine(_lsDir, "Lossless.dll")) ? _lsDir : Components.LosslessScalingDir();
            _lsDir = dir ?? _lsDir;
            if (needsDll && dir is null)
            {
                Log.Info("[frame-gen] Sidebar stops it: Lossless Scaling not found in Steam");
                Stop();
                Status = "Lossless Scaling is not installed (Steam)";
                return;
            }
            args =
            [
                "--framegen",
                $"window={game!.Window.ToInt64()}",
                $"dll={(dir is null ? "" : Path.Combine(dir, "Lossless.dll"))}",
                $"fg={fg}",
                $"target={settings.FgTarget}",
                $"flow={(int.Parse(settings.FlowScale) / 100.0).ToString(inv)}",
                $"model={(settings.FgPerformance ? "performance" : "quality")}",
                $"capture={settings.FgCapture}",
                $"sync={settings.FgSync}",
                $"latency={settings.FgLatency}",
                $"scaling={scaling}",
                $"sharpness={(int.Parse(settings.ScaleSharpness) / 10.0).ToString(inv)}",
                $"fit={settings.ScaleFit}",
                $"ls1={(settings.Ls1Performance ? "performance" : "quality")}",
                $"fraction={settings.FgFraction}",
                $"queue={settings.FgQueue}",
                $"clip={B(settings.CursorClip)}",
                $"cursorspeed={B(settings.CursorSpeed)}",
                $"hidecursor={B(settings.CursorHide)}",
                $"scalecursor={B(settings.CursorScale)}",
                $"cropl={settings.CropLeft}", $"cropt={settings.CropTop}", $"cropr={settings.CropRight}", $"cropb={settings.CropBottom}",
                $"smode={settings.ScaleMode}",
                $"factor={settings.ScaleFactor}",
                $"resize={B(settings.ScaleResize && !_noResize.Contains(game.Exe))}",
                $"hdr={B(settings.FgHdr)}",
                $"gsync={B(settings.FgGsync)}",
                $"drawfps={B(settings.FgDrawFps)}",
                $"gpu={settings.FgGpu}",
                $"display={settings.FgDisplay}",
                $"multidisplay={B(settings.FgMultiDisplay)}",
                $"sidebar={Environment.ProcessId}",
                $"uiaccess={(UiAccess.Active() ? 1 : 0)}",
            ];
        }
        var want = args is null ? null : string.Join(" ", args);
        // Some games build a new window when Sidebar resizes theirs (RDR2: a new window every half second, each
        // one resized again, the engine restarted again and again - the picture twitched and froze, the game
        // crashed). After two new windows within 6 seconds, Sidebar leaves the size of that game's window alone.
        if (want is not null && game is not null && settings.ScaleResize && _running is not null && _process is { HasExited: false }
            && Difference(_running, want) is var diff && diff.StartsWith("changed window=") && diff.Split(' ').Length == 2)
        {
            var now = DateTime.UtcNow;
            _windowSwaps.RemoveAll(t => now - t > TimeSpan.FromSeconds(6));
            _windowSwaps.Add(now);
            if (_windowSwaps.Count >= 3 && _noResize.Add(game.Exe))
            {
                Log.Info($"[frame-gen] {game.Exe} builds a new window each time it is resized: Sidebar leaves its size alone from now on");
                Apply(game, settings);
                return;
            }
        }
        if (want is not null && want == _running && _process is { HasExited: false }) return;
        if (want is null && _running is null) return;

        if (_process is { HasExited: false })
            Log.Info($"[frame-gen] Sidebar stops it: {(want is null ? (game is null ? "no game" : !Native.IsWindow(game.Window) ? "game window gone" : "frame gen and scaling off") : Difference(_running, want))}");
        Stop();
        if (want is null) { Status = ""; return; }

        try
        {
            DesktopCloser.Close(DesktopCloser.LosslessScaling); // Lossless Scaling would capture the same game
            _process = null;
            if (UiAccess.Active())
            {
                // The engine runs as Sidebar.exe with uiAccess, started through the shell (Windows grants uiAccess
                // only that way): its picture then lives in the same band as Sidebar's panel, above the game. Started
                // as SidebarStart.exe (no uiAccess), the picture stayed in the normal band and the game covered it:
                // frame generation ran, but only the game itself could be seen (no FPS counter, 40 fps).
                var name = $@"Local\Sidebar.FrameGen.Stop.{Environment.ProcessId}.{++_starts}";
                _stop = new EventWaitHandle(false, EventResetMode.ManualReset, name);
                try
                {
                    _process = Process.Start(new ProcessStartInfo(UiAccess.MainExe,
                        string.Join(' ', args!.Append($"stop={name}").Select(a => a.Contains(' ') ? $"\"{a}\"" : a)))
                    {
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        WorkingDirectory = AppContext.BaseDirectory,
                    });
                }
                catch (Exception ex) { Log.Error("[frame-gen] could not start with uiAccess; starting without it", ex); }
                if (_process is null) { _stop.Dispose(); _stop = null; }
            }
            if (_process is null)
            {
                // Without uiAccess (or if Windows refused it): SidebarStart.exe, ended through its standard input.
                var psi = new ProcessStartInfo(UiAccess.StarterExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true, // closing it tells the engine process that Sidebar ended
                };
                foreach (var arg in args!) psi.ArgumentList.Add(arg);
                _process = Process.Start(psi);
            }
            ChildProcesses.Add(_process, "frame generation");
            if (_process is not null)
            {
                _process.EnableRaisingEvents = true;
                var started = _process;
                _process.Exited += (_, _) =>
                {
                    try { if (started.ExitCode == 1) Status = "Frame Gen / scaling could not start (see log.txt)"; } catch { }
                    // However the engine ended (closed, killed, crashed): pointers, pointer speed and the pointer's
                    // area are put back at once, not only at Sidebar's next start.
                    FrameGen.CursorControl.RecoverAfterEngine();
                };
            }
            _running = want;
            Status = settings.ScaleResize && _noResize.Contains(game!.Exe) ? $"{game.Name} rebuilds its window when resized: use the game's own borderless mode" : "";
            Log.Info($"[frame-gen] {game!.Exe}: {string.Join(" ", args!.Skip(1).Where(x => !x.StartsWith("dll=")))}");
        }
        catch (Exception ex)
        {
            Status = "Frame Gen / scaling could not start";
            Log.Error("frame generation could not start", ex);
        }
    }

    private static string B(bool v) => v ? "1" : "0";

    private string? _lsDir;
    private readonly List<DateTime> _windowSwaps = new();
    private readonly HashSet<string> _noResize = new(StringComparer.OrdinalIgnoreCase);
    private EventWaitHandle? _stop; // set to end an engine started with uiAccess (it has no standard input from Sidebar)
    private int _starts;

    /// <summary>The settings that changed between the running engine and the new one, for the log.</summary>
    private static string Difference(string? before, string after)
    {
        if (before is null) return "new settings";
        var old = before.Split(' ').ToHashSet();
        var changed = after.Split(' ').Where(a => !old.Contains(a)).Select(a => a.StartsWith("dll=") ? "Lossless.dll path" : a);
        var text = string.Join(" ", changed);
        return text.Length == 0 ? "same settings" : "changed " + text;
    }

    private void Stop()
    {
        _running = null;
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                if (_stop is not null) _stop.Set();
                else _process.StandardInput.Close();
                if (!_process.WaitForExit(1500)) { _process.Kill(); _process.WaitForExit(1000); }
            }
        }
        catch { }
        _process = null;
        _stop?.Dispose();
        _stop = null;
        // Before another engine starts: a killed engine leaves hidden pointers behind, and the next one would take
        // the empty pointers for the real ones.
        FrameGen.CursorControl.RecoverAfterEngine();
    }

    public void Dispose() => Stop();
}
