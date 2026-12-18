namespace Sidebar.Audio;

/// <summary>
/// Connects two audio devices with their own clocks. The writer (capture side) adds frames, the reader
/// (playback side) takes them at its own rate. The reader resamples by linear interpolation and nudges the
/// ratio so the buffer stays at its target fill: no clicks from slowly drifting clocks, no growing latency.
/// </summary>
internal sealed class DriftBuffer
{
    private readonly object _gate = new();
    private readonly int _channels;
    private readonly float[] _ring;
    private readonly int _capacity; // in frames
    private long _write, _readFrame;
    private double _frac;
    private readonly double _baseRatio;
    private readonly int _target;
    private double _ratioTrim;
    private bool _primed;

    public DriftBuffer(int channels, int inRate, int outRate, int targetFrames)
    {
        _channels = channels;
        _capacity = Math.Max(targetFrames * 8, 4096);
        _ring = new float[_capacity * channels];
        _baseRatio = (double)inRate / outRate;
        _target = targetFrames;
    }

    public int Channels => _channels;

    /// <summary>Adds frames (interleaved). Drops the oldest frames if the reader stopped reading.</summary>
    public void Write(float[] interleaved, int frames)
    {
        lock (_gate)
        {
            for (var f = 0; f < frames; f++)
            {
                var slot = (int)(_write % _capacity) * _channels;
                Array.Copy(interleaved, f * _channels, _ring, slot, _channels);
                _write++;
            }
            if (_write - _readFrame > _capacity - 2) { _readFrame = _write - _target; _frac = 0; }
        }
    }

    /// <summary>Fills output (interleaved, same channel count) with frames; silence while too little is buffered.</summary>
    public void Read(float[] output, int offset, int frames)
    {
        lock (_gate)
        {
            var available = _write - _readFrame;
            if (!_primed)
            {
                if (available < _target) { Array.Clear(output, offset, frames * _channels); return; }
                _primed = true;
            }

            // Proportional control on the fill level: at most ±0.5 % speed change, inaudible.
            var error = (available - _target) / (double)_target;
            _ratioTrim = 0.98 * _ratioTrim + 0.02 * Math.Clamp(error * 0.002, -0.005, 0.005);
            var step = _baseRatio * (1 + _ratioTrim);

            for (var f = 0; f < frames; f++)
            {
                if (_write - _readFrame < 2)
                {
                    // Underrun: fill with silence and start again at the target fill.
                    Array.Clear(output, offset + f * _channels, (frames - f) * _channels);
                    _primed = false;
                    return;
                }
                var a = (int)(_readFrame % _capacity) * _channels;
                var b = (int)((_readFrame + 1) % _capacity) * _channels;
                var t = (float)_frac;
                for (var c = 0; c < _channels; c++)
                    output[offset + f * _channels + c] = _ring[a + c] + (_ring[b + c] - _ring[a + c]) * t;

                _frac += step;
                var whole = (long)_frac;
                _readFrame += whole;
                _frac -= whole;
            }
        }
    }
}
