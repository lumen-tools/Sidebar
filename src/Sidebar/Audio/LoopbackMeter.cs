using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Sidebar.Audio;

/// <summary>
/// The channel meter while surround is off, as in Live Meter: records what Windows plays to its default output
/// (WASAPI loopback) and keeps the peak of every channel. Runs only while the panel is open.
/// </summary>
internal sealed class LoopbackMeter : IDisposable
{
    private readonly object _lock = new();
    private WasapiLoopbackCapture? _capture;
    private string _deviceId = "";
    private float[] _peaks = new float[8];
    private int _channels;
    private uint _mask;
    private DateTime _lastDeviceCheck;

    public string Device { get; private set; } = "";
    public bool Running => _capture is not null;

    private DateTime _retryAfter;

    public void Start()
    {
        if (_capture is null && DateTime.UtcNow < _retryAfter) return; // no output to measure: try again in a moment
        _retryAfter = DateTime.UtcNow.AddSeconds(2);
        try
        {
            using var e = new MMDeviceEnumerator();
            var device = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_capture is not null && device.ID == _deviceId) return;
            Stop();
            var capture = new WasapiLoopbackCapture(device);
            var format = capture.WaveFormat;
            if (format.Encoding != WaveFormatEncoding.IeeeFloat && format is not WaveFormatExtensible) { capture.Dispose(); return; }
            lock (_lock)
            {
                _channels = format.Channels;
                _mask = format is WaveFormatExtensible ext ? ChannelMask(ext) : 0;
                _peaks = new float[Math.Max(1, _channels)];
            }
            capture.DataAvailable += (_, a) =>
            {
                var channels = _channels;
                if (channels == 0 || format.BitsPerSample != 32) return;
                var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(a.Buffer.AsSpan(0, a.BytesRecorded));
                lock (_lock)
                {
                    var peaks = _peaks;
                    for (var i = 0; i < samples.Length; i++)
                    {
                        var c = i % channels;
                        var v = Math.Abs(samples[i]);
                        if (c < peaks.Length && v > peaks[c]) peaks[c] = v;
                    }
                }
            };
            capture.StartRecording();
            _capture = capture;
            _deviceId = device.ID;
            Device = device.FriendlyName;
            Log.Clear("meter");
            _lastDeviceCheck = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            Log.Once("meter", "[meter] the Windows output could not be measured: " + ex.Message); // retried every 2 s
        }
    }

    /// <summary>Names (L, R, C, Lfe, Lss, Rss, Lrs, Rrs …) and peaks since the last call. Follows the default output.</summary>
    public (string[] Names, float[] Levels)? Take()
    {
        if (_capture is null) return null;
        if ((DateTime.UtcNow - _lastDeviceCheck).TotalSeconds > 1)
        {
            _lastDeviceCheck = DateTime.UtcNow;
            Start(); // switches to a new default output, if there is one
        }
        int channels; uint mask; float[] peaks;
        lock (_lock)
        {
            channels = _channels;
            mask = _mask;
            peaks = (float[])_peaks.Clone();
            Array.Clear(_peaks);
        }
        if (channels == 0) return null;
        var order = Order(channels, mask);
        return (order.Select(o => o.Name).ToArray(), order.Select(o => Math.Min(1f, o.Index < peaks.Length ? peaks[o.Index] : 0f)).ToArray());
    }

    /// <summary>Display order as in Live Meter and Virtual Surround Host.</summary>
    private static (int Index, string Name)[] Order(int channels, uint mask)
    {
        if (channels >= 8) return [(0, "L"), (1, "R"), (2, "C"), (3, "Lfe"), (6, "Lss"), (7, "Rss"), (4, "Lrs"), (5, "Rrs")];
        if (channels == 6) return [(0, "L"), (1, "R"), (2, "C"), (3, "Lfe"), (4, "Ls"), (5, "Rs")];
        if (channels == 2) return [(0, "L"), (1, "R")];
        if (channels == 1) return [(0, "M")];
        _ = mask;
        return Enumerable.Range(0, Math.Min(channels, 8)).Select(i => (i, (i + 1).ToString())).ToArray();
    }

    private static uint ChannelMask(WaveFormatExtensible ext)
    {
        try
        {
            var field = typeof(WaveFormatExtensible).GetField("dwChannelMask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return field?.GetValue(ext) is int m ? (uint)m : 0;
        }
        catch { return 0; }
    }

    public void Stop()
    {
        var capture = _capture;
        _capture = null;
        _deviceId = "";
        if (capture is null) return;
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
    }

    public void Dispose() => Stop();
}
