using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// Frame generation and scaling through the user's own Lossless Scaling, driven by Sidebar's profile "Sidebar".
/// </summary>
internal sealed class FrameGenEngine : IEngine, IDisposable
{
    // Lossless Scaling itself does the work (see LsController): the picture, the pacing and the FPS counter are
    // exactly Lossless Scaling's. Sidebar's own frame generation (Sidebar.exe --framegen) is no longer started.
    private readonly LsController _ls = new();

    /// <summary>Lossless Scaling is off for this game (its file name): it could not scale it, and the user has not switched it on again.</summary>
    public Func<string, bool> IsOff { get; set; } = _ => false;
    /// <summary>The one try with this game did not work.</summary>
    public event Action<string>? CouldNotScale;
    /// <summary>It scales this game (its file name).</summary>
    public event Action<string>? Scaled;
    // Kept by the running program: the game can have made a new window, or be gone from the front, when the answer comes.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, string> _exeOf = new();

    public FrameGenEngine()
    {
        _ls.CouldNotScale += pid => { if (_exeOf.TryGetValue(pid, out var exe)) CouldNotScale?.Invoke(exe); };
        _ls.Scaled += pid => { if (_exeOf.TryGetValue(pid, out var exe)) Scaled?.Invoke(exe); };
    }

    public string Name => "frame-gen";
    public bool Active => _ls.Active;
    /// <summary>The last scaling did not work (for a few seconds in the panel).</summary>
    public string Failed => _ls.Failed;
    public string Status => _ls.Status != "" ? _ls.Status : _notice;
    private volatile string _notice = "";

    /// <summary>Seconds Lossless Scaling waits before it scales the game (its own "Auto scale" delay).</summary>
    private const int AutoScaleDelay = 5;

    public void PanelChanged(bool open) => _ls.PanelChanged(open);
    public void GameBarChanged(bool open) => _ls.GameBarChanged(open);
    public Task CloseForPanel() => _ls.CloseForPanel();
    public bool ManualScaling => _ls.Manual;
    public bool Scales => _ls.Scales;
    public DateTime? ScalingSince => _ls.ScalingSince;
    /// <summary>The Scale button (scaling mode Manual): scales once the panel has closed.</summary>
    public void ScaleNow() => _ls.ScaleNow();
    /// <summary>Lossless Scaling's own countdown before it scales; null: none (any more).</summary>
    public event Action<int?>? Countdown { add => _ls.Countdown += value; remove => _ls.Countdown -= value; }
    public event Action? StatusChanged { add => _ls.StatusChanged += value; remove => _ls.StatusChanged -= value; }

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        // The switch decides: on, Lossless Scaling runs with exactly these settings. Also with Frame Gen and the scaling
        // type off: Auto + Aspect ratio then shows the window full screen without upscaling (borderless). Sidebar used
        // to skip that case as "nothing to do".
        _notice = "";
        if (game is not null && Native.PidOf(game.Window) is var pid and not 0) _exeOf[pid] = game.Exe;
        // Scaling mode Manual: the window in front once Lossless Scaling has counted down, a game or not.
        var manual = settings.ScaleStart == "manual";
        var active = settings.LsEnabled && (manual || (game is not null && !IsOff(game.Exe) && Native.IsWindow(game.Window) && !string.IsNullOrEmpty(game.Path)));
        if (!active)
        {
            _ls.Want(null, IntPtr.Zero, null);
            return;
        }
        // Found once, the folder is kept (Steam rewrites its library files while games run).
        var dir = _lsDir is not null && File.Exists(Path.Combine(_lsDir, "LosslessScaling.exe")) ? _lsDir : Components.LosslessScalingDir();
        _lsDir = dir ?? _lsDir;
        var exe = dir is null ? null : Path.Combine(dir, "LosslessScaling.exe");
        if (exe is null || !File.Exists(exe))
        {
            Log.Info("[frame-gen] Lossless Scaling not found in Steam");
            _ls.Want(null, IntPtr.Zero, null);
            return;
        }
        var profile = Profile(game, settings, manual);
        if (settings.FgModel == "4.0" && profile["FrameGeneration"] != "Off")
        {
            var models = LsModels.Read(dir!);
            if (models.Lsfg4 is null) _notice = "LSFG 4.0 needs Lossless Scaling 3.3 or newer: LSFG 3.1 is used";
            else
            {
                profile["FrameGeneration"] = models.Lsfg4;
                profile["LSFGSize"] = "BALANCED"; // LSFG 4 has no Performance variant
                LsModels.AddLsfg4Values(profile, models);
            }
        }
        _ls.Want(exe, game?.Window ?? IntPtr.Zero, profile, manual);
    }

    /// <summary>Sidebar's settings as Lossless Scaling's profile values (names and values as Lossless Scaling writes them).</summary>
    private static Dictionary<string, string> Profile(GameInfo? game, PanelSettings s, bool manual)
    {
        static string B(bool v) => v ? "true" : "false";
        static int I(string v, int fallback) => int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : fallback;
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        string frameGen = "Off", mode = "FIXED";
        var multiplier = 2;
        if (s.FrameGen.StartsWith('x')) { frameGen = "LSFG3"; multiplier = I(s.FrameGen[1..], 2); }
        else if (s.FrameGen == "adaptive") { frameGen = "LSFG3"; mode = "ADAPTIVE"; }
        var target = I(s.FgTarget, 0);
        if (target <= 0) target = FrameGen.Presenter.RefreshRate(game?.Window ?? IntPtr.Zero);
        if (s.FrameGen == "fractional")
        {
            // Lossless Scaling has no fractional multiplier. With Sidebar's FPS limit on, the game's frame rate is
            // known, so "Adaptive" with the target limit × factor is the same (40 fps × 2.5 = 100). Without a limit,
            // the nearest whole multiplier.
            frameGen = "LSFG3";
            var fraction = double.TryParse(s.FgFraction, System.Globalization.NumberStyles.Float, inv, out var f) ? f : 2;
            if (s.FpsLimitOn)
            {
                mode = "ADAPTIVE";
                target = (int)Math.Round(s.FpsLimitFor(game?.Window ?? IntPtr.Zero) * fraction);
            }
            else multiplier = Math.Max(2, (int)Math.Round(fraction));
        }

        var scalingType = s.Scaling switch
        {
            "ls1" => "LS1", "fsr" => "FSR", "nis" => "NIS", "sgsr" => "SGSR", "bicubic" => "BicubicCAS",
            "sharpbilinear" or "bilinear" => "SharpBilinear", "integer" => "Integer", "nearest" => "Nearest", _ => "Off",
        };
        var sync = s.FgSync switch { "off" => "OFF", "vsync" => "VSYNC1", "vsync2" => "VSYNC2", "vsync3" => "VSYNC3", _ => "DEFAULT" };
        var crop = I(s.CropLeft, 0) > 0 || I(s.CropTop, 0) > 0 || I(s.CropRight, 0) > 0 || I(s.CropBottom, 0) > 0;

        return new Dictionary<string, string>
        {
            ["Path"] = manual ? "*" : game!.Path, // * : every program (Lossless Scaling's own wildcard)
            ["AutoScale"] = B(!manual),
            ["AutoScaleDelay"] = AutoScaleDelay.ToString(inv),
            ["ScalingMode"] = s.ScaleMode == "custom" ? "Custom" : "Auto",
            ["ScalingFitMode"] = s.ScaleFit == "stretch" ? "Fullscreen" : "AspectRatio",
            ["ScaleFactor"] = s.ScaleFactor,
            ["ResizeBeforeScaling"] = B(s.ScaleResize),
            ["ScalingType"] = scalingType,
            ["LS1Type"] = s.Ls1Performance ? "PERFORMANCE" : "BALANCED",
            ["Sharpness"] = I(s.ScaleSharpness, 5).ToString(inv),
            ["FrameGeneration"] = frameGen,
            ["LSFG3Mode1"] = mode,
            ["LSFG3Multiplier"] = multiplier.ToString(inv),
            ["LSFG3Target"] = target.ToString(inv),
            ["LSFGFlowScale"] = I(s.FlowScale, 100).ToString(inv),
            ["LSFGSize"] = s.FgPerformance ? "PERFORMANCE" : "BALANCED",
            ["ClipCursor"] = B(s.CursorClip),
            ["AdjustCursorSpeed"] = B(s.CursorSpeed),
            ["HideCursor"] = B(s.CursorHide),
            ["ScaleCursor"] = B(s.CursorScale),
            ["SyncMode"] = sync,
            ["MaxFrameLatency"] = I(s.FgLatency, 3).ToString(inv),
            ["GsyncSupport"] = B(s.FgGsync),
            ["HdrSupport"] = B(s.FgHdr),
            ["DrawFps"] = B(s.FgDrawFps),
            ["CaptureApi"] = s.FgCapture switch { "dxgi" => "DXGI", "gdi" => "GDI", _ => "WGC" },
            ["QueueTarget"] = I(s.FgQueue, 1).ToString(inv),
            ["CropInput"] = B(crop),
            ["CropInputLeft"] = I(s.CropLeft, 0).ToString(inv),
            ["CropInputTop"] = I(s.CropTop, 0).ToString(inv),
            ["CropInputRight"] = I(s.CropRight, 0).ToString(inv),
            ["CropInputBottom"] = I(s.CropBottom, 0).ToString(inv),
            ["MultiDisplayMode"] = B(s.FgMultiDisplay),
            ["PreferredGpuId"] = GpuList.LsId(s.FgGpu).ToString(inv),
        };
    }

    private string? _lsDir;

    public void Dispose() => _ls.Dispose();
}
