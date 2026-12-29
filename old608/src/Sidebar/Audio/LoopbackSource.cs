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

    /// <summary>Windows closed the stream: the device's format or layout changed, or its driver restarted.</summary>
    private const int DeviceInvalidated = unchecked((int)0x88890004);

    /// <summary>One open pair of streams on the device: the silent render stream and the loopback capture.</summary>
    private sealed class Session : IDisposable
    {
        public AudioClient Capture = null!, Render = null!;
        public AudioCaptureClient CaptureService = null!;
        public AudioRenderClient RenderService = null!;
        public int RenderFrames;
        public SampleFormat Format;
        public int Channels, SampleRate;

        public void Dispose()
        {
            try { Capture?.Stop(); } catch { }
            try { Render?.Stop(); } catch { }
            try { Capture?.Dispose(); } catch { }
            try { Render?.Dispose(); } catch { }
        }
    }

    private Session Open(MMDeviceEnumerator enumerator, AutoResetEvent ready)
    {
        var session = new Session();
        try
        {
            var device = enumerator.GetDevice(_deviceId);
            session.Capture = device.AudioClient;
            session.Render = device.AudioClient;
            var mix = session.Capture.MixFormat;
            session.Channels = mix.Channels;
            session.SampleRate = mix.SampleRate;
            session.Render.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 0, 0, mix, Guid.Empty);
            session.Render.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            session.Capture.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 2_000_000 /* 200 ms */, 0, mix, Guid.Empty);
            session.RenderService = session.Render.AudioRenderClient;
            session.CaptureService = session.Capture.AudioCaptureClient;
            session.RenderFrames = session.Render.BufferSize;
            session.RenderService.GetBuffer(session.RenderFrames);
            session.RenderService.ReleaseBuffer(session.RenderFrames, AudioClientBufferFlags.Silent);
            session.Render.Start();
            session.Capture.Start();
            session.Format = Parse(mix);
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    /// <summary>
    /// After Windows closed the stream: opens it again on the same device, right away, as long as the device still
    /// has the channels and sample rate this source was made for (everything after it is built for those). Then the
    /// rest of the chain (headphones, ASIO) keeps running and only a few milliseconds are missing. Null if the format
    /// is different now or the device does not come back within 2 s: then the chain has to be built anew.
    /// </summary>
    private Session? Reopen(MMDeviceEnumerator enumerator, AutoResetEvent ready)
    {
        var since = DateTime.UtcNow;
        Exception? last = null;
        while (!_stop && DateTime.UtcNow - since < TimeSpan.FromSeconds(2))
        {
            try
            {
                var session = Open(enumerator, ready);
                if (session.Channels != Channels || session.SampleRate != SampleRate)
                {
                    Log.Info($"[surround] Hi-Fi Cable Input changed to {session.Channels} ch, {session.SampleRate} Hz: the chain is built anew");
                    session.Dispose();
                    return null;
                }
                Log.Info($"[surround] Windows closed the Hi-Fi Cable stream: opened again in {(DateTime.UtcNow - since).TotalMilliseconds:0} ms");
                return session;
            }
            catch (Exception ex) { last = ex; Thread.Sleep(50); }
        }
        if (last is not null && !_stop) Log.Info($"[surround] Hi-Fi Cable stream could not be opened again within 2 s: {last.Message}");
        return null;
    }

    private void Run(ManualResetEventSlim started, Action<Exception> startFailed)
    {
        Session? session = null;
        using var ready = new AutoResetEvent(false);
        MMDeviceEnumerator? enumerator = null;
        // The surround (convolution) runs on this thread: real-time priority, so a busy game cannot make it late.
        var mmcss = Native.ProAudioThread();
        if (mmcss == IntPtr.Zero) Log.Once("mmcss", $"[surround] Windows did not give the audio thread its \"Pro Audio\" priority ({Marshal.GetLastWin32Error()})");
        try
        {
            enumerator = new MMDeviceEnumerator();
            session = Open(enumerator, ready);
            started.Set();

            var samples = new float[Channels * 4096];
            while (!_stop)
            {
                try
                {
                    ready.WaitOne(100);
                    // Keep the silent stream topped up.
                    var padding = session.Render.CurrentPadding;
                    if (session.RenderFrames > padding)
                    {
                        session.RenderService.GetBuffer(session.RenderFrames - padding);
                        session.RenderService.ReleaseBuffer(session.RenderFrames - padding, AudioClientBufferFlags.Silent);
                    }
                    // Collect every recorded packet.
                    while (!_stop && session.CaptureService.GetNextPacketSize() > 0)
                    {
                        var data = session.CaptureService.GetBuffer(out var frames, out var flags);
                        if (samples.Length < frames * Channels) samples = new float[frames * Channels];
                        if ((flags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero) Array.Clear(samples, 0, frames * Channels);
                        else Convert(data, frames, session.Format, samples);
                        session.CaptureService.ReleaseBuffer(frames);
                        if (frames > 0) Data?.Invoke(samples, frames);
                    }
                }
                catch (COMException ex) when (ex.HResult == DeviceInvalidated && !_stop)
                {
                    // Windows closed the stream (e.g. a while after Hi-Fi Cable's layout changed): open it again in
                    // place instead of rebuilding the whole chain.
                    session.Dispose();
                    session = null;
                    session = Reopen(enumerator, ready) ?? throw ex;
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
            session?.Dispose();
            try { enumerator?.Dispose(); } catch { }
            if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    internal readonly record struct SampleFormat(bool Float, int Bytes, int BlockAlign);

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
