using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Sidebar.Audio;

/// <summary>
/// WASAPI loopback of a playback device (Hi-Fi Cable Input), as Virtual Surround Host does it: a silent stream is played
/// into the same device, so it keeps delivering audio while nothing else plays, and that stream's events (in the
/// device's own rhythm) tell when to collect the recorded audio. No polling timer, no gaps at the start and end of a
/// sound. Runs on its own time-critical thread; the recording side of the cable is not needed.
/// </summary>
internal sealed class LoopbackSource : IDisposable
{
    private readonly string _deviceId;
    private Thread? _thread;
    private volatile bool _stop;

    public int SampleRate { get; }
    public int Channels { get; }

    /// <summary>Interleaved float samples and the number of frames, on the capture thread.</summary>
    public event Action<float[], int>? Data;

    /// <summary>The stream broke off (device removed, format changed, ...). Not raised for <see cref="Dispose"/>.</summary>
    public event Action<Exception>? Failed;

    /// <param name="device">Only its id and format are taken here: COM objects cannot cross from the caller's thread
    /// (STA) to the capture thread (MTA), so that thread opens the device itself.</param>
    public LoopbackSource(MMDevice device)
    {
        _deviceId = device.ID;
        var mix = device.AudioClient.MixFormat;
        SampleRate = mix.SampleRate;
        Channels = mix.Channels;
    }

    public void Start()
    {
        _stop = false;
        // Not disposed here: the capture thread may still set it after a slow start (the timeout below).
        var started = new ManualResetEventSlim();
        Exception? startError = null;
        _thread = new Thread(() => Run(started, e => startError = e)) { IsBackground = true, Name = "Sidebar.Loopback", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!started.Wait(5000)) { Dispose(); throw new TimeoutException("loopback did not start within 5 s"); }
        if (startError is not null) { Dispose(); throw new InvalidOperationException("loopback could not start: " + startError.Message, startError); }
    }

    private void Run(ManualResetEventSlim started, Action<Exception> startFailed)
    {
        AudioClient? capture = null, render = null;
        using var ready = new AutoResetEvent(false);
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(_deviceId);
            capture = device.AudioClient;
            render = device.AudioClient;
            var mix = capture.MixFormat;
            render.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 0, 0, mix, Guid.Empty);
            render.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            capture.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 2_000_000 /* 200 ms */, 0, mix, Guid.Empty);
            var renderService = render.AudioRenderClient;
            var captureService = capture.AudioCaptureClient;
            var renderFrames = render.BufferSize;
            renderService.GetBuffer(renderFrames);
            renderService.ReleaseBuffer(renderFrames, AudioClientBufferFlags.Silent);
            render.Start();
            capture.Start();

            var format = Parse(mix);
            started.Set();

            var samples = new float[Channels * 4096];
            while (!_stop)
            {
                ready.WaitOne(100);
                // Keep the silent stream topped up.
                var padding = render.CurrentPadding;
                if (renderFrames > padding)
                {
                    renderService.GetBuffer(renderFrames - padding);
                    renderService.ReleaseBuffer(renderFrames - padding, AudioClientBufferFlags.Silent);
                }
                // Collect every recorded packet.
                while (!_stop && captureService.GetNextPacketSize() > 0)
                {
                    var data = captureService.GetBuffer(out var frames, out var flags);
                    if (samples.Length < frames * Channels) samples = new float[frames * Channels];
                    if ((flags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero) Array.Clear(samples, 0, frames * Channels);
                    else Convert(data, frames, format, samples);
                    captureService.ReleaseBuffer(frames);
                    if (frames > 0) Data?.Invoke(samples, frames);
                }
            }
        }
        catch (Exception ex)
        {
            if (!started.IsSet) { startFailed(ex); started.Set(); }
            else if (!_stop) { Log.Error("[surround] loopback stopped", ex); Failed?.Invoke(ex); }
        }
        finally
        {
            try { capture?.Stop(); } catch { }
            try { render?.Stop(); } catch { }
            try { capture?.Dispose(); } catch { }
            try { render?.Dispose(); } catch { }
            try { enumerator?.Dispose(); } catch { }
        }
    }

    private readonly record struct SampleFormat(bool Float, int Bytes, int BlockAlign);

    private static SampleFormat Parse(WaveFormat w)
    {
        var isFloat = w.Encoding == WaveFormatEncoding.IeeeFloat
            || (w is WaveFormatExtensible x && x.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        return new SampleFormat(isFloat, w.BitsPerSample / 8, w.BlockAlign);
    }

    private void Convert(IntPtr data, int frames, SampleFormat f, float[] dest)
    {
        var n = frames * Channels;
        if (f.Float && f.Bytes == 4 && f.BlockAlign == Channels * 4) { Marshal.Copy(data, dest, 0, n); return; }
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < Channels; c++)
            {
                var p = data + i * f.BlockAlign + c * f.Bytes;
                dest[i * Channels + c] = f switch
                {
                    { Float: true, Bytes: 4 } => BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p)),
                    { Float: true } => (float)BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p)),
                    { Bytes: 2 } => Marshal.ReadInt16(p) / 32768f,
                    { Bytes: 3 } => ((Marshal.ReadByte(p) << 8) | (Marshal.ReadByte(p + 1) << 16) | (Marshal.ReadByte(p + 2) << 24)) / 2147483648f,
                    _ => Marshal.ReadInt32(p) / 2147483648f,
                };
            }
    }

    public void Dispose()
    {
        _stop = true;
        try { _thread?.Join(2000); } catch { }
        _thread = null;
    }
}
