using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Sidebar.Audio;

namespace Sidebar;

/// <summary>
/// Surround, built on the idea of Virtual Surround Host: games play into VB-Audio HiFi-Cable (the Windows default
/// device while surround is on), the engine reads the cable and either renders it binaurally for headphones
/// (HeSuVi impulse responses, the rooms of the Headphone Surround plugin) or sends the channels unchanged to a
/// 5.1 or 7.1 speaker system through ASIO. Only one of the two runs at a time. The real devices are never changed.
/// </summary>
internal sealed class SurroundEngine : IEngine, IDisposable, IDesktopCounterpart
{
    private const float MixGain = 0.354f;   // as in the Headphone Surround plugin
    private const double LfeCutoff = 120;

    private sealed class Config
    {
        public string? HeadphonesDeviceId { get; set; }
        public bool HeadphonesChosen { get; set; }      // chosen in the panel: Windows' earlier default no longer replaces it
        // The chain's format (as in Virtual Surround Host): 0 = keep what Windows has set for Hi-Fi Cable.
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }
        public int BufferSamples { get; set; } = 512;
        public bool VolumeKeys { get; set; } = true;     // volume keys (Hi-Fi Cable's volume) control the headphones
        public bool AutoReconnect { get; set; } = true;  // reopen the chain when a device stops or comes back
        public bool EqEnabled { get; set; }              // AutoEq headphone correction
        public string? EqName { get; set; }
        public string? EqText { get; set; }              // the profile's ParametricEQ.txt (of the active slot)
        // Three memory slots as in Virtual Surround Host; EqName / EqText are the active one.
        public EqSlotData[] EqSlots { get; set; } = [new(), new(), new()];
        public int EqSlot { get; set; }    // capture period in samples; the output and the drift buffer hold two of them
        public string? PreviousDefaultId { get; set; }
        public string? HeardOnId { get; set; } // the Windows device surround plays on: back to it after a crash
        public string? AsioDriver { get; set; }
        // The volume per output (an ASIO driver or a Windows device id) and mode: "<output>|normal", "|virtual", "|speakers".
        public Dictionary<string, float> AsioVolumes { get; set; } = new();
        public Dictionary<string, string> VolumeModes { get; set; } = new(); // the mode each Windows device was last used in
        public bool VolumePerMode { get; set; } // until 2.1.6 Normal and Real Surround shared "|speakers" on ASIO
        // Windows channel order FL FR FC LFE BL BR SL SR (7.1) / FL FR FC LFE SL SR (5.1) -> ASIO output (0-based).
        public int[] Map71 { get; set; } = [0, 1, 2, 3, 6, 7, 4, 5];
        public int[] Map51 { get; set; } = [0, 1, 2, 3, 4, 5];
        // Headphone correction per output (device id): on/off and slot. EqEnabled / EqSlot above are from before.
        public Dictionary<string, EqChoice> EqOutputs { get; set; } = new();
        // The mode each output was last used with: Windows device id -> "normal" / "virtual", "asio:<driver>" -> "5.1" / "7.1".
        public Dictionary<string, string> OutputModes { get; set; } = new();
        public bool OutputModesByHand { get; set; } // 1.8.4: only modes chosen by hand are kept (1.8.3 also stored others)
        public bool EqPerOutput { get; set; }
    }

    private readonly string _configPath = Path.Combine(AppPaths.DataDir, "surround.json");
    private Config _config = new();
    private readonly Dispatcher _audio; // ASIO drivers want one STA thread with a message loop
    private string? _running;           // "headphones|room" or "speakers71" etc.
    private string? _cableOutId;
    private string? _phonesId;          // the headphones the running headphone surround plays on
    private readonly Dictionary<string, List<(int Rate, int Bits)>> _supported = new(); // formats each device can take
    private LoopbackSource? _capture;
    private VolumeFollower? _volume;
    private string? _volumeKey; // AsioVolumes key of the running ASIO chain (null: not an ASIO output)

    /// <summary>A follower for an ASIO output, starting at the volume this output last had in this mode.</summary>
    /// ASIO has no volume of its own, so this is not optional: without it the interface would play at full volume.
    private VolumeFollower? AsioVolume(MMDevice cable, string driver, string mode)
    {
        _volumeKey = driver + "|" + mode;
        return new VolumeFollower(cable.ID, "", _config.AsioVolumes.TryGetValue(_volumeKey, out var v) ? v : null);
    }
    // Every mode (Normal, Virtual Surround, Real Surround) has a volume of its own on every device.
    private const string NormalMode = "normal", VirtualMode = "virtual", RealMode = "speakers";

    /// <summary>A follower for a Windows device, starting at the volume it last had in this mode.</summary>
    private VolumeFollower? DeviceVolume(MMDevice cable, MMDevice device, string mode)
    {
        if (!_config.VolumeKeys) return null;
        var (kept, otherUse) = EnterMode(device, mode);
        _volumeKey = device.ID + "|" + mode;
        return new VolumeFollower(cable.ID, device.ID, kept, otherUse);
    }

    /// <summary>
    /// Normal: Windows plays to the device itself. After another mode it gets back the volume it had in Normal, before
    /// Windows switches to it.
    /// </summary>
    private void NormalVolume(MMDevice device)
    {
        if (!_config.VolumeKeys) return;
        SetNormalVolume(device);
    }

    /// <summary>
    /// The mode is called Stereo, so a device that Real Surround set to 5.1 or 7.1 goes back to two channels. Only when
    /// the mode is changed in Sidebar: a surround system set up in Windows is left alone at the start.
    /// </summary>
    private static void ToStereo(MMDevice device)
    {
        try
        {
            if (device.State != DeviceState.Active || device.AudioClient.MixFormat.Channels <= 2) return;
            var format = PolicyConfig.GetDeviceFormat(device.ID) ?? (device.AudioClient.MixFormat.SampleRate, 24);
            if (PolicyConfig.SetFormat(device.ID, 2, 0x3, format.Rate, format.Bits)) PolicyConfig.SetSpeakerLayout(device.ID, 2, 0x3, format.Rate);
        }
        catch (Exception ex) { Log.Error("[surround] the output could not be set to stereo", ex); }
    }

    private void SetNormalVolume(MMDevice device)
    {
        try
        {
            var (kept, otherUse) = EnterMode(device, NormalMode);
            if (!otherUse) return;
            var volume = device.AudioEndpointVolume;
            var own = volume.MasterVolumeLevelScalar;
            var start = kept ?? Math.Min(own, 0.3f);
            if (Math.Abs(start - own) < 0.005f) return;
            volume.MasterVolumeLevelScalar = start;
            Log.Info($"[volume] {device.FriendlyName} {own * 100:0}% -> {start * 100:0}% (its volume in Stereo)");
        }
        catch (Exception ex) { Log.Once("normal-volume", "[volume] the volume for Normal could not be set: " + ex.Message); }
    }

    /// <summary>The volume kept for this mode, and whether the device was last used in another one.</summary>
    private (float? Kept, bool OtherUse) EnterMode(MMDevice device, string mode)
    {
        _config.VolumeModes.TryGetValue(device.ID, out var before);
        // In Normal the volume keys change the device itself, so what it has now is what was set there.
        if (before == NormalMode && mode != NormalMode)
            try { _config.AsioVolumes[device.ID + "|" + NormalMode] = device.AudioEndpointVolume.MasterVolumeLevelScalar; } catch { }
        if (before != mode) { _config.VolumeModes[device.ID] = mode; SaveConfig(); }
        return (_config.AsioVolumes.TryGetValue(device.ID + "|" + mode, out var v) ? v : null, before is not null && before != mode);
    }

    /// <summary>The volume of the running output is kept as soon as it changes, not only when it stops.</summary>
    private void KeepAsioVolume()
    {
        if (_volumeKey is not { } key || _volume is not { } volume || float.IsNaN(volume.CableVolume)) return;
        // Choosing an output (perhaps by mistake) is not using it: only a volume that was set is kept.
        var known = _config.AsioVolumes.TryGetValue(key, out var old);
        if (!known && float.IsNaN(volume.StartedWith)) return;
        if (Math.Abs((known ? old : volume.StartedWith) - volume.CableVolume) < 0.005f) return;
        _config.AsioVolumes[key] = volume.CableVolume;
        SaveConfig();
    }
    private volatile bool _stopping;   // streams are being stopped on purpose: their "stopped" events are no failures
    private DateTime _lastReconnect;
    private string? _lastStartError;
    // The Output chosen on the Sound page (empty: Sidebar picks, as before).
    private string _device = "", _asio = "";
    /// <summary>The profile's surroundAsio when Real Surround plays on the Windows device in surroundDevice.</summary>
    public const string NoAsio = "none";
    public static bool RealOnWindows(PanelSettings s) => s.Surround && s.SurroundMode.StartsWith("speakers")
        && s.SurroundAsio == NoAsio && s.SurroundDevice != "" && !IsAsio(s.SurroundDevice);
    private string? _normalApplied;      // Normal: the device last made the Windows output
    private string? _waitingFor;         // the chosen output is not connected: its name (surround waits for it)
    private long _switchMark;            // when Sidebar last changed the Windows output itself (or is about to)
    private const int SwitchGraceMs = 4000;

    /// <summary>Sidebar is about to change the Windows output (settings or game changed): no warning meanwhile.</summary>
    public void ExpectSwitch() => Interlocked.Exchange(ref _switchMark, Environment.TickCount64);
    private long _problemSince;

    // An ASIO driver stays installed (and listed) while its interface is unplugged: only opening it shows whether the
    // interface is there. It counts as gone when it could not be opened for a while, longer right after Sidebar's start,
    // when an interface may still be starting up together with the PC.
    private readonly object _asioGate = new();
    private string? _asioFailing;   // the driver that cannot be opened at the moment
    private long _asioFailingSince;
    private bool _asioGone;
    private AsioOut? _openedAsio;   // opened by the check in SwitchCore, taken over by the chain that starts
    private long _asioStalledAt;    // the interface stopped asking for sound while playing (0: it did not)
    private long _startedAt = Environment.TickCount64; // Sidebar's start, or the last time the PC woke up
    private long _asioCheckAt = Environment.TickCount64;
    private System.Threading.Timer? _asioTimer;

    /// <summary>
    /// Devices may be away for a moment without being unplugged: Sidebar is changing the output or a format, or the PC
    /// has just started or woken up.
    /// </summary>
    public bool Unsettled => Switching || Environment.TickCount64 - Interlocked.Read(ref _startedAt) < 60_000;

    /// <summary>
    /// Twice a second. An interface unplugged while it plays: many ASIO drivers report nothing, they just stop asking
    /// for sound (normally they ask every few milliseconds).
    /// </summary>
    private void CheckAsio()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Exchange(ref _asioCheckAt, now) > 10_000)
        {
            // This check itself was away that long: the PC slept. Interfaces need a moment to come back.
            Interlocked.Exchange(ref _startedAt, now);
            if (Volatile.Read(ref _asioRead) < now) Volatile.Write(ref _asioRead, now);
            return;
        }
        if (_stopping || _output is not AsioOut || now - Volatile.Read(ref _asioRead) <= 2000) return;
        Volatile.Write(ref _asioRead, long.MaxValue / 2); // reported once
        Log.Info("[surround] the ASIO interface no longer asks for sound");
        if (!_config.AutoReconnect) { Status = "Audio device stopped (ASIO output)"; return; }
        lock (_asioGate) _asioStalledAt = now - 2000;
        Status = "Reconnecting audio device\u2026";
        _audio.BeginInvoke(() => { _lastReconnect = default; Reconnect(); }); // at once: the silence was the wait
    }

    private static long _asioRead;  // when an ASIO driver last asked for sound

    /// <summary>The driver is installed, but its interface could not be opened for some time.</summary>
    public bool AsioGone(string driver) { lock (_asioGate) return _asioGone && _asioFailing == driver; }

    /// <summary>Forget that an interface was gone: choosing it again tries it again.</summary>
    public void ClearAsioGone() { lock (_asioGate) { _asioFailing = null; _asioGone = false; _asioStalledAt = 0; } }

    /// <summary>Opens the driver for the chain about to start; false if its interface is not there.</summary>
    private bool OpenAsio(string driver)
    {
        CloseDesktop(); // the ASIO Bridge would hold the ASIO driver and play the cable a second time
        var began = Environment.TickCount64; // some drivers take seconds to say that the interface is missing: that counts
        try
        {
            _openedAsio = NewAsio(driver);
            ClearAsioGone();
            Log.Clear("asio-open");
            return true;
        }
        catch (Exception ex)
        {
            Log.Once("asio-open", $"[surround] {driver} could not be opened: interface not connected, or used by another program{(ex.Message == "" ? "" : " (" + ex.Message + ")")}");
            var now = Environment.TickCount64;
            var toldNow = false;
            lock (_asioGate)
            {
                if (_asioFailing != driver) { _asioFailing = driver; _asioFailingSince = _asioStalledAt != 0 ? _asioStalledAt : began; _asioGone = false; }
                var patience = now - Interlocked.Read(ref _startedAt) < 60_000 ? 10_000 : 3_000;
                if (!_asioGone && now - _asioFailingSince >= patience) { _asioGone = true; toldNow = true; }
            }
            // The app changes the profile to another output (ConnectedOutput).
            if (toldNow) ThreadPool.QueueUserWorkItem(_ => DevicesChanged?.Invoke());
            return false;
        }
    }

    /// <summary>"(STOPPED)" in the Output list: see AsioPresence.</summary>
    public AsioPresence Asio { get; }
    private volatile string? _asioInUse; // the driver opened for playing

    /// <summary>Opens a driver to play on it. A check of the Output list under way finishes first.</summary>
    private AsioOut NewAsio(string driver)
    {
        var mine = Monitor.TryEnter(Asio.Gate, 4000);
        try
        {
            var asio = new AsioOut(driver);
            _asioInUse = driver;
            Asio.Set(driver, true);
            return asio;
        }
        catch { Asio.Set(driver, false); throw; }
        finally { if (mine) Monitor.Exit(Asio.Gate); }
    }

    private AsioOut TakeAsio(string driver)
    {
        var asio = _openedAsio ?? NewAsio(driver);
        _openedAsio = null;
        Volatile.Write(ref _asioRead, Environment.TickCount64);
        return asio;
    }
    private bool Switching => _inSwitch || Environment.TickCount64 - Interlocked.Read(ref _switchMark) < SwitchGraceMs;

    // Channel meter: the highest level of every cable channel since the panel last looked (as they arrive, before routing).
    private readonly object _meterLock = new();
    private readonly float[] _peaks = new float[8];
    private readonly float[] _overlayPeaks = new float[8]; // the same for the live meter in the RTSS overlay
    private int _meterChannels;

    // Virtual Surround's gain, before the limiter, for very loud rooms. It
    // changes while the sound plays on.
    private volatile float _roomGain = 1f;
    public void SetRoomGain(int db) => _roomGain = db <= -48 ? 0f : (float)Math.Pow(10, Math.Min(db, 0) / 20.0); // the lowest value is silence

    private void NotePeaks(ReadOnlySpan<float> samples, int frames, int channels, float gain = 1f)
    {
        var n = Math.Min(channels, 8);
        Span<float> local = stackalloc float[8];
        for (var f = 0; f < frames; f++)
            for (var c = 0; c < n; c++)
            {
                var v = Math.Abs(samples[f * channels + c]);
                if (v > local[c]) local[c] = v;
            }
        lock (_meterLock)
            for (var c = 0; c < n; c++) 
            {
                var peak = local[c] * gain;
                if (peak > _peaks[c]) _peaks[c] = peak;
                if (peak > _overlayPeaks[c]) _overlayPeaks[c] = peak;
            }
    }

    /// <summary>
    /// The channel meter for the panel, like Decky Headphone Surround and Live Meter: names in the order
    /// L, R, C, Lfe, Lss, Rss, Lrs, Rrs (Ls, Rs for 5.1) and each channel's peak since the last call. Null while surround is off.
    /// </summary>
    public (string[] Names, float[] Levels)? TakeMeter() => TakeMeter(_peaks);

    /// <summary>The same for the live meter in the RTSS overlay, which looks on its own.</summary>
    public (string[] Names, float[] Levels)? TakeOverlayMeter() => TakeMeter(_overlayPeaks);

    private (string[] Names, float[] Levels)? TakeMeter(float[] from)
    {
        int channels; var peaks = new float[8];
        lock (_meterLock)
        {
            channels = _meterChannels;
            Array.Copy(from, peaks, 8);
            Array.Clear(from);
        }
        if (channels == 0) return null;
        (int Index, string Name)[] order = channels switch
        {
            >= 8 => [(0, "L"), (1, "R"), (2, "C"), (3, "Lfe"), (6, "Lss"), (7, "Rss"), (4, "Lrs"), (5, "Rrs")],
            6 => [(0, "L"), (1, "R"), (2, "C"), (3, "Lfe"), (4, "Ls"), (5, "Rs")],
            2 => [(0, "L"), (1, "R")],
            _ => Enumerable.Range(0, Math.Min(channels, 8)).Select(i => (i, (i + 1).ToString())).ToArray(),
        };
        return (order.Select(o => o.Name).ToArray(), order.Select(o => Math.Min(1f, peaks[o.Index])).ToArray());
    }

    private void StartMeter(int channels)
    {
        lock (_meterLock) { _meterChannels = channels; Array.Clear(_peaks); Array.Clear(_overlayPeaks); }
    }
    private IWavePlayer? _output;
    private DriftBuffer? _buffer;
    private readonly Dictionary<string, Hrir> _hrirCache = new();

    public string Name => "surround";
    public bool Active => _output is not null;
    public string[] DesktopNames { get; } =
        [DesktopCloser.AsioBridge, DesktopCloser.VirtualSurroundHost, DesktopCloser.SkylightHorizon];

    private void CloseDesktop()
    {
        foreach (var name in DesktopNames) DesktopCloser.Close(name);
    }
    /// <summary>
    /// The output check (as in Virtual Surround Host): the current Windows output, and what is wrong with it.
    /// Surround on: games must play to Hi-Fi Cable Input with the right number of channels.
    /// Surround off: Hi-Fi Cable Input must not be the output, or nothing is heard.
    /// </summary>
    public (string Device, string? Problem, string? Fix, bool Switching) OutputStatus()
    {
        var (device, problem, fix) = CheckOutput();
        // An interface that cannot be opened yet: tried for some seconds, then the output is replaced.
        lock (_asioGate) if (_running is not null && _waitingFor is not null && _asioFailing == _waitingFor && !_asioGone) return (device, null, null, true);
        if (problem is null) { _problemSince = 0; return (device, null, null, false); }
        // While Sidebar changes the output, and for 3 s after, what Windows shows is not wrong yet: "Switching ..."
        // instead. A warning only when it really did not work.
        var now = Environment.TickCount64;
        if (Switching) { _problemSince = 0; return (device, null, null, true); }
        if (_problemSince == 0) _problemSince = now;
        if (now - _problemSince < 3000) return (device, null, null, true);
        return (device, problem, fix, false);
    }

    private (string Device, string? Problem, string? Fix) CheckOutput()
    {
        var running = _running;
        try
        {
            using var e = new MMDeviceEnumerator();
            var current = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var isCable = IsCable(current);
            Log.Clear("output-check");
            // The chosen output is not connected: Windows plays as usual until it is; the panel says so itself.
            if (running is not null && _waitingFor is not null) return (current.FriendlyName, null, null);
            if (running is null)
                return isCable
                    ? (current.FriendlyName, "Surround is off, but Windows still plays to Hi-Fi Cable Input: there is no sound", "Use my speakers / headphones")
                    : (current.FriendlyName, null, null);
            if (!isCable || (_cableOutId is not null && current.ID != _cableOutId))
                return (current.FriendlyName, "Wrong Windows output: games must play to Hi-Fi Cable Input for surround", "Use Hi-Fi Cable Input");
            if (Status != "") return (current.FriendlyName, null, null); // surround could not start: its own message says why
            var wanted = ChannelsFor(running);
            var channels = current.AudioClient.MixFormat.Channels;
            if (channels != wanted)
                return (current.FriendlyName, $"Hi-Fi Cable Input is set to {channels} channels; {LayoutName(wanted)} needs {wanted}", $"Set it to {LayoutName(wanted)}");
            return (current.FriendlyName, null, null);
        }
        catch (Exception ex)
        {
            // No output at all (nothing connected) also ends here: logged once, not every second.
            Log.Once("output-check", "[surround] output check failed: " + ex.Message);
            return ("", null, null);
        }
    }

    /// <summary>Fixes what <see cref="OutputStatus"/> found (on the audio thread); done is called afterwards, fixed or not.</summary>
    public void FixOutput(Action? done = null)
    {
        var running = _running;
        _audio.BeginInvoke(() =>
        {
          try
          {
            try
            {
                using var e = new MMDeviceEnumerator();
                if (running is null)
                {
                    // Surround off: back to the device the user had before Hi-Fi Cable (or any other active output).
                    var back = _device != "" ? _device : _config.PreviousDefaultId ?? _config.HeadphonesDeviceId;
                    MMDevice? target = null;
                    if (back is not null) { try { target = e.GetDevice(back); } catch { } }
                    if (target is null || target.State != DeviceState.Active)
                        target = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                            .FirstOrDefault(d => !IsCable(d));
                    if (target is not null && SetOwnDefault(target.ID)) Log.Info($"[surround] output fixed: {target.FriendlyName}");
                    return;
                }
                var cable = _cableOutId is not null ? e.GetDevice(_cableOutId) : Find(e, DataFlow.Render, "Hi-Fi Cable");
                if (cable is null) return;
                var wanted = ChannelsFor(running);
                var mix = cable.AudioClient.MixFormat;
                if (mix.Channels != wanted)
                    PolicyConfig.SetSpeakerLayout(cable.ID, wanted, MaskFor(wanted), mix.SampleRate);
                SetOwnDefault(cable.ID);
                Log.Info("[surround] output fixed: Hi-Fi Cable Input is the Windows output again");
                // A new layout needs the capture to start again.
                if (mix.Channels != wanted) { _running = null; Switch(running, false); }
            }
            catch (Exception ex) { Log.Error("[surround] output could not be fixed", ex); }
          }
          finally { done?.Invoke(); }
        });
    }

    public string Status { get; private set; } = "";
    public string Detail { get; private set; } = "";

    public SurroundEngine()
    {
        LoadConfig();
        Asio = new AsioPresence(() => _asioInUse, () => Switching || DeviceEventWithin(2500), () => DeviceEventWithin(60_000));
        _devicesTimer = new System.Threading.Timer(_ => RefreshDevices(true), null, 0, 3000);
        // Windows tells at once when the output is changed (in Windows) or a device comes or goes.
        try
        {
            _notifyEnumerator = new MMDeviceEnumerator();
            _notify = new DeviceNotifications(this);
            _notifyEnumerator.RegisterEndpointNotificationCallback(_notify);
        }
        catch (Exception ex) { Log.Error("[surround] device notifications could not be set up", ex); }
        _reconnectTimer = new System.Threading.Timer(_ => Watchdog(), null, 5000, 3000);
        _asioTimer = new System.Threading.Timer(_ => CheckAsio(), null, 500, 500);
        Dispatcher? d = null;
        using var ready = new ManualResetEventSlim();
        var t = new Thread(() => { d = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); })
        {
            IsBackground = true,
            Name = "Sidebar.Audio",
        };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait();
        _audio = d!;
    }

    // ---------- rooms ----------

    public static string BundledRoomsDir => Path.Combine(AppContext.BaseDirectory, "engines", "surround", "rooms");
    public static readonly string HeSuViDir = @"C:\Program Files\EqualizerAPO\config\HeSuVi\hrir";
    /// <summary>HeSuVi presets the user imported into Sidebar (works without HeSuVi or Equalizer APO).</summary>
    public static string OwnRoomsDir => Path.Combine(AppPaths.DataDir, "rooms");

    private static readonly Dictionary<string, string> RoomNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Studio Small - WDR Control Room 1"] = "Small Studio",
        ["Studio Medium - WDR Control Room 7"] = "Medium Studio",
        ["Studio Large - WDR Small Broadcast Studio"] = "Large Studio",
        ["Studio TV - TU Ilmenau TV Studio"] = "TV Studio",
        ["Room Listening - University of Salford Listening Room"] = "Listening Room",
        ["Room Audio Lab - University of Rostock Audio Lab"] = "Audio Lab",
        ["Room Conference - TU Ilmenau Conference Room"] = "Conference Room",
        ["Room Lecture Hall - TU Berlin Auditorium 3"] = "Lecture Hall",
        ["No Room - Neumann KU100 (SADIE II D01)"] = "Dry · Neumann KU100",
        ["No Room - KEMAR (SADIE II D02)"] = "Dry · KEMAR",
    };

    /// <summary>The bundled rooms first (in the plugin's order), then every HeSuVi preset found on this PC.</summary>
    /// <summary>The ASIO drivers Windows knows (speaker mode).</summary>
    public static string[] AsioDrivers()
    {
        try { return AsioOut.GetDriverNames(); }
        catch { return []; }
    }

    /// <summary>The ASIO driver speaker mode uses: the chosen one, or the first Windows knows.</summary>
    public string? AsioDriver
    {
        get
        {
            var drivers = AsioDrivers();
            return _config.AsioDriver is { } d && drivers.Contains(d) ? d : drivers.FirstOrDefault();
        }
    }

    /// <summary>Chooses the ASIO driver; running speaker output switches to it at once.</summary>
    public void SetAsioDriver(string name)
    {
        if (!AsioDrivers().Contains(name)) return;
        _audio.BeginInvoke(() =>
        {
            _config.AsioDriver = name;
            SaveConfig();
            Log.Info($"[surround] ASIO driver: {name}");
            var running = _running;
            if (running is not null && running.StartsWith("speakers")) { _running = null; Switch(running, false); }
        });
    }

    // ---------- headphones (as in Virtual Surround Host: the device the headphone mix plays on) ----------

    // The device list is read in the background (every 3 s): reading device names from Windows can take a while
    // and must never hold up the panel. The panel only reads this cache.
    private readonly object _devicesGate = new();
    private List<(string Id, string Name)> _devices = [];
    private bool _devicesKnown;
    private string? _windowsOutput; // the last device Windows played to that is not Hi-Fi Cable

    /// <summary>
    /// The device to use instead of a chosen output that is not connected: the one Windows plays to (or played to
    /// before Hi-Fi Cable), else the one surround last gave back to, else the first there is. Null if there is none.
    /// </summary>
    public string? ReplacementOutput(string? notThis)
    {
        lock (_devicesGate)
        {
            bool There(string? id) => id is not null && id != notThis && _devices.Any(d => d.Id == id);
            foreach (var id in new[] { _windowsOutput, _config.PreviousDefaultId, _config.HeadphonesDeviceId })
                if (There(id)) return id;
            return _devices.Select(d => d.Id).FirstOrDefault(id => id != notThis);
        }
    }

    /// <summary>The mode chosen for this output on the Sound page ("normal" if none).</summary>
    public string ModeOf(string id)
    {
        lock (_config) return (_config.OutputModes ??= new()).TryGetValue(id, out var m) ? m : "normal";
    }   // false until the first look: the panel then says "Looking for devices ..."
    public event Action? DevicesChanged;
    public bool DevicesKnown { get { lock (_devicesGate) return _devicesKnown; } }
    private string? _autoHeadphones;
    private (int Rate, int Bits)? _cableFormat; // Hi-Fi Cable Input's format in Windows (from the background cache) // what Sidebar picks when none is chosen (a device Windows knows as headphones)
    private System.Threading.Timer? _devicesTimer, _reconnectTimer;

    // What is known of a device by its id: its name is slow to read, so after a device came or went only new ones are
    // read. The look every 3 s reads everything again (a renamed device).
    private readonly record struct DeviceInfo(string Name, bool Cable, bool Headphones);
    private readonly Dictionary<string, DeviceInfo> _known = new(); // only inside _refreshGate
    private readonly object _refreshGate = new();                   // one look at a time: an older one never overwrites a newer one
    private long _deviceEventAt = -1_000_000;                       // when Windows last said that a device came or went
    private int _deviceEvents, _followingEvents;

    /// <summary>Windows says that a device came or went: the list is read at once, and a few more times shortly after,
    /// because Windows often tells a moment before the device can be used.</summary>
    private void DeviceEvent()
    {
        Interlocked.Exchange(ref _deviceEventAt, Environment.TickCount64);
        Interlocked.Increment(ref _deviceEvents);
        if (Interlocked.Exchange(ref _followingEvents, 1) == 1) return; // the running round starts again by itself
        new Thread(() =>
        {
            int seen;
            do
            {
                do
                {
                    seen = Volatile.Read(ref _deviceEvents);
                    foreach (var wait in new[] { 0, 100, 200, 400, 800, 1500 })
                    {
                        if (wait > 0) Thread.Sleep(wait);
                        RefreshDevices(false);
                        if (Volatile.Read(ref _deviceEvents) != seen) break; // something new: from the start
                    }
                } while (Volatile.Read(ref _deviceEvents) != seen);
                Interlocked.Exchange(ref _followingEvents, 0);
                Asio.CheckAll(); // perhaps an interface came or went; looked for once the devices have settled
            } while (Volatile.Read(ref _deviceEvents) != seen && Interlocked.Exchange(ref _followingEvents, 1) == 0);
        }) { IsBackground = true, Name = "Sidebar.Devices" }.Start();
    }

    /// <summary>A device came or went a moment ago (milliseconds): no ASIO driver is opened then, that can hold it up.</summary>
    private bool DeviceEventWithin(int ms) => Environment.TickCount64 - Interlocked.Read(ref _deviceEventAt) < ms;

    private void RefreshDevices(bool full)
    {
        // The regular look can wait for the next time.
        if (full) { if (!Monitor.TryEnter(_refreshGate)) return; }
        else Monitor.Enter(_refreshGate);
        try
        {
            using var e = new MMDeviceEnumerator();
            if (full) _known.Clear();
            var list = new List<(string Id, DeviceInfo Info)>();
            foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                var id = d.ID;
                if (!_known.TryGetValue(id, out var info)) _known[id] = info = new(d.FriendlyName, IsCable(d), IsHeadphones(d));
                list.Add((id, info));
            }
            var devices = list.Where(d => !d.Info.Cable).Select(d => (d.Id, d.Info.Name)).ToList();
            var auto = list.Where(d => !d.Info.Cable && d.Info.Headphones).Select(d => d.Id).FirstOrDefault() ?? devices.Select(d => d.Id).FirstOrDefault();
            string? windowsOutput = null;
            try
            {
                var id = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
                if (devices.Any(d => d.Id == id)) windowsOutput = id;
            }
            catch { }
            // The format Hi-Fi Cable Input runs at in Windows now: the panel shows these numbers.
            var cable = list.Where(d => d.Info.Cable).Select(d => d.Id).FirstOrDefault();
            var cableFormat = cable is null ? null : PolicyConfig.GetDeviceFormat(cable);
            bool first, start;
            string[] came, went;
            lock (_devicesGate)
            {
                start = !_devicesKnown;
                first = start || !_devices.SequenceEqual(devices);
                came = devices.Where(d => _devices.All(o => o.Id != d.Id)).Select(d => d.Name).ToArray();
                went = _devices.Where(o => devices.All(d => d.Id != o.Id)).Select(o => o.Name).ToArray();
                _devices = devices; _autoHeadphones = auto; _cableFormat = cableFormat; _devicesKnown = true;
                if (windowsOutput is not null) _windowsOutput = windowsOutput;
            }
            Log.Clear("devices");
            if (!first) return;
            if (!start && (came.Length > 0 || went.Length > 0))
            {
                var after = Environment.TickCount64 - Interlocked.Read(ref _deviceEventAt);
                Log.Info($"[surround] devices:{(came.Length > 0 ? " + " + string.Join(", ", came) : "")}{(went.Length > 0 ? " - " + string.Join(", ", went) : "")}"
                    + (after < 10_000 ? $" ({after} ms after Windows reported it)" : " (found by the regular look)"));
            }
            if (start) Asio.CheckAll();
            DevicesChanged?.Invoke(); // the panel shows the list at once (also right after the start)
        }
        catch (Exception ex) { Log.Once("devices", "[surround] playback devices could not be listed: " + ex.Message); }
        finally { Monitor.Exit(_refreshGate); }
    }

    /// <summary>Every active playback device except Hi-Fi Cable itself (from the background cache).</summary>
    public List<(string Id, string Name)> HeadphoneDevices()
    {
        lock (_devicesGate) return [.. _devices];
    }

    /// <summary>The device headphone surround plays on: the chosen one, else the one Sidebar would pick.</summary>
    public string? HeadphonesDevice
    {
        get
        {
            lock (_devicesGate)
                return _config.HeadphonesDeviceId is { } id && _devices.Any(d => d.Id == id) ? id : _autoHeadphones;
        }
    }

    /// <summary>Chooses the headphones; running headphone surround switches to them (on the audio thread, never waited for).</summary>
    public void SetHeadphonesDevice(string id)
    {
        var device = HeadphoneDevices().FirstOrDefault(d => d.Id == id);
        if (device.Id is null) return;
        _audio.BeginInvoke(() =>
        {
            _config.HeadphonesDeviceId = id;
            _config.HeadphonesChosen = true;
            SaveConfig();
            Log.Info($"[surround] headphones: {device.Name}");
            var running = _running;
            if (running is not null && running.StartsWith("headphones")) { _running = null; Switch(running, false); }
        });
    }

    // ---------- auto-reconnect (as in Virtual Surround Host) ----------

    /// <summary>A stream stopped by itself (device removed, format changed, driver reset): reopened after a moment.</summary>
    private void StreamFailed(string what, Exception ex)
    {
        if (_stopping) return;
        Log.Error($"[surround] {what} stopped", ex);
        if (!_config.AutoReconnect) { Status = $"Audio device stopped ({what})"; return; }
        Status = "Reconnecting audio device\u2026";
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(2000); _audio.BeginInvoke(Reconnect); });
    }

    /// <summary>
    /// Every 3 s: surround is wanted but not playing (a device was missing or stopped): reopen it, at most every 5 s.
    /// A device that is not there simply gets opened when it appears.
    /// </summary>
    private bool _goneNotified;
    private volatile string? _goneDevice;
    private string? _goneCandidate;

    /// <summary>The chosen output that the engine found not connected (checked live, in the background), or null.</summary>
    public string? GoneDevice => _goneDevice;

    private void Watchdog()
    {
        if (_stopping) return;
        // The chosen output went away (unplugged): the app picks another one for the profile and applies it.
        var last = _lastSettings;
        var seen = last is not null && ChosenOutputGone(last); // asked live
        // Surround was waiting for its output, and it is there (it was only away for a moment): start it now.
        if (_waitingFor is not null && last is not null && !seen && _running is not null)
        {
            _audio.BeginInvoke(() => { _lastReconnect = default; Reconnect(); });
            return;
        }
        // Gone only when two checks in a row (3 s apart) find it gone: Windows reports a device as not active for a
        // moment while its format is changed.
        var id = seen && last is not null ? (last.Surround && last.SurroundMode.StartsWith("speakers") && !RealOnWindows(last) ? last.SurroundAsio : last.SurroundDevice) : null;
        var gone = id is not null && id == _goneCandidate;
        _goneCandidate = id;
        _goneDevice = gone ? id : null;
        if (gone != _goneNotified)
        {
            _goneNotified = gone; // told once per change, not every 3 s
            if (gone) { DevicesChanged?.Invoke(); return; }
        }
        if (gone) return;
        if (_running is null) return;
        if (!_config.AutoReconnect) return;
        if (_output is not null && _output.PlaybackState == PlaybackState.Playing) return;
        _audio.BeginInvoke(Reconnect);
    }

    private void Reconnect()
    {
        var running = _running;
        if (running is null || DateTime.UtcNow - _lastReconnect < TimeSpan.FromSeconds(5)) return;
        if (_output is not null && _output.PlaybackState == PlaybackState.Playing && Status == "") return;
        _lastReconnect = DateTime.UtcNow;
        Log.Once("reconnect", "[surround] reconnecting (again every 5 s until it works, logged once)");
        _running = null;
        // Quiet: a retry every few seconds kept the panel at "Switching ..." for good.
        _inSwitch = true;
        try { SwitchCore(running, false); }
        finally { _inSwitch = false; }
    }

    public sealed class EqSlotData
    {
        public string? Name { get; set; }
        public string? Text { get; set; }
    }

    // ---------- settings of the chain (volume keys, auto-reconnect, headphone correction) ----------

    // The headphone correction belongs to the output: each device has its own on/off and its own slot (the three
    // slots with the AutoEq profiles are shared). A device used for the first time starts with the correction off.
    public sealed class EqChoice
    {
        public bool Enabled { get; set; }
        public int Slot { get; set; }
    }

    /// <summary>The output the correction is for: the device headphone surround plays on (or would play on).</summary>
    private string? EqKey => _phonesId ?? (_device != "" ? _device : HeadphonesDevice);

    private EqChoice Choice(string? key)
    {
        _config.EqOutputs ??= new();
        if (key is null) return new EqChoice();
        if (!_config.EqOutputs.TryGetValue(key, out var c)) _config.EqOutputs[key] = c = new EqChoice();
        c.Slot = Math.Clamp(c.Slot, 0, 2);
        return c;
    }

    public (bool VolumeKeys, bool AutoReconnect, bool EqEnabled, string? EqName, int EqSlot, string?[] EqSlotNames) Options
    {
        get
        {
            EnsureSlots();
            var key = EqKey;
            var c = key is not null && _config.EqOutputs.TryGetValue(key, out var found) ? found : new EqChoice();
            var slot = Math.Clamp(c.Slot, 0, 2);
            var data = _config.EqSlots[slot];
            return (_config.VolumeKeys, _config.AutoReconnect, c.Enabled && data.Text is not null, data.Name, slot,
                    _config.EqSlots.Select(s => s.Name).ToArray());
        }
    }

    /// <summary>
    /// Three slots; a profile from before the slots goes into slot 1. A correction from before it was per output
    /// stays on for the headphones it was used with.
    /// </summary>
    private void EnsureSlots()
    {
        if (_config.EqSlots is not { Length: 3 })
        {
            var old = _config.EqSlots ?? [];
            _config.EqSlots = Enumerable.Range(0, 3).Select(i => i < old.Length && old[i] is not null ? old[i] : new EqSlotData()).ToArray();
        }
        _config.EqSlot = Math.Clamp(_config.EqSlot, 0, 2);
        if (_config.EqText is not null && _config.EqSlots.All(s => s.Text is null))
            _config.EqSlots[_config.EqSlot] = new EqSlotData { Name = _config.EqName, Text = _config.EqText };
        _config.EqOutputs ??= new();
        if (!_config.EqPerOutput)
        {
            _config.EqPerOutput = true;
            if (_config.HeadphonesDeviceId is { } id)
                _config.EqOutputs[id] = new EqChoice { Enabled = _config.EqEnabled, Slot = _config.EqSlot };
        }
    }

    /// <summary>Makes one of the three slots the current output's (an empty slot turns its correction off).</summary>
    /// <summary>The mode each output was last used with (for the Sound page: choosing an output brings its mode back).</summary>
    public Dictionary<string, string> OutputModes
    {
        get
        {
            lock (_config)
            {
                _config.OutputModes ??= new();
                if (!_config.OutputModesByHand)
                {
                    // Modes stored by 1.8.3 were partly taken over from another output: every output starts at Normal.
                    _config.OutputModesByHand = true;
                    _config.OutputModes.Clear();
                    _audio.BeginInvoke(SaveConfig);
                }
                return new(_config.OutputModes);
            }
        }
    }

    public void SetOutputMode(string output, string mode)
    {
        if (output.Length is 0 or > 300 || mode is not ("normal" or "virtual" or "5.1" or "7.1")) return;
        _audio.BeginInvoke(() =>
        {
            lock (_config)
            {
                _config.OutputModes ??= new();
                if (_config.OutputModes.TryGetValue(output, out var old) && old == mode) return;
                _config.OutputModes[output] = mode;
            }
            SaveConfig();
        });
    }

    public void SetEqSlot(int slot) => _audio.BeginInvoke(() =>
    {
        EnsureSlots();
        var key = EqKey;
        if (key is null) return;
        var c = Choice(key);
        slot = Math.Clamp(slot, 0, 2);
        if (slot == c.Slot) return;
        c.Slot = slot;
        var data = _config.EqSlots[slot];
        c.Enabled = data.Text is not null;
        SaveConfig();
        Log.Info($"[surround] headphone correction slot {slot + 1}: {data.Name ?? "empty"}");
        RestartRunning();
    });

    public void SetOption(string name, bool on) => _audio.BeginInvoke(() =>
    {
        switch (name)
        {
            case "volumeKeys": _config.VolumeKeys = on; break;
            case "autoReconnect": _config.AutoReconnect = on; break;
            case "eq":
            {
                EnsureSlots();
                var key = EqKey;
                if (key is null) return;
                var c = Choice(key);
                c.Enabled = on && _config.EqSlots[c.Slot].Text is not null;
                break;
            }
            default: return;
        }
        SaveConfig();
        Log.Info($"[surround] {name}: {(on ? "on" : "off")}");
        if (name != "autoReconnect") RestartRunning();
    });

    /// <summary>Puts an AutoEq profile (ParametricEQ.txt) into the current output's slot and turns its correction on.</summary>
    public bool SetEqProfile(string name, string text)
    {
        if (EqProfile.Parse(text).IsEmpty) return false;
        _audio.BeginInvoke(() =>
        {
            EnsureSlots();
            var key = EqKey;
            if (key is null) return;
            var c = Choice(key);
            c.Enabled = true;
            _config.EqSlots[c.Slot] = new EqSlotData { Name = name, Text = text };
            SaveConfig();
            Log.Info($"[surround] headphone correction: {name}");
            RestartRunning();
        });
        return true;
    }

    private void RestartRunning()
    {
        var running = _running;
        if (running is not null) { _running = null; Switch(running, false); }
    }

    // ---------- the chain's format ----------

    private static string Format((int Rate, int Bits) f) => $"{f.Rate / 1000.0:0.#} kHz / {f.Bits} bit";

    /// <summary>
    /// Checks that every part of the running chain has the same format: Hi-Fi Cable Input (games play into it, Sidebar
    /// takes the sound from it by loopback) and, for headphones, the headphones; and that it is the format chosen on
    /// the Sound page. Null when all is well, else what differs and which formats all of them can take.
    /// Called once a second while the panel is open, so a change in the Windows sound settings is noticed too.
    /// </summary>
    public string? ChainProblem()
    {
        if (_running is null || _cableOutId is null) return null;
        try
        {
            using var e = new MMDeviceEnumerator();
            var parts = new List<(string Name, MMDevice Device, int Channels)>();
            var cableOut = e.GetDevice(_cableOutId);
            parts.Add(("Hi-Fi Cable Input", cableOut, cableOut.AudioClient.MixFormat.Channels));
            if (_phonesId is not null) { var p = e.GetDevice(_phonesId); parts.Add((p.FriendlyName, p, 2)); }

            var formats = parts.Select(x => (x.Name, Format: PolicyConfig.GetDeviceFormat(x.Device.ID))).ToList();
            var want = (_config.SampleRate, _config.BitDepth);
            var differ = formats.Select(f => f.Format).Distinct().Count() > 1;
            var notChosen = formats.Where(f => f.Format is { } x && ((want.SampleRate > 0 && x.Rate != want.SampleRate) || (want.BitDepth > 0 && x.Bits != want.BitDepth))).ToList();
            if (!differ && notChosen.Count == 0) return null;

            var text = new System.Text.StringBuilder();
            if (notChosen.Count > 0)
            {
                var chosen = $"{(want.SampleRate > 0 ? want.SampleRate / 1000.0 + " kHz" : "")}{(want.SampleRate > 0 && want.BitDepth > 0 ? " / " : "")}{(want.BitDepth > 0 ? want.BitDepth + " bit" : "")}";
                text.Append($"{chosen} is not possible for {string.Join(" and ", notChosen.Select(f => f.Name))}. ");
            }
            text.Append("Now: ").Append(string.Join(", ", formats.Select(f => $"{f.Name} {(f.Format is { } x ? Format(x) : "?")}"))).Append(". ");
            List<(int Rate, int Bits)>? common = null;
            foreach (var part in parts)
            {
                var supported = Supported(part.Device, part.Channels);
                common = common is null ? supported : common.Intersect(supported).ToList();
            }
            text.Append(common is { Count: > 0 }
                ? "All of them can take: " + string.Join(", ", common.GroupBy(f => f.Rate).OrderBy(g => g.Key)
                    .Select(g => $"{g.Key / 1000.0:0.#} kHz ({string.Join("/", g.Select(f => f.Bits).OrderBy(b => b))} bit)"))
                : "They have no format in common: choose other headphones or set the formats in the Windows sound settings.");
            return text.ToString();
        }
        catch (Exception ex)
        {
            Log.Once("chain", "[surround] chain check failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>The formats a device offers (as the Windows sound settings list them: what it takes in exclusive mode).</summary>
    private List<(int Rate, int Bits)> Supported(MMDevice device, int channels)
    {
        var key = device.ID + "|" + channels;
        if (_supported.TryGetValue(key, out var known)) return known;
        var list = new List<(int Rate, int Bits)>();
        try
        {
            var client = device.AudioClient;
            foreach (var rate in new[] { 44100, 48000, 96000, 192000 })
                foreach (var bits in new[] { 16, 24, 32 })
                {
                    try { if (client.IsFormatSupported(AudioClientShareMode.Exclusive, new WaveFormatExtensible(rate, bits, channels))) list.Add((rate, bits)); }
                    catch { }
                }
        }
        catch (Exception ex) { Log.Error($"[surround] formats of {device.FriendlyName} could not be read", ex); }
        return _supported[key] = list;
    }

    /// <summary>Sets the whole chain again (the chosen format, or the cable's format for the headphones).</summary>
    public void FixChain() => _audio.BeginInvoke(() =>
    {
        var running = _running;
        if (running is not null) { _running = null; Switch(running, false); }
    });

    public (int Rate, int Bits, int BufferSamples) ChainFormat => (_config.SampleRate, _config.BitDepth, _config.BufferSamples);

    /// <summary>The format Hi-Fi Cable Input has in Windows now (null if not known yet or no cable).</summary>
    public (int Rate, int Bits)? CableFormat { get { lock (_devicesGate) return _cableFormat; } }

    /// <summary>The buffer as a time at the chain's rate, for WASAPI (which takes milliseconds), at least 1 ms.</summary>
    private int BufferMs(int rate) => Math.Max(1, (int)Math.Ceiling(Math.Clamp(_config.BufferSamples, 64, 1024) * 1000.0 / Math.Max(rate, 8000)));

    /// <summary>Sample rate and bit depth of the cable (0 = keep Windows' setting) and the buffer; running surround restarts with them.</summary>
    public void SetChainFormat(int rate, int bits, int bufferSamples)
    {
        if (rate is not (0 or (>= 8000 and <= 384000)) || bits is not (0 or 16 or 24 or 32) || bufferSamples is not (64 or 128 or 256 or 512 or 1024)) return;
        _audio.BeginInvoke(() =>
        {
            if (_config.SampleRate == rate && _config.BitDepth == bits && _config.BufferSamples == bufferSamples) return;
            _config.SampleRate = rate;
            _config.BitDepth = bits;
            _config.BufferSamples = bufferSamples;
            SaveConfig();
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(500); RefreshDevices(false); });
            Log.Info($"[surround] chain: {(rate == 0 ? "Windows' rate" : rate + " Hz")}, {(bits == 0 ? "Windows' bit depth" : bits + " bit")}, buffer {bufferSamples} samples");
            var running = _running;
            if (running is not null) { _running = null; Switch(running, false); }
        });
    }

    public static List<(string Id, string Name)> Rooms()
    {
        var list = new List<(string, string)>();
        foreach (var (stem, name) in RoomNames)
            if (File.Exists(Path.Combine(BundledRoomsDir, stem + ".wav"))) list.Add((stem, name));
        try
        {
            if (Directory.Exists(OwnRoomsDir))
                foreach (var f in Directory.EnumerateFiles(OwnRoomsDir, "*.wav").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    list.Add(("own:" + Path.GetFileName(f), "Own · " + Path.GetFileNameWithoutExtension(f)));
        }
        catch { }
        try
        {
            if (Directory.Exists(HeSuViDir))
                foreach (var f in Directory.EnumerateFiles(HeSuViDir, "*.wav").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    list.Add(("hesuvi:" + Path.GetFileName(f), "HeSuVi · " + Path.GetFileNameWithoutExtension(f)));
        }
        catch { }
        return list;
    }

    private static string? RoomPath(string id)
    {
        if (id.StartsWith("hesuvi:"))
        {
            var name = Path.GetFileName(id["hesuvi:".Length..]); // never a path from outside the folder
            var p = Path.Combine(HeSuViDir, name);
            return File.Exists(p) ? p : null;
        }
        if (id.StartsWith("own:"))
        {
            var p = Path.Combine(OwnRoomsDir, Path.GetFileName(id["own:".Length..]));
            return File.Exists(p) ? p : null;
        }
        var bundled = Path.Combine(BundledRoomsDir, Path.GetFileName(id) + ".wav");
        return File.Exists(bundled) ? bundled : null;
    }

    /// <summary>
    /// Imports HeSuVi presets (.wav with 7 or 14 channels, as in HeSuVi's hrir folder). Each file is checked by loading
    /// it once; files that are not HeSuVi presets are skipped. Returns the id of the last imported preset and the
    /// names of the skipped files.
    /// </summary>
    public static (string? LastId, List<string> Skipped) ImportRooms(IEnumerable<string> files)
    {
        string? last = null;
        var skipped = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            try
            {
                if (!name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("not a .wav file");
                Hrir.Load(file, 48000); // throws for anything that is not a HeSuVi preset
                Directory.CreateDirectory(OwnRoomsDir);
                var target = Path.Combine(OwnRoomsDir, name);
                File.Copy(file, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow); // a preset imported again under the same name is loaded fresh
                last = "own:" + name;
                Log.Info($"[surround] imported HeSuVi preset {name}");
            }
            catch (Exception ex)
            {
                skipped.Add(name);
                Log.Error($"[surround] {name} is not a HeSuVi preset", ex);
            }
        }
        return (last, skipped);
    }

    /// <summary>Removes an imported preset (only those: the bundled rooms and HeSuVi's own folder stay).</summary>
    public static bool RemoveRoom(string id)
    {
        if (!id.StartsWith("own:")) return false;
        var path = RoomPath(id);
        if (path is null) return false;
        try { File.Delete(path); Log.Info($"[surround] removed imported preset {Path.GetFileName(path)}"); return true; }
        catch (Exception ex) { Log.Error("[surround] imported preset could not be removed", ex); return false; }
    }

    // ---------- applying ----------

    // ---------- Live Meter ----------
    // While Virtual Surround Host runs, it tells Live Meter its channel routing and the device it records: a small
    // text file in its user folder, refreshed every two seconds and deleted when it ends (Live Meter takes a file
    // older than a few seconds for "not running"). Sidebar's surround does the same, so Live Meter labels the
    // channels right (Side/Rear swapped or not). Sidebar closes Virtual Surround Host while its surround runs, so
    // the two never write the file at the same time. The line "name=Sidebar" makes Live Meter (1.1.6 or newer) say
    // "Sidebar: ..." rather than "VSH: ...".
    private static readonly string VshStatusFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Virtual Surround Host", "status.txt");
    private System.Threading.Timer? _statusTimer;
    private bool _statusWritten;
    private string? _cableName;

    /// <summary>
    /// The restart notice is about the game that was running when the speaker layout changed: once its window is gone
    /// (closed or restarted) or another game runs, it is done. Switching to the desktop while it still runs keeps it.
    /// </summary>
    private void ClearRestartNotice(GameInfo? game)
    {
        if (Status != RestartNotice) return;
        var was = _restartFor;
        var closed = was is null || !Native.IsWindow(was.Window);
        var other = game is not null && was is not null && game.Window != was.Window;
        if (!closed && !other) return;
        Status = "";
        _restartFor = null;
    }

    private volatile string? _playsTo; // the device the sound goes to, for Live Meter (1.2.0 or newer)

    /// <summary>What Live Meter shows of Sidebar's sound: the measured device, where it plays to and the channel routing.</summary>
    public (string Device, string Output, string Routing) LiveMeterLabels()
    {
        var running = _running ?? "";
        return (_cableName ?? "Hi-Fi Cable Input", _playsTo ?? "", running.Contains("|map:") ? "Sidebar: Custom routing"
            : running.EndsWith("|swap") ? "Sidebar: Side/Rear swapped" : "Sidebar: Standard routing");
    }

    private void PublishStatus()
    {
        ClearRestartNotice(_lastGame); // checked every 2 s: a closed game window is not reported as a game change
        try
        {
            var running = _running;
            if (running is null || !Active)
            {
                if (_statusWritten) { File.Delete(VshStatusFile); _statusWritten = false; }
                return;
            }
            if (_cableName is null)
            {
                using var e = new MMDeviceEnumerator();
                _cableName = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).FirstOrDefault(IsCable)?.FriendlyName;
            }
            // "name=Sidebar": Live Meter (1.1.6 or newer) then says "Sidebar: ..." instead of "VSH: ...".
            var text = $"routing={(running.Contains("|map:") ? "custom" : running.EndsWith("|swap") ? "swapped" : "standard")}\ndevice={_cableName ?? "Hi-Fi Cable Input"}\nname=Sidebar\n"
                + (_playsTo is { Length: > 0 } output ? $"output={output}\n" : "");
            Directory.CreateDirectory(Path.GetDirectoryName(VshStatusFile)!);
            if (File.Exists(VshStatusFile) && File.ReadAllText(VshStatusFile) == text) File.SetLastWriteTime(VshStatusFile, DateTime.Now);
            else File.WriteAllText(VshStatusFile, text);
            _statusWritten = true;
        }
        catch (Exception ex) { Log.Once("status-file", "[surround] status for Live Meter could not be written: " + ex.Message); }
    }

    // The settings last applied: the watchdog applies them again when the chosen output comes or goes.
    private readonly object _applyGate = new();
    private GameInfo? _lastGame;
    private PanelSettings? _lastSettings;
    private const string RestartNotice = "Restart the game so it uses the new speaker layout";
    /// <summary>The game that was running when the speaker layout changed: the restart notice is about it only.</summary>
    private GameInfo? _restartFor;

    /// <summary>"Bose ... is not connected: playing on Internal Speakers", or "" (shown on the Sound page, no warning).</summary>

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        lock (_applyGate)
        {
            _lastGame = game;
            _lastSettings = settings;
            ClearRestartNotice(game);
            // On the audio thread as a whole: a reconnect running at the same moment sets _running when it ends, so
            // looking at _running from here could miss it, and the old output came back after the new one was chosen.
            // (A missing output is replaced in the profile by the app, see ConnectedOutput.)
            _audio.Invoke(() => ApplyConnected(game, settings));
        }
    }

    /// <summary>A custom channel routing ("0,1,2,3,6,7,4,5"): one cable channel or -1 for each speaker; null if it is not one.</summary>
    public static int[]? ParseMap(string? text, int channels = 8)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 40) return null;
        var parts = text.Split(',');
        var map = new int[channels];
        if (parts.Length != channels) return null;
        for (var i = 0; i < channels; i++)
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out map[i]) || map[i] < -1 || map[i] >= channels) return null;
        return map;
    }

    // The routing of 7.1: the cable channel of L, R, C, LFE, side L, side R, rear L, rear R.
    private static readonly int[] StandardMap = [0, 1, 2, 3, 6, 7, 4, 5], SwappedMap = [0, 1, 2, 3, 4, 5, 6, 7];

    private void ApplyConnected(GameInfo? game, PanelSettings settings)
    {
        _statusTimer ??= new System.Threading.Timer(_ => { PublishStatus(); if (_volumeKey is not null) _audio.BeginInvoke(KeepAsioVolume); }, null, 0, 2000);
        SetRoomGain(int.TryParse(settings.SurroundGain, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var gainDb) ? gainDb : 0);
        var want = !settings.Surround ? null
            : settings.SurroundMode == "passthrough" ? "passthrough" // Normal through an ASIO output
            : settings.SurroundMode == "headphones" ? "headphones|" + settings.SurroundRoom
            : settings.SurroundMode == "speakers71" ? "speakers71|" + settings.SpeakerOrder
            : settings.SurroundMode;
        // Side/Rear swap (7.1 only: 5.1 has one pair of surround channels).
        // A custom routing takes the place of the swap.
        if (want is not null && settings.SurroundMode is "headphones" or "speakers71")
            want += ParseMap(settings.SurroundMap) is { } map ? "|map:" + string.Join(",", map) : settings.SwapSideRear ? "|swap" : "";
        // 5.1 and stereo through ASIO have their own routing.
        else if (want is not null && settings.SurroundMode == "speakers51" && ParseMap(settings.SurroundMap51, 6) is { } map51)
            want += "|map:" + string.Join(",", map51);
        else if (want is not null && settings.SurroundMode == "passthrough" && ParseMap(settings.SurroundMapStereo, 2) is { } map2)
            want += "|map:" + string.Join(",", map2);
        var device = settings.SurroundDevice ?? "";
        var asio = settings.SurroundAsio ?? "";
        var outputChanged = device != _device || asio != _asio;
        _device = device;
        _asio = asio;
        if (want is null)
        {
            // Normal: Windows plays to the chosen device (set when the choice or the profile changes, never forced
            // again: a device chosen in Windows afterwards stays).
            if (_running is not null)
            {
                _normalApplied = device;
                _audio.Invoke(() => Switch(null, game is not null));
                // Checked once more (with retries): Windows may have refused the switch for a moment.
                if (device != "") _audio.BeginInvoke(() => UseDevice(device));
                return;
            }
            if (device != "" && device != _normalApplied)
            {
                _normalApplied = device;
                _audio.Invoke(() => UseDevice(device));
            }
            _normalApplied = device;
            return;
        }
        _normalApplied = null;
        if (want == _running && !outputChanged) return;
        _audio.Invoke(() =>
        {
            // Only other channels: exchanged while the sound plays on. Everything else starts the chain again.
            if (!outputChanged && Reroute(want)) return;
            _running = null;
            Switch(want, game is not null);
        });
    }

    // Gives the running chain another routing; set by the Start methods, gone when the chain stops.
    private Action<int[]>? _reroute;

    private bool Reroute(string want)
    {
        if (_running is not { } running || _reroute is not { } reroute || _output is null || _capture is null || _waitingFor is not null
            || WithoutRouting(running) != WithoutRouting(want)) return false;
        reroute(RoutingOf(want));
        _running = want;
        Log.Info($"[surround] {want} (channels only, the sound plays on)");
        return true;
    }

    /// <summary>What is to run, without its channel routing ("|swap" or "|map:...", always at the end).</summary>
    private static string WithoutRouting(string want)
    {
        if (want.EndsWith("|swap")) return want[..^"|swap".Length];
        var at = want.LastIndexOf("|map:", StringComparison.Ordinal);
        return at > 0 && ParseMap(want[(at + 5)..], ChannelsFor(want)) is not null ? want[..at] : want;
    }

    /// <summary>The cable channel of every speaker of the format that is to run.</summary>
    private static int[] RoutingOf(string want)
    {
        var channels = ChannelsFor(want);
        var at = want.LastIndexOf("|map:", StringComparison.Ordinal);
        if (at > 0 && ParseMap(want[(at + 5)..], channels) is { } custom) return custom;
        return channels < 8 ? Enumerable.Range(0, channels).ToArray() : want.EndsWith("|swap") ? SwappedMap : StandardMap;
    }

    // ---------- the Windows output, changed in Windows ----------

    private MMDeviceEnumerator? _notifyEnumerator;
    private DeviceNotifications? _notify;

    /// <summary>
    /// The output was changed in Windows (not by Sidebar): the device id, and whether it is Hi-Fi Cable. Not raised
    /// while Sidebar changes the output itself (the same grace as for the output warning).
    /// </summary>
    public event Action<string, bool, string>? WindowsOutputChanged;

    private sealed class DeviceNotifications(SurroundEngine owner) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow != DataFlow.Render || role != Role.Multimedia || string.IsNullOrEmpty(defaultDeviceId)) return;
            ThreadPool.QueueUserWorkItem(_ => owner.DefaultChanged(defaultDeviceId));
        }
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.DeviceEvent();
        public void OnDeviceAdded(string pwstrDeviceId) => owner.DeviceEvent();
        public void OnDeviceRemoved(string deviceId) => owner.DeviceEvent();
        public void OnPropertyValueChanged(string pwstrDeviceId, NAudio.CoreAudioApi.PropertyKey key) { }
    }

    // Sidebar's own changes of the Windows output: the device it set last. When Windows reports exactly that
    // device, it was Sidebar; any other device was chosen by the user (or another program).
    private readonly object _ownGate = new();
    private string? _ownDefault;
    private long _ownDefaultAt;

    /// <summary>Is this device already the Windows output for everything SetDefault sets?</summary>
    private static bool IsDefaultEverywhere(MMDeviceEnumerator e, string id)
    {
        try { return new[] { Role.Console, Role.Multimedia, Role.Communications }.All(r => e.GetDefaultAudioEndpoint(DataFlow.Render, r).ID == id); }
        catch { return false; }
    }

    private bool SetOwnDefault(string id)
    {
        lock (_ownGate) { _ownDefault = id; _ownDefaultAt = Environment.TickCount64; }
        ExpectSwitch();
        return PolicyConfig.SetDefault(id);
    }

    private void DefaultChanged(string id) => DefaultChanged(id, 1);

    private void DefaultChanged(string id, int attempt)
    {
        bool own;
        lock (_ownGate) own = id == _ownDefault && Environment.TickCount64 - _ownDefaultAt < 15000;
        string name;
        bool cable;
        try { using var e = new MMDeviceEnumerator(); var d = e.GetDevice(id); cable = IsCable(d); name = d.FriendlyName; }
        catch
        {
            // Windows busy for a moment: looked at again (up to 3 times), so the change is not lost.
            if (attempt < 3) ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(500); DefaultChanged(id, attempt + 1); });
            return;
        }
        if (own)
        {
            Log.Info($"[surround] Windows output is now {name} (set by Sidebar)");
            return;
        }
        Log.Info($"[surround] Windows output is now {name} (chosen in Windows)");
        // At once, with what Windows reported: reading the whole device list can take seconds while Windows is
        // switching devices, so it is refreshed afterwards and nothing waits for it.
        WindowsOutputChanged?.Invoke(id, cable, name);
        ThreadPool.QueueUserWorkItem(_ => RefreshDevices(false));
    }

    /// <summary>Makes this device the Windows output (Normal), as Sidebar's own change.</summary>
    public void SetWindowsOutput(string id) => _audio.BeginInvoke(() => { _normalApplied = id; UseDevice(id); });

    /// <summary>Normal: makes the chosen device the Windows output (if it is connected).</summary>
    private void UseDevice(string id) => UseDevice(id, 1);

    // Windows can be busy for a moment while it changes devices: a failed attempt is tried again (3 in all, 1 s apart),
    // so a chosen output is never left unset because of one bad moment.
    private void UseDevice(string id, int attempt)
    {
        var retry = false;
        try
        {
            using var e = new MMDeviceEnumerator();
            var d = e.GetDevice(id);
            if (d.State != DeviceState.Active || IsCable(d)) { Log.Info("[surround] normal: the chosen output is not connected"); return; }
            var current = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (current.ID == d.ID) { NormalVolume(d); return; }
            SwitchState?.Invoke(true);
            try
            {
                NormalVolume(d);
                if (SetOwnDefault(d.ID)) Log.Info($"[surround] normal: Windows plays to {d.FriendlyName}");
                else retry = true;
            }
            finally { SwitchState?.Invoke(false); }
        }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070490) { Log.Info("[surround] normal: the chosen output is not connected"); }
        catch (Exception ex) { retry = true; if (attempt == 3) Log.Error("[surround] output could not be set", ex); }
        if (retry && attempt < 3 && _normalApplied == id)
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(1000); _audio.BeginInvoke(() => { if (_normalApplied == id && _running is null) UseDevice(id, attempt + 1); }); });
    }

    /// <summary>The chosen output was there but is not any more (unplugged while in use).</summary>
    private bool ChosenOutputGone(PanelSettings s)
    {
        if (s.Surround && s.SurroundMode.StartsWith("speakers") && !RealOnWindows(s)) return s.SurroundAsio != "" && !AsioDrivers().Contains(s.SurroundAsio);
        if (IsAsio(s.SurroundDevice)) return !AsioDrivers().Contains(AsioName(s.SurroundDevice));
        if (s.SurroundDevice == "") return false;
        try { using var e = new MMDeviceEnumerator(); return IsGone(e, s.SurroundDevice); }
        catch { return false; }
    }

    /// <summary>The name of a chosen device that is not connected (from Windows' list of all devices, or the id).</summary>
    private static string DeviceName(MMDeviceEnumerator e, string id)
    {
        try { return e.GetDevice(id).FriendlyName; } catch { }
        return "The chosen output";
    }

    /// <summary>Sidebar starts (true) or ends (false) changing the output: the panel shows "Switching ..." at once.</summary>
    public event Action<bool>? SwitchState;

    private volatile bool _inSwitch; // a switch is running (it can take seconds while Windows changes devices)

    private void Switch(string? want, bool gameRunning)
    {
        ExpectSwitch();
        _inSwitch = true;
        SwitchState?.Invoke(true);
        try { SwitchCore(want, gameRunning); }
        finally { _inSwitch = false; ExpectSwitch(); SwitchState?.Invoke(false); } // the grace runs from the end of the switch
    }

    private void SwitchCore(string? want, bool gameRunning)
    {
        StopStreams();
        var wasWaiting = _waitingFor;
        _waitingFor = null;
        if (want is null)
        {
            // Normal: Windows plays to the Output chosen on the Sound page, else to the headphones surround used,
            // so on/off is a direct A/B comparison.
            var target = _device != "" ? _device : HeadphonesDevice;
            if (_running is not null && target is { } phones)
                try { using (var e = new MMDeviceEnumerator()) { var d = e.GetDevice(phones); ToStereo(d); NormalVolume(d); } if (SetOwnDefault(phones)) Log.Info("[surround] off: Windows plays to the headphones again"); }
                catch (Exception ex) { Log.Error("[surround] headphones could not be made the Windows output", ex); }
            _running = null;
            Status = Detail = "";
            ClearAsioGone();
            return;
        }

        try
        {
            var enumerator = new MMDeviceEnumerator();
            // Only the playback side of the cable is used (as in Virtual Surround Host): games play into Hi-Fi Cable
            // Input and Sidebar takes the sound from it by WASAPI loopback. Hi-Fi Cable Output (recording) is not needed.
            var cableOut = Find(enumerator, DataFlow.Render, "Hi-Fi Cable");
            if (cableOut is null)
            {
                Status = CableMissing(enumerator, DataFlow.Render);
                Log.Once("switch", $"[surround] {Status}; playback devices: {string.Join(", ", enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(d => d.FriendlyName))}");
                _running = want;
                return;
            }

            var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            // The chosen output is not connected: Windows keeps playing as usual (not to Hi-Fi Cable, where nothing
            // would be heard) and surround starts as soon as it is there (the watchdog looks every 3 s).
            // The output: an ASIO driver (Real Surround, or Normal / Virtual Surround through ASIO) or a Windows device.
            var asioOut = want.StartsWith("speakers") && SpeakersOnWindows ? null : want.StartsWith("speakers") ? (_asio != "" ? _asio : AsioDriver ?? "") : IsAsio(_device) ? AsioName(_device) : null;
            if (asioOut is null) ClearAsioGone();
            else if (asioOut != "" && AsioDrivers().Contains(asioOut) && !OpenAsio(asioOut))
            {
                // Before anything is changed in Windows, so a retry never touches the Windows output.
                _waitingFor = asioOut;
                Status = AsioGone(asioOut) ? $"{asioOut} is not connected, or another program is using it" : "";
                _running = want;
                return;
            }
            var missing = asioOut is not null
                ? (asioOut != "" && !AsioDrivers().Contains(asioOut) ? asioOut : null)
                : (_device != "" && IsGone(enumerator, _device) ? DeviceName(enumerator, _device) : null);
            if (missing is not null)
            {
                // Not changed here: the app changes the profile to another output (in that output's own mode), the
                // one place that does it, and applies that. The engine only reports it.
                if (wasWaiting != missing) Log.Info($"[surround] {missing} is not connected");
                _waitingFor = missing;
                Status = "";
                _running = want;
                if (wasWaiting != missing) ThreadPool.QueueUserWorkItem(_ => DevicesChanged?.Invoke()); // once, not every retry
                return;
            }

            // Remember the device the user had, to give it back when surround goes off.
            if (current.ID != cableOut.ID)
            {
                // The device in use until now: surround gives it back when it goes off, and plays the
                // headphone mix on it.
                _config.PreviousDefaultId = current.ID;
                if (!_config.HeadphonesChosen) _config.HeadphonesDeviceId = current.ID;
            }

            // Games must see a 7.1 device for headphones and 7.1 speakers, a 5.1 device for 5.1 speakers, and a stereo
            // device for Normal through ASIO (games and Windows mix down to two channels themselves).
            var channels = ChannelsFor(want);
            var plain = WithoutRouting(want);
            var map = RoutingOf(want);
            var straight = plain.EndsWith("|straight");
            var mix = cableOut.AudioClient.MixFormat;
            var notice = "";
            if (mix.Channels != channels)
            {
                var ok = PolicyConfig.SetSpeakerLayout(cableOut.ID, channels, MaskFor(channels), mix.SampleRate);
                notice = !ok ? $"Set Hi-Fi Cable Input to {LayoutName(channels)} in the Windows sound settings"
                    : gameRunning ? RestartNotice : "";
                if (notice == RestartNotice) _restartFor = _lastGame;
            }
            // The chain's format: Hi-Fi Cable Input gets the sample rate and bit depth chosen on the Sound page; the
            // loopback and the headphones follow it below.
            if (_config.SampleRate > 0 || _config.BitDepth > 0)
            {
                var now = PolicyConfig.GetDeviceFormat(cableOut.ID);
                var rate = _config.SampleRate > 0 ? _config.SampleRate : now?.Rate ?? mix.SampleRate;
                var bits = _config.BitDepth > 0 ? _config.BitDepth : now?.Bits ?? 24;
                if (now != (rate, bits))
                {
                    if (!PolicyConfig.SetFormat(cableOut.ID, channels, MaskFor(channels), rate, bits))
                        notice = $"Hi-Fi Cable Input does not take {Format((rate, bits))}";
                    cableOut = enumerator.GetDevice(cableOut.ID); // reopen: the shared format changed
                }
            }
            // Surround on: Windows plays to Hi-Fi Cable Input; off: to the chosen headphones. So switching surround is a
            // direct A/B comparison. If the output is changed in Windows afterwards, the panel warns and offers the switch.
            // Not when it already is: Windows would report a change, and games might open their sound again (e.g. when
            // only the channels are swapped).
            if (!IsDefaultEverywhere(enumerator, cableOut.ID) && !SetOwnDefault(cableOut.ID)) Log.Error("[surround] Hi-Fi Cable could not be made the Windows output");
            _cableOutId = cableOut.ID;
            _config.HeardOnId = IsAsio(_device) ? null : _device != "" ? _device : _config.HeadphonesDeviceId;
            SaveConfig();

            Status = "";
            if (plain.StartsWith("headphones|")) StartHeadphones(enumerator, cableOut, plain["headphones|".Length..], map);
            else if (plain == "passthrough") StartPassthrough(cableOut, map);
            else if (SpeakersOnWindows) StartWindowsSpeakers(enumerator, cableOut, channels, map);
            else StartSpeakers(cableOut, channels, straight, map);

            _running = want;
            _lastStartError = null;
            Log.Clear("reconnect"); Log.Clear("switch");
            if (Status == "") Status = notice;
            Log.Info($"[surround] {want}");
        }
        catch (Exception ex)
        {
            // The same failure again (auto-reconnect retries): one short line instead of the whole trace.
            // The same failure again (auto-reconnect retries): not logged again.
            if (ex.Message != _lastStartError) Log.Error("[surround] could not start", ex);
            _lastStartError = ex.Message;
            StopStreams();
            Status = "Surround could not start";
            _running = want;
        }
        finally
        {
            // Opened, but the chain did not get as far as using it.
            if (_openedAsio is not null) _asioInUse = null;
            try { _openedAsio?.Dispose(); } catch { }
            _openedAsio = null;
        }
    }

    /// <summary>Form factor 3 = headphones, 5 = headset (PKEY_AudioEndpoint_FormFactor).</summary>
    private static bool IsHeadphones(MMDevice d)
    {
        try
        {
            var key = new NAudio.CoreAudioApi.PropertyKey(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);
            var v = d.Properties.Contains(key) ? d.Properties[key].Value : null;
            return v is uint u ? u is 3 or 5 : v is int i && i is 3 or 5;
        }
        catch { return false; }
    }

    /// <summary>
    /// The device is really not there: Windows says it is unplugged, disabled or not present, or it no longer exists.
    /// A call that fails for another reason (Windows busy while it switches devices) does not count: that made Sidebar
    /// replace headphones that were connected.
    /// </summary>
    /// <summary>An ASIO driver as the Sound page's output: "asio:" and the driver's name.</summary>
    private static bool IsAsio(string id) => id.StartsWith("asio:");
    private static string AsioName(string id) => id["asio:".Length..];

    /// <summary>The channels Hi-Fi Cable needs: stereo for Normal through ASIO, 6 for 5.1 speakers, else 8.</summary>
    private static int ChannelsFor(string want) => want.StartsWith("passthrough") ? 2 : want.StartsWith("speakers51") ? 6 : 8;
    private static uint MaskFor(int channels) => channels == 2 ? 0x3u : channels == 6 ? PolicyConfig.Mask51 : PolicyConfig.Mask71;
    private static string LayoutName(int channels) => channels == 2 ? "stereo" : channels == 6 ? "5.1" : "7.1";

    private static bool IsGone(MMDeviceEnumerator e, string id)
    {
        try { return e.GetDevice(id).State != DeviceState.Active; }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070490) { return true; } // E_NOTFOUND
        catch { return false; }
    }

    private static MMDevice? Find(MMDeviceEnumerator e, DataFlow flow, string name) =>
        e.EnumerateAudioEndPoints(flow, DeviceState.Active).FirstOrDefault(IsCable);

    /// <summary>
    /// VB-Audio HiFi-Cable, whatever Windows calls it: "Hi-Fi Cable Input", "HiFi Cable", renamed endpoints (the
    /// adapter name "VB-Audio Hi-Fi Cable" stays) or another language.
    /// </summary>
    public static bool IsCable(MMDevice d)
    {
        static bool Named(string? n) => n is not null &&
            (n.Contains("Hi-Fi Cable", StringComparison.OrdinalIgnoreCase) || n.Contains("HiFi Cable", StringComparison.OrdinalIgnoreCase) ||
             n.Contains("HiFi-Cable", StringComparison.OrdinalIgnoreCase) || n.Contains("Hi-Fi-Cable", StringComparison.OrdinalIgnoreCase));
        try { return Named(d.FriendlyName) || Named(d.DeviceFriendlyName); } catch { return false; }
    }

    /// <summary>Why HiFi-Cable cannot be used: installed but switched off in Windows, or not there at all.</summary>
    private static string CableMissing(MMDeviceEnumerator e, DataFlow flow)
    {
        var any = e.EnumerateAudioEndPoints(flow, DeviceState.Disabled | DeviceState.Unplugged | DeviceState.NotPresent).FirstOrDefault(IsCable);
        var which = flow == DataFlow.Render ? "Hi-Fi Cable Input (playback)" : "Hi-Fi Cable Output (recording)";
        return any is null ? "VB-Audio HiFi-Cable not found" : $"{which} is turned off in the Windows sound settings";
    }

    private void StartHeadphones(MMDeviceEnumerator enumerator, MMDevice cable, string room, int[] map)
    {
        CloseDesktop();
        // Headphones on an ASIO interface: the binaural mix goes to its outputs 1 and 2.
        var asioDriver = IsAsio(_device) ? AsioName(_device) : null;
        MMDevice? phones = null;
        if (asioDriver is null)
        {
            if ((_device != "" ? _device : _config.HeadphonesDeviceId) is { } id)
                try { phones = enumerator.GetDevice(id); } catch { }
            if (phones is null || phones.State != DeviceState.Active || IsCable(phones))
            {
                // No earlier device known (Hi-Fi Cable was already the default): prefer what Windows knows as headphones.
                var candidates = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .Where(d => !IsCable(d)).ToList();
                phones = candidates.FirstOrDefault(IsHeadphones) ?? candidates.FirstOrDefault();
            }
            if (phones is null) throw new InvalidOperationException("no headphones device");
        }
        _playsTo = asioDriver is not null ? asioDriver + " (ASIO)" : phones!.FriendlyName;

        var capture = new LoopbackSource(cable);
        var inRate = capture.SampleRate;
        var inChannels = capture.Channels;

        var path = RoomPath(room) ?? RoomPath("Studio Small - WDR Control Room 1") ?? throw new FileNotFoundException("no room preset");
        var key = path + "@" + inRate + "@" + File.GetLastWriteTimeUtc(path).Ticks;
        if (!_hrirCache.TryGetValue(key, out var hrir)) _hrirCache[key] = hrir = Hrir.Load(path, inRate);
        var convolver = new BinauralConvolver(hrir.Impulses, Math.Clamp(_config.BufferSamples, 64, 1024));

        // Every element of the chain runs at the cable's sample rate and bit depth: the headphones follow it.
        var cableFormat = PolicyConfig.GetDeviceFormat(_cableOutId!) ?? (inRate, 24);
        if (phones is not null)
        {
            // Headphones play in stereo; Real Surround may have set the device to 5.1 or 7.1.
            var wide = phones.AudioClient.MixFormat.Channels > 2;
            if (wide) ToStereo(phones);
            var phonesFormat = PolicyConfig.GetDeviceFormat(phones.ID);
            if (wide || phonesFormat != cableFormat)
            {
                if (!PolicyConfig.SetFormat(phones.ID, 2, 0x3, cableFormat.Rate, cableFormat.Bits))
                    Status = $"{phones.FriendlyName} cannot take {Format(cableFormat)}";
                phones = enumerator.GetDevice(phones.ID); // reopen: the shared format changed
            }
        }
        _phonesId = phones?.ID;
        var outRate = phones?.AudioClient.MixFormat.SampleRate ?? inRate; // ASIO runs at the cable's rate
        if (outRate != inRate) Log.Error($"[surround] headphones run at {outRate} Hz, the cable at {inRate} Hz: resampling");
        var outLatencyMs = Math.Max(10, 2 * BufferMs(outRate));
        var buffer = new DriftBuffer(2, inRate, outRate, Math.Clamp(_config.BufferSamples, 64, 1024), outRate * outLatencyMs / 1000);
        var lfe = new LowPass(LfeCutoff, inRate);
        // AutoEq headphone correction (after the surround mix, before the limiter).
        HeadphoneEq? eq = null;
        // The correction of these headphones (each output has its own).
        EnsureSlots();
        var eqChoice = _config.EqOutputs.TryGetValue(phones?.ID ?? _device, out var ec) ? ec : null;
        if (eqChoice is { Enabled: true } && _config.EqSlots[Math.Clamp(eqChoice.Slot, 0, 2)].Text is { } eqText
            && EqProfile.Parse(eqText) is { IsEmpty: false } profile)
            eq = new HeadphoneEq(profile, inRate);
        var limiter = new Limiter(inRate);
        var B = convolver.Block;

        // Windows channel order of the cable: FL FR FC LFE BL BR SL SR (6 channels: FL FR FC LFE SL SR).
        // Virtual speakers: FL FR FC BL BR SL SR, each with the channel the routing gives it.
        // The eighth entry is the LFE. One array, so a new routing is taken over as a whole.
        int[] Channels(int[] m) => inChannels < 8 ? [0, 1, 2, -1, -1, 4, 5, inChannels >= 4 ? 3 : -1] : [m[0], m[1], m[2], m[6], m[7], m[4], m[5], m[3]];
        var speakerChannels = Channels(map);
        var blocks = new float[7][];
        for (var s = 0; s < 7; s++) blocks[s] = new float[B];
        var lfeBlock = new float[B];
        var left = new float[B];
        var right = new float[B];
        var stereo = new float[B * 2];
        var fill = 0;
        var gain = _roomGain;

        capture.Data += (samples, frames) =>
        {
            NotePeaks(samples, frames, inChannels, _roomGain);
            var speakerChannel = Volatile.Read(ref speakerChannels);
            var lfeChannel = speakerChannel[7];
            for (var f = 0; f < frames; f++)
            {
                for (var s = 0; s < 7; s++)
                {
                    var c = speakerChannel[s];
                    blocks[s][fill] = c >= 0 ? samples[f * inChannels + c] : 0f;
                }
                lfeBlock[fill] = lfeChannel >= 0 ? samples[f * inChannels + lfeChannel] : 0f;
                if (++fill < B) continue;
                fill = 0;

                convolver.Process(blocks, left, right);
                var step = (_roomGain - gain) / B; // no step in the sound while the slider moves
                for (var i = 0; i < B; i++)
                {
                    var bass = lfe.Next(lfeBlock[i]);
                    gain += step;
                    left[i] = (left[i] + bass) * MixGain * gain;
                    right[i] = (right[i] + bass) * MixGain * gain;
                }
                eq?.Process(left, right, B);
                limiter.Process(left, right, B);
                for (var i = 0; i < B; i++) { stereo[i * 2] = left[i]; stereo[i * 2 + 1] = right[i]; }
                buffer.Write(stereo, B);
            }
        };

        VolumeFollower? volume = null;
        IWavePlayer? output = null;
        try
        {
            if (asioDriver is not null)
            {
                // No Windows volume on ASIO: Hi-Fi Cable's volume becomes Sidebar's own gain, from the first sound on.
                volume = AsioVolume(cable, asioDriver, VirtualMode);
                var asio = TakeAsio(asioDriver);
                output = asio;
                asio.Init(new BufferProvider(buffer, outRate, () => volume?.SoftwareGain ?? 1f));
            }
            else
            {
                var wasapi = new WasapiOut(phones!, AudioClientShareMode.Shared, true, outLatencyMs);
                output = wasapi;
                wasapi.Init(new BufferProvider(buffer, outRate, () => volume?.SoftwareGain ?? 1f, proAudio: true));
            }
            output.PlaybackStopped += (_, e) => { if (e.Exception is not null) StreamFailed("headphones", e.Exception); };
            capture.Failed += ex => StreamFailed("Hi-Fi Cable loopback", ex);
            StartMeter(inChannels);
            capture.Start();
            output.Play();
            // Only once the chain runs: a follower of a chain that did not start would keep changing the volume.
            // ASIO has no Windows volume: the volume keys become Sidebar's own gain.
            if (asioDriver is null) volume = DeviceVolume(cable, phones!, VirtualMode);
        }
        catch
        {
            // A chain that did not start leaves nothing running behind.
            StartMeter(0);
            try { volume?.Dispose(); } catch { }
            try { capture.Dispose(); } catch { }
            try { output?.Dispose(); } catch { }
            throw;
        }
        _volume = volume;
        _reroute = m => Volatile.Write(ref speakerChannels, Channels(m));
        _capture = capture;
        _output = output;
        _buffer = buffer;
        Detail = phones?.FriendlyName ?? asioDriver ?? "";
    }

    /// <summary>
    /// Normal through an ASIO output: Hi-Fi Cable runs as stereo (games and Windows mix down themselves) and its sound
    /// goes unchanged to the interface's outputs 1 and 2. The volume keys become Sidebar's own gain (ASIO has no
    /// Windows volume).
    /// </summary>
    private void StartPassthrough(MMDevice cable, int[] channels)
    {
        CloseDesktop(); // the ASIO Bridge would hold the ASIO driver and play the cable a second time
        var driver = IsAsio(_device) ? AsioName(_device) : _asio;
        if (driver == "" || !AsioDrivers().Contains(driver)) { Status = "No ASIO driver found"; return; }
        _playsTo = driver + " (ASIO)";
        var capture = new LoopbackSource(cable);
        var inRate = capture.SampleRate;
        var inChannels = capture.Channels;
        var buffer = new DriftBuffer(2, inRate, inRate, inRate / 100, Math.Clamp(_config.BufferSamples, 64, 1024)); // as for speakers
        capture.Data += (samples, frames) =>
        {
            NotePeaks(samples, frames, inChannels);
            var block = new float[frames * 2];
            var routing = Volatile.Read(ref channels);
            for (var f = 0; f < frames; f++)
            {
                for (var c = 0; c < 2; c++)
                    if (routing[c] >= 0) block[f * 2 + c] = samples[f * inChannels + Math.Min(routing[c], inChannels - 1)];
            }
            buffer.Write(block, frames);
        };
        VolumeFollower? volume = null;
        AsioOut? asio = null;
        try
        {
            // ASIO has no Windows volume: Hi-Fi Cable's volume becomes Sidebar's own gain. Made before playing (it only
            // reads the cable's volume), so the first sound already has it.
            volume = AsioVolume(cable, driver, NormalMode);
            asio = TakeAsio(driver);
            asio.Init(new BufferProvider(buffer, inRate, () => volume?.SoftwareGain ?? 1f));
            asio.PlaybackStopped += (_, e) => { if (e.Exception is not null) StreamFailed("ASIO output", e.Exception); };
            capture.Failed += ex => StreamFailed("Hi-Fi Cable loopback", ex);
            StartMeter(inChannels);
            capture.Start();
            asio.Play();
        }
        catch
        {
            StartMeter(0);
            try { volume?.Dispose(); } catch { }
            try { capture.Dispose(); } catch { }
            try { asio?.Dispose(); } catch { }
            throw;
        }
        _volume = volume;
        _reroute = m => Volatile.Write(ref channels, m);
        _capture = capture;
        _output = asio;
        _buffer = buffer;
        Detail = driver;
    }

    private bool SpeakersOnWindows => _asio == NoAsio && _device != "" && !IsAsio(_device);

    /// <summary>
    /// 5.1 or 7.1 on a Windows device (no ASIO). The device is set up for the format if it can do it. One with fewer
    /// channels gets everything mixed into left and right, so nothing is missing.
    /// </summary>
    private void StartWindowsSpeakers(MMDeviceEnumerator enumerator, MMDevice cable, int channels, int[] routing)
    {
        CloseDesktop();
        var device = enumerator.GetDevice(_device);
        var name = device.FriendlyName;
        _playsTo = name;
        var capture = new LoopbackSource(cable);
        var inRate = capture.SampleRate;
        var inChannels = capture.Channels;

        var cableFormat = PolicyConfig.GetDeviceFormat(_cableOutId!) ?? (inRate, 24);
        if (device.AudioClient.MixFormat.Channels != channels || PolicyConfig.GetDeviceFormat(device.ID) != cableFormat)
        {
            // The format first: a device that refuses it keeps its speaker setup.
            if (PolicyConfig.SetFormat(device.ID, channels, MaskFor(channels), cableFormat.Rate, cableFormat.Bits)
                || (cableFormat.Bits != 16 && PolicyConfig.SetFormat(device.ID, channels, MaskFor(channels), cableFormat.Rate, 16)))
                PolicyConfig.SetSpeakerLayout(device.ID, channels, MaskFor(channels), cableFormat.Rate);
            device = enumerator.GetDevice(device.ID); // reopen: the shared format changed
        }
        var mix = device.AudioClient.MixFormat;
        var outRate = mix.SampleRate;
        var outChannels = mix.Channels;
        var mixed = outChannels < channels;
        if (outRate != inRate) Log.Error($"[surround] {name} runs at {outRate} Hz, the cable at {inRate} Hz: resampling");

        var outLatencyMs = Math.Max(10, 2 * BufferMs(outRate));
        var buffer = new DriftBuffer(outChannels, inRate, outRate, inRate / 100, outRate * outLatencyMs / 1000);
        // Routing and outputs in the order L R C LFE, side pair, rear pair. Windows wants the rear pair first in 7.1.
        int[] target = outChannels >= 8 ? [0, 1, 2, 3, 6, 7, 4, 5] : [0, 1, 2, 3, 4, 5, 6, 7];
        var sources = routing;
        var limiter = new Limiter(inRate);
        float[] left = [], right = [];
        const float M3 = 0.7071f;
        float[] toLeft = [1f, 0f, M3, 0.5f, M3, 0f, M3, 0f], toRight = [0f, 1f, M3, 0.5f, 0f, M3, 0f, M3];

        capture.Data += (samples, frames) =>
        {
            NotePeaks(samples, frames, inChannels);
            var source = Volatile.Read(ref sources);
            var block = new float[frames * outChannels];
            if (mixed && left.Length < frames) { left = new float[frames]; right = new float[frames]; }
            for (var f = 0; f < frames; f++)
            {
                if (mixed) left[f] = right[f] = 0f;
                for (var s = 0; s < source.Length; s++)
                {
                    if (source[s] < 0 || source[s] >= inChannels) continue;
                    var v = samples[f * inChannels + source[s]];
                    if (mixed) { left[f] += v * toLeft[s]; right[f] += v * toRight[s]; }
                    else block[f * outChannels + target[s]] = v;
                }
            }
            if (mixed)
            {
                limiter.Process(left, right, frames);
                for (var f = 0; f < frames; f++)
                {
                    block[f * outChannels] = left[f];
                    if (outChannels > 1) block[f * outChannels + 1] = right[f];
                }
            }
            buffer.Write(block, frames);
        };

        VolumeFollower? volume = null;
        WasapiOut? output = null;
        try
        {
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, outLatencyMs);
            // The device's own format: plain float says nothing about the speakers of more than two channels.
            output.Init(new BufferProvider(buffer, outRate, () => volume?.SoftwareGain ?? 1f, proAudio: true, format: mix));
            output.PlaybackStopped += (_, e) => { if (e.Exception is not null) StreamFailed("speakers", e.Exception); };
            capture.Failed += ex => StreamFailed("Hi-Fi Cable loopback", ex);
            StartMeter(inChannels);
            capture.Start();
            output.Play();
            volume = DeviceVolume(cable, device, RealMode);
        }
        catch
        {
            StartMeter(0);
            try { volume?.Dispose(); } catch { }
            try { capture.Dispose(); } catch { }
            try { output?.Dispose(); } catch { }
            throw;
        }
        _volume = volume;
        _reroute = m => Volatile.Write(ref sources, m);
        _capture = capture;
        _output = output;
        _buffer = buffer;
        Detail = name;
        if (mixed) Status = $"Windows cannot set {name} to {LayoutName(channels)}: it only has {outChannels} channel{(outChannels == 1 ? "" : "s")}. Everything is mixed into left and right.";
        Log.Info($"[surround] speakers: {name}, {outChannels} channels{(mixed ? " (mixed down)" : "")}");
    }

    private void StartSpeakers(MMDevice cable, int channels, bool straight, int[] routing)
    {
        CloseDesktop(); // the ASIO Bridge would hold the ASIO driver and play the cable a second time
        var drivers = AsioOut.GetDriverNames();
        var driver = _asio != "" && drivers.Contains(_asio) ? _asio : AsioDriver; // the same one SwitchCore opened
        if (driver is null)
        {
            Status = "No ASIO driver found";
            return;
        }
        _playsTo = driver + " (ASIO)";

        var capture = new LoopbackSource(cable);
        var inRate = capture.SampleRate;
        var inChannels = capture.Channels;
        // 7.1: the standard order sends the back pair to outputs 7/8 and the side pair to 5/6. Games that need the
        // plain order 1 to 8 use "Swap side and rear" (the same thing); "straight" is only left from older profiles.
        int[] map = channels == 6 ? _config.Map51 : straight ? [0, 1, 2, 3, 4, 5, 6, 7] : _config.Map71;
        AsioOut asio;
        try { asio = TakeAsio(driver); }
        catch { capture.Dispose(); throw; }
        var outChannels = Math.Min(asio.DriverOutputChannelCount, map.Max() + 1);
        var buffer = new DriftBuffer(outChannels, inRate, inRate, inRate / 100, Math.Clamp(_config.BufferSamples, 64, 1024)); // ASIO runs at the cable's rate
        var frame = new float[outChannels];
        // The routing is applied before the channel order (in the cable's order: L R C LFE, rear pair, side pair).
        int[] Sources(int[] m)
        {
            var list = Enumerable.Range(0, Math.Max(inChannels, 8)).ToArray();
            if (m.Length == 6) m.CopyTo(list, 0); // 5.1: L R C LFE and the surround pair, in the cable's order
            else if (inChannels >= 8) list = [m[0], m[1], m[2], m[3], m[6], m[7], m[4], m[5]];
            return list;
        }
        var sources = Sources(routing);

        capture.Data += (samples, frames) =>
        {
            NotePeaks(samples, frames, inChannels);
            var block = new float[frames * outChannels];
            var source = Volatile.Read(ref sources);
            for (var f = 0; f < frames; f++)
            {
                Array.Clear(frame);
                for (var c = 0; c < Math.Min(inChannels, map.Length); c++)
                    if (map[c] < outChannels && source[c] >= 0) frame[map[c]] = samples[f * inChannels + source[c]];
                Array.Copy(frame, 0, block, f * outChannels, outChannels);
            }
            buffer.Write(block, frames);
        };

        // Same as Normal and Virtual Surround on an ASIO output: Hi-Fi Cable's volume becomes Sidebar's own gain, so
        // the volume keys work here too (each mode has its own volume).
        var volume = AsioVolume(cable, driver, RealMode);
        try { asio.Init(new BufferProvider(buffer, inRate, () => volume?.SoftwareGain ?? 1f)); }
        catch (Exception ex)
        {
            Log.Error($"[surround] ASIO driver {driver} refused {inRate} Hz / {outChannels} channels", ex);
            volume?.Dispose();
            asio.Dispose();
            capture.Dispose();
            Status = $"ASIO device refused {inRate / 1000.0:0.#} kHz, the rate of Hi-Fi Cable. Set both to the same rate.";
            return;
        }
        capture.Failed += ex => StreamFailed("Hi-Fi Cable loopback", ex);
        try
        {
            StartMeter(inChannels);
            capture.Start();
            asio.Play();
        }
        catch
        {
            StartMeter(0);
            try { volume?.Dispose(); } catch { }
            try { capture.Dispose(); } catch { }
            try { asio.Dispose(); } catch { }
            throw;
        }
        _volume = volume;
        _reroute = m => Volatile.Write(ref sources, Sources(m));
        _capture = capture;
        _output = asio;
        _buffer = buffer;
        _config.AsioDriver = driver;
        SaveConfig();
        Detail = driver;
    }

    /// <summary>Plays what the drift buffer holds, as 32-bit float at the output's rate.</summary>
    private sealed class BufferProvider(DriftBuffer buffer, int rate, Func<float>? gain = null, bool proAudio = false, WaveFormat? format = null) : IWaveProvider
    {
        // WASAPI output: its playback thread (NAudio's) gets the "Pro Audio" priority on its first read. Not for ASIO:
        // the driver's own thread is the driver's business.
        [ThreadStatic] private static bool _registered;
        public WaveFormat WaveFormat { get; } = format ?? WaveFormat.CreateIeeeFloatWaveFormat(rate, buffer.Channels);
        private float[] _scratch = [];
        private float _gain = 1f;
        private bool _first = true;

        public int Read(byte[] dest, int offset, int count)
        {
            if (!proAudio) Volatile.Write(ref _asioRead, Environment.TickCount64); // see CheckAsio
            if (proAudio && !_registered) { _registered = true; Native.ProAudioThread(); }
            var frames = count / (4 * buffer.Channels);
            var needed = frames * buffer.Channels;
            if (_scratch.Length < needed) _scratch = new float[needed];
            buffer.Read(_scratch, 0, frames);
            // Volume keys on headphones without their own volume control: Sidebar turns the signal down (smoothly).
            var target = gain?.Invoke() ?? 1f;
            if (_first) { _first = false; _gain = target; } // starts at the right volume, not loud for a moment
            if (target != 1f || _gain != 1f)
                for (var i = 0; i < needed; i++)
                {
                    if ((i % buffer.Channels) == 0) _gain += (target - _gain) * 0.002f;
                    _scratch[i] *= _gain;
                }
            Buffer.BlockCopy(_scratch, 0, dest, offset, needed * 4);
            return needed * 4;
        }
    }

    private void StopStreams()
    {
        _reroute = null;
        _phonesId = null;
        StartMeter(0);
        _stopping = true;
        // An ASIO output's volume is kept for its mode (Normal/Real Surround or Virtual Surround).
        try { KeepAsioVolume(); } catch { }
        _volumeKey = null;
        try { _volume?.Dispose(); } catch { }
        _volume = null;
        try { _capture?.Dispose(); } catch { }
        try { _output?.Stop(); } catch { }
        try { _output?.Dispose(); } catch { }
        _asioInUse = null;
        _stopping = false;
        _capture = null;
        _output = null;
        _buffer = null;
        Detail = "";
    }

    private void LoadConfig()
    {
        try { if (File.Exists(_configPath)) _config = JsonSerializer.Deserialize<Config>(File.ReadAllText(_configPath)) ?? new(); }
        catch (Exception ex) { Log.Error("surround.json could not be read", ex); }
        if (_config.VolumePerMode) return;
        _config.VolumePerMode = true;
        foreach (var (key, volume) in _config.AsioVolumes.ToArray())
            if (key.EndsWith("|" + RealMode)) _config.AsioVolumes.TryAdd(key[..^RealMode.Length] + NormalMode, volume);
    }

    /// <summary>"Reset all settings": headphones, ASIO driver, format, buffer and correction back to their defaults.</summary>
    public void ResetConfig()
    {
        _config = new();
        SaveConfig();
        Log.Info("[surround] settings reset");
    }

    private void SaveConfig()
    {
        try { File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { Log.Error("surround.json could not be saved", ex); }
    }

    public void Dispose()
    {
        try { if (_notify is not null) _notifyEnumerator?.UnregisterEndpointNotificationCallback(_notify); } catch { }
        _statusTimer?.Dispose();
        try { if (_statusWritten) File.Delete(VshStatusFile); } catch { }
        _devicesTimer?.Dispose();
        _reconnectTimer?.Dispose();
        _asioTimer?.Dispose();
        Asio.Dispose();
        var on = false;
        try
        {
            _audio.Invoke(() =>
            {
                on = _running is not null;
                StopStreams();
                _running = null;
            });
            _audio.InvokeShutdown();
        }
        catch { }
        // With surround on, Windows would go on playing to Hi-Fi Cable, where nothing is heard without Sidebar. The next start
        // turns surround on again, as after a crash. Not when Windows ends: there is no time for it, and nobody listens.
        if (on && !ControllerBridge.SessionEnds) Uninstaller.RestoreDefaultDevice();
    }
}
