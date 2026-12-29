using NAudio.CoreAudioApi;

namespace Sidebar.Audio;

/// <summary>
/// Volume keys → headphones, as in Virtual Surround Host. The keys change the volume of Hi-Fi Cable Input (the device
/// Windows plays into); recording it by loopback catches the audio before that volume, so it is copied to the
/// headphones ten times a second. Headphones without a volume control of their own get it as a gain in Sidebar.
/// When it starts, the cable takes the headphones' current volume, so switching on never makes anything louder.
/// </summary>
internal sealed class VolumeFollower : IDisposable
{
    private readonly string _cableId, _phonesId;
    private readonly System.Threading.Timer _timer;
    private AudioEndpointVolume? _cable, _phones;
    // The devices are kept as long as their volume controls are used: NAudio frees a device's volume control when
    // the device itself is collected by .NET, after which every call fails ("COM object separated from its RCW").
    private MMDevice? _cableDevice, _phonesDevice;
    private DateTime _lastLookup;
    private int _holdTicks;
    private float? _start;
    private bool _otherUse;
    private bool _first = true;
    private bool _cableIsOutput = true;
    private DateTime _lastOutputCheck;
    private readonly object _gate = new();
    // Times in a row the headphones' volume could not be read or set. One failure (Windows briefly refusing while
    // another program opens the device) is no reason for Sidebar's own gain: the headphones are opened again at once.
    // Only a device that keeps refusing is treated as one without a volume control.
    private int _phonesFailures;
    private const int NoVolumeControlAfter = 5;
    private const float FirstVolume = 0.3f;
    private bool _everWritten; // did the headphones ever take a volume from here
    // A change is logged once it has settled (1.5 s without a further change): a run of volume key presses is one line.
    private float? _phonesFrom, _gainFrom;
    private float _phonesTo, _gainTo;
    private DateTime _phonesAt, _gainAt;

    /// <summary>The gain Sidebar applies itself (1 while the headphones take the volume).</summary>
    public float SoftwareGain { get; private set; } = 1f;

    /// <summary>No Windows device to follow (an ASIO output): only Sidebar's own gain.</summary>
    private bool NoPhones => _phonesId == "";

    /// <summary>Hi-Fi Cable's volume (0..1) as last read; NaN before the first read. Kept per mode for ASIO outputs.</summary>
    public float CableVolume { get; private set; } = float.NaN;

    /// <summary>The volume this ASIO output started with; only a volume that was really set afterwards is kept.</summary>
    public float StartedWith { get; private set; } = float.NaN;

    /// <param name="otherUse">Windows device: it played the other way just before (headphones or speakers), so its own
    /// volume belongs to that.</param>
    /// <param name="startVolume">Hi-Fi Cable is set to this volume first (the one this output last
    /// had in this mode), so each mode keeps its own volume.</param>
    public VolumeFollower(string cableId, string phonesId, float? startVolume = null, bool otherUse = false)
    {
        _start = startVolume;
        _otherUse = otherUse;
        _cableId = cableId;
        _phonesId = phonesId;
        // An ASIO output starts at its volume right away (set and read here, before the first sound), not at 100 %.
        if (NoPhones) SoftwareGain = CableGain(cableId, startVolume) ?? 0.1f;
        _timer = new System.Threading.Timer(_ => Tick(), null, 0, 100);
    }

    private void Tick()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if ((_cable is null || (_phones is null && !NoPhones)) && DateTime.UtcNow - _lastLookup > TimeSpan.FromSeconds(2))
            {
                _lastLookup = DateTime.UtcNow;
                using var e = new MMDeviceEnumerator();
                if (_cable is null)
                    try { _cableDevice = e.GetDevice(_cableId); _cable = _cableDevice.AudioEndpointVolume; }
                    catch { _cable = null; _cableDevice = null; }
                if (_phones is null && !NoPhones)
                    try { _phonesDevice = e.GetDevice(_phonesId); _phones = _phonesDevice.AudioEndpointVolume; }
                    catch { _phones = null; _phonesDevice = null; _phonesFailures++; }
            }
            // An ASIO output keeps its last gain while the cable cannot be read: never suddenly at 100 %.
            if (_cable is null) { if (!NoPhones) SoftwareGain = 1f; return; }

            float scalar; bool muted; float db;
            try { scalar = _cable.MasterVolumeLevelScalar; muted = _cable.Mute; db = _cable.MasterVolumeLevel; }
            catch { _cable = null; _cableDevice = null; if (!NoPhones) SoftwareGain = 1f; return; }

            // Only while Windows plays into Hi-Fi Cable. Switched to another output (e.g. the headphones directly), the
            // volume keys change that device: copying the cable's volume to it would undo every change.
            if (DateTime.UtcNow - _lastOutputCheck > TimeSpan.FromMilliseconds(500))
            {
                _lastOutputCheck = DateTime.UtcNow;
                bool isOutput;
                try { using var e = new MMDeviceEnumerator(); isOutput = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID == _cableId; }
                catch { isOutput = _cableIsOutput; }
                if (isOutput && !_cableIsOutput) _first = true; // back on the cable: it takes the headphones' volume again
                if (isOutput != _cableIsOutput)
                    Log.Info(isOutput ? "[volume] Windows plays to Hi-Fi Cable again: the volume keys go to the headphones"
                                      : "[volume] Windows no longer plays to Hi-Fi Cable: the headphones' volume is left alone");
                _cableIsOutput = isOutput;
            }
            if (!_cableIsOutput) { if (!NoPhones) SoftwareGain = 1f; return; }
            // Not while the cable still has the volume of the output before.
            if (NoPhones || (!_first && _holdTicks == 0)) CableVolume = scalar;

            // An ASIO output has no Windows volume: the volume of Hi-Fi Cable becomes Sidebar's own gain.
            if (NoPhones)
            {
                var own = muted ? 0f : (float)Math.Pow(10, Math.Max(db, -100) / 20);
                if (own != SoftwareGain) { _gainFrom ??= SoftwareGain; _gainTo = own; _gainAt = DateTime.UtcNow; }
                SoftwareGain = own;
                return;
            }

            if (_first)
            {
                _first = false;
                // Start from the headphones' current volume: switching on never makes anything louder.
                if (_phones is not null)
                    try
                    {
                        var own = _phones.MasterVolumeLevelScalar;
                        // Turned down somewhere else meanwhile: stays down.
                        var start = _otherUse ? _start ?? Math.Min(own, FirstVolume) : _start is { } kept ? Math.Min(kept, own) : own;
                        _start = null; _otherUse = false; // back on the cable later: the device's own volume counts
                        StartedWith = start;
                        if (Math.Abs(start - scalar) > 0.005f)
                            Log.Info($"[volume] Hi-Fi Cable {Pct(scalar)} -> {Pct(start)} (the volume of this output)");
                        _cable.MasterVolumeLevelScalar = start;
                        CableVolume = start;
                        if (Math.Abs(own - start) > 0.005f) _phones.MasterVolumeLevelScalar = start;
                        _cable.Mute = _phones.Mute;
                        _holdTicks = 5; // Windows may report the new volume a moment later
                        return;
                    }
                    catch { }
            }
            if (_holdTicks > 0) { _holdTicks--; return; }

            // Every tick the headphones are set to the cable's volume (writing only when it differs).
            var written = false;
            if (_phones is not null)
                try
                {
                    var before = _phones.MasterVolumeLevelScalar;
                    if (Math.Abs(before - scalar) > 0.0005f)
                    {
                        _phones.MasterVolumeLevelScalar = scalar;
                        // Every real change, so a sudden "quieter" can be told apart from Windows or another program.
                        _phonesFrom ??= before;
                        _phonesTo = scalar;
                        _phonesAt = DateTime.UtcNow;
                    }
                    if (_phones.Mute != muted)
                    {
                        _phones.Mute = muted;
                        Log.Info($"[volume] headphones {(muted ? "muted" : "unmuted")} (as Hi-Fi Cable)");
                    }
                    written = _everWritten = true;
                    _phonesFailures = 0;
                }
                catch (Exception ex)
                {
                    if (_phonesFailures == 0) Log.Error("[volume] the headphones' volume could not be set: opening them again", ex);
                    _phonesFailures++;
                    _phones = null; _phonesDevice = null;
                    _lastLookup = default; // look the headphones up again on the next tick, not in two seconds
                }
            // Sidebar's own gain only for headphones that really take no volume; meanwhile the sound stays as it is.
            // (Silent, not at full volume, while it is not known yet.)
            var gain = written || _phonesFailures < NoVolumeControlAfter ? (_everWritten ? 1f : 0f)
                : muted ? 0f : (float)Math.Pow(10, Math.Max(db, -100) / 20);
            if (gain != SoftwareGain) { _gainFrom ??= SoftwareGain; _gainTo = gain; _gainAt = DateTime.UtcNow; }
            SoftwareGain = gain;
        }
        finally
        {
            try { LogSettled(); } catch { }
            Monitor.Exit(_gate);
        }
    }

    private void LogSettled()
    {
        var now = DateTime.UtcNow;
        if (_phonesFrom is { } pf && now - _phonesAt > TimeSpan.FromSeconds(1.5))
        {
            if (Math.Abs(pf - _phonesTo) > 0.005f) Log.Info($"[volume] headphones {Pct(pf)} -> {Pct(_phonesTo)} (Hi-Fi Cable's volume)");
            _phonesFrom = null;
        }
        if (_gainFrom is { } gf && now - _gainAt > TimeSpan.FromSeconds(1.5))
        {
            if (Math.Abs(gf - _gainTo) > 0.05f * Math.Max(gf, _gainTo))
                Log.Info($"[volume] Sidebar's own gain {Pct(gf)} -> {Pct(_gainTo)} ({(NoPhones ? "Hi-Fi Cable's volume on the ASIO output" : "headphones without a volume control")})");
            _gainFrom = null;
        }
    }

    /// <summary>Hi-Fi Cable's volume as a gain (0 when muted), set and read once on the caller's thread; null if unreadable.</summary>
    private float? CableGain(string cableId, float? startVolume)
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            var device = e.GetDevice(cableId);
            var v = device.AudioEndpointVolume;
            // Used for the first time: the cable's volume belongs to another output, so at most 30 %.
            var first = startVolume is null;
            startVolume ??= Math.Min(v.MasterVolumeLevelScalar, FirstVolume);
            if (startVolume is { } start && Math.Abs(v.MasterVolumeLevelScalar - start) > 0.005f)
            {
                Log.Info($"[volume] Hi-Fi Cable {Pct(v.MasterVolumeLevelScalar)} -> {Pct(start)} ({(first ? "this output is used for the first time: it starts quietly" : "the volume this output had in this mode")})");
                v.MasterVolumeLevelScalar = start;
            }
            CableVolume = StartedWith = v.MasterVolumeLevelScalar;
            var gain = v.Mute ? 0f : (float)Math.Pow(10, Math.Max(v.MasterVolumeLevel, -100) / 20);
            return gain;
        }
        catch { return null; }
    }

    private static string Pct(float v) => $"{v * 100:0}%";

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            _cable = null; _phones = null;
            try { _cableDevice?.Dispose(); } catch { }
            try { _phonesDevice?.Dispose(); } catch { }
            _cableDevice = null; _phonesDevice = null;
        }
    }
}
