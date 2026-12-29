namespace Sidebar;

/// <summary>
/// One building block (overlay, FPS limit, frame gen, surround, shader). Milestone 1 only has placeholders that log
/// what they would do; the real engines plug in here later without the panel changing.
/// </summary>
public interface IEngine
{
    string Name { get; }
    void Apply(GameInfo? game, PanelSettings settings);
}

internal sealed class PlaceholderEngine(string name, Func<PanelSettings, string> describe) : IEngine
{
    private string? _last;
    public string Name { get; } = name;

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var now = describe(settings);
        if (now == _last) return;
        _last = now;
        Log.Info($"[{Name}] {(game?.Exe ?? "desktop")}: {now}");
    }
}

/// <summary>Applies the settings of the current game to every engine whenever the game or a setting changes.</summary>
public sealed class EngineHost : IDisposable
{
    private readonly OverlayEngine _overlay = new();
    private readonly RtssEngine _fps = new();
    private readonly TdpEngine _tdp = new();
    private readonly ShaderEngine _shader = new();
    public bool ShaderSnapshot(string file) => _shader.Snapshot(file);
    private readonly SurroundEngine _surround = new();
    private readonly FrameGenEngine _frameGen = new();
    private readonly HwInfoEngine _hwinfo = new();
    private readonly LiveMeterEngine _liveMeter = new();
    private readonly IReadOnlyList<IEngine> _engines;

    /// <summary>Programs the overlay never shows in, for both overlay engines.</summary>
    public void SetOverlayHidden(IReadOnlyList<string> exes)
    {
        _fps.SetHidden(exes);
        _overlay.SetHidden(exes);
        _liveMeter.SetHidden(exes);
    }

    public EngineHost()
    {
        _engines =
        [
            _surround, // first: a sound switch must not wait for Lossless Scaling or RTSS starting
            _overlay,
            _liveMeter,
            _fps,
            _tdp,
            _frameGen,
            _shader,
            _hwinfo,
        ];
        _fps.Meter = new RtssMeter(_surround.TakeOverlayMeter, _surround.LiveMeterLabels, System.IO.Path.Combine(AppPaths.DataDir, "rtss"));
        _power = new System.Threading.Timer(_ =>
        {
            var plugged = RtssOverlays.PluggedIn();
            if (plugged == _plugged) return;
            _plugged = plugged;
            _powerChanged = true;
            _wake.Set();
        }, null, 500, 500);
        _closer = new System.Threading.Timer(_ => GuardDesktopVersions(), null, 0, 2000);
        _fps.StatusChanged += () => StatusChanged?.Invoke(); // a note found after the limit was set
        _tdp.StatusChanged += () => StatusChanged?.Invoke();
        _frameGen.StatusChanged += () => StatusChanged?.Invoke();
        _surround.DevicesChanged += () => { StatusChanged?.Invoke(); DevicesChanged?.Invoke(); }; // the device list came or changed
        _surround.WindowsOutputChanged += (id, cable, name) => WindowsOutputChanged?.Invoke(id, cable, name);
        _surround.SwitchState += on => SoundSwitching?.Invoke(on);
        _surround.Asio.Changed += () => StatusChanged?.Invoke(); // "(STOPPED)" in the Output list
    }

    /// <summary>Short notes for the panel, e.g. why a setting cannot work right now.</summary>
    public (string[] Names, float[] Levels)? Meter() => _surround.TakeMeter();
    public (string Device, string? Problem, string? Fix, bool Switching) OutputStatus() => _surround.OutputStatus();
    public void SetRoomGain(int db) => _surround.SetRoomGain(db);
    public void ResetSettings() => _surround.ResetConfig();
    public string? SurroundChainProblem() => _surround.ChainProblem();
    public void FixSurroundChain() => _surround.FixChain();
    public void FixOutput(Action? done = null) => _surround.FixOutput(done);
    public string? AsioDriver => _surround.AsioDriver;
    public void SetAsioDriver(string name) => _surround.SetAsioDriver(name);
    public string? HeadphonesDevice => _surround.HeadphonesDevice;
    public List<(string Id, string Name)> HeadphoneDevices() => _surround.HeadphoneDevices();
    public bool DevicesKnown => _surround.DevicesKnown;
    public (int Rate, int Bits, int BufferSamples) SurroundFormat => _surround.ChainFormat;
    public (int Rate, int Bits)? CableFormat => _surround.CableFormat;
    public (bool VolumeKeys, bool AutoReconnect, bool EqEnabled, string? EqName, int EqSlot, string?[] EqSlotNames) SurroundOptions => _surround.Options;
    public void SetEqSlot(int slot) => _surround.SetEqSlot(slot);
    public void SetSurroundOption(string name, bool on) => _surround.SetOption(name, on);
    public bool SetEqProfile(string name, string text) => _surround.SetEqProfile(name, text);
    public void SetSurroundFormat(int rate, int bits, int bufferSamples) => _surround.SetChainFormat(rate, bits, bufferSamples);
    public void SetHeadphonesDevice(string id) => _surround.SetHeadphonesDevice(id);
    public Dictionary<string, string> OutputModes => _surround.OutputModes;
    public void SetOutputMode(string output, string mode) => _surround.SetOutputMode(output, mode);

    /// <summary>
    /// Starts the 1% low over, for both overlay engines. From the panel: five seconds after it has closed, so closing it
    /// is not counted. While Lossless Scaling is only about to scale, five seconds after it does. The shortcut in a game
    /// has nothing to wait for otherwise. A new press replaces the one before.
    /// </summary>
    public void ResetOnePercentLow(bool fromPanel)
    {
        var run = Interlocked.Increment(ref _resetRun);
        _ = Task.Run(async () =>
        {
            var wait = TimeSpan.FromSeconds(5);
            DateTime asked = DateTime.UtcNow, closed = asked;
            while (!_stopping && run == Volatile.Read(ref _resetRun))
            {
                var now = DateTime.UtcNow;
                if (_panelOpen) { closed = now; fromPanel = true; }
                else if ((!fromPanel || now - closed >= wait)
                         && (!_frameGen.Scales || _frameGen.ScalingSince is { } since && now - since >= wait || now - asked > TimeSpan.FromMinutes(2)))
                {
                    _overlay.ResetOnePercentLow();
                    _fps.ResetOnePercentLow();
                    Log.Info($"[overlay] 1% low starts over ({(now - asked).TotalSeconds:0} s after the {(fromPanel ? "button" : "shortcut")})");
                    return;
                }
                await Task.Delay(100);
            }
        });
    }
    private int _resetRun;
    private volatile bool _panelOpen;

    public bool FrameGenActive => _frameGen.Active;
    /// <summary>Closes Lossless Scaling for the panel that is about to open, and waits until it is gone.</summary>
    public Task CloseScalingForPanel() => _frameGen.CloseForPanel();
    public bool ManualScaling => _frameGen.ManualScaling;
    public void ScaleNow() => _frameGen.ScaleNow();
    public Func<string, bool> ScalingIsOff { set => _frameGen.IsOff = value; }
    public event Action<string>? CouldNotScale { add => _frameGen.CouldNotScale += value; remove => _frameGen.CouldNotScale -= value; }
    public event Action<string>? Scaled { add => _frameGen.Scaled += value; remove => _frameGen.Scaled -= value; }
    public event Action<int?>? ScalingCountdown { add => _frameGen.Countdown += value; remove => _frameGen.Countdown -= value; }

    /// <summary>Sidebar's panel came or went: Lossless Scaling is closed while it is out.</summary>
    public void PanelChanged(bool open) { _panelOpen = open; _frameGen.PanelChanged(open); _surround.Asio.PanelChanged(open); if (open) _tdp.Look(); }
    /// <summary>The Game Bar or the task view came or went: Lossless Scaling is closed while one is open, too.</summary>
    public void GameBarChanged(bool open) => _frameGen.GameBarChanged(open);
    /// <summary>ASIO drivers that are not running (interface not connected, or used by another program).</summary>
    public string[] AsioStopped => _surround.Asio.Stopped;

    /// <summary>Whether this device's TDP can be set, and from where to where (null: still being asked).</summary>
    internal TdpEngine.Support? TdpSupport => _tdp.Supported;

    public Dictionary<string, string> Status() => new()
    {
        ["fpsLimit"] = _fps.Status,
        ["tdp"] = _tdp.Status,
        ["frameGen"] = _frameGen.Status,
        ["scalingFailed"] = _frameGen.Failed,
        ["surround"] = _surround.Status,
        ["surroundDevice"] = _surround.Detail,
    };

    // Engines can take a moment (starting a process, copying RTSS), so they run on their own thread.
    // Only the newest request matters: settings changed three times quickly are applied once.
    private readonly object _gate = new();
    private (GameInfo? Game, PanelSettings Settings)? _pending;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _worker;
    private volatile bool _stopping;

    public event Action? StatusChanged;
    public event Action? DevicesChanged;
    public string? GoneSoundDevice => _surround.GoneDevice;
    public bool AsioGone(string driver) => _surround.AsioGone(driver);
    public bool SoundUnsettled => _surround.Unsettled;
    public void ClearAsioGone() => _surround.ClearAsioGone();
    /// <summary>The output was changed in Windows (device id, whether it is Hi-Fi Cable).</summary>
    public event Action<string, bool, string>? WindowsOutputChanged;
    public event Action<bool>? SoundSwitching;
    public void SetWindowsOutput(string id) => _surround.SetWindowsOutput(id);
    public void ExpectSoundSwitch() => _surround.ExpectSwitch();
    public string? ReplacementOutput(string? notThis) => _surround.ReplacementOutput(notThis);
    public string SurroundModeOf(string id) => _surround.ModeOf(id);

    // As long as Sidebar runs, the desktop versions of its programs are closed (after AppCloser), whether or not
    // Sidebar's own copy is working at the moment: they never run side by side.
    private System.Threading.Timer? _closer;
    private int _closing;

    // The charger was connected or taken away: the RTSS overlay shows the plug or the remaining time.
    private readonly System.Threading.Timer _power;
    private bool? _plugged = RtssOverlays.PluggedIn();
    private volatile bool _powerChanged;

    private void GuardDesktopVersions()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 1) return; // the previous round is still closing something
        try
        {
            foreach (var engine in _engines.OfType<IDesktopCounterpart>())
            {
                if (_stopping) return;
                foreach (var name in engine.DesktopNames) DesktopCloser.Close(name);
            }
        }
        catch (Exception ex) { Log.Error("[closer] check failed", ex); }
        finally { Volatile.Write(ref _closing, 0); }
    }

    private string? _lastSound;

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        // The sound settings changed: Sidebar is about to change the Windows output itself (no warning meanwhile).
        var sound = $"{settings.Surround}|{settings.SurroundMode}|{settings.SurroundDevice}|{settings.SurroundAsio}|{settings.SurroundRoom}|{settings.SwapSideRear}|{settings.SurroundMap}|{settings.SurroundMap51}|{settings.SurroundMapStereo}";
        if (sound != _lastSound) { _lastSound = sound; _surround.ExpectSwitch(); }
        var copy = settings.Clone();
        lock (_gate) { _pending = (game, copy); _soundPending = (game, copy); }
        if (_worker is null)
        {
            _worker = new Thread(Work) { IsBackground = true, Name = "Sidebar.Engines" };
            _worker.Start();
            // Sound on its own thread: a switch of the output never waits behind Lossless Scaling or RTSS starting
            // (that held a chosen Virtual Surround up for seconds).
            _soundWorker = new Thread(SoundWork) { IsBackground = true, Name = "Sidebar.Sound" };
            _soundWorker.Start();
        }
        _wake.Set();
        _soundWake.Set();
    }

    private (GameInfo? Game, PanelSettings Settings)? _soundPending;
    private readonly AutoResetEvent _soundWake = new(false);
    private Thread? _soundWorker;

    private void SoundWork()
    {
        while (!_stopping)
        {
            _soundWake.WaitOne();
            (GameInfo? Game, PanelSettings Settings)? job;
            lock (_gate) { job = _soundPending; _soundPending = null; }
            if (job is null || _stopping) continue;
            var before = _surround.Status + "|" + _surround.Detail;
            try { _surround.Apply(job.Value.Game, job.Value.Settings); }
            catch (Exception ex) { Log.Error("engine surround failed", ex); }
            if (_surround.Status + "|" + _surround.Detail != before) StatusChanged?.Invoke();
        }
    }

    private void Work()
    {
        (GameInfo? Game, PanelSettings Settings)? last = null;
        while (!_stopping)
        {
            _wake.WaitOne();
            (GameInfo? Game, PanelSettings Settings)? job;
            lock (_gate) { job = _pending; _pending = null; }
            if (_stopping) continue;
            var power = _powerChanged;
            _powerChanged = false;
            if (job is null)
            {
                if (power && last is not null)
                    try { _fps.Apply(last.Value.Game, last.Value.Settings); }
                    catch (Exception ex) { Log.Error($"engine {_fps.Name} failed", ex); }
                continue;
            }
            last = job;

            var before = string.Join("|", Status().Values);
            foreach (var engine in _engines)
            {
                if (ReferenceEquals(engine, _surround)) continue; // on its own thread (SoundWork)
                try { engine.Apply(job.Value.Game, job.Value.Settings); }
                catch (Exception ex) { Log.Error($"engine {engine.Name} failed", ex); }
            }
            if (string.Join("|", Status().Values) != before) StatusChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _closer?.Dispose();
        _power.Dispose();
        _wake.Set();
        _soundWake.Set();
        _worker?.Join(3000);
        _soundWorker?.Join(3000);
        _liveMeter.Dispose();
        _overlay.Dispose();
        _fps.Dispose();
        _tdp.Dispose();
        _shader.Dispose();
        _surround.Dispose();
        _frameGen.Dispose();
        _hwinfo.Dispose();
    }
}
