namespace Sidebar.Audio;

/// <summary>
/// A FIFO between two audio clocks (as Virtual Surround Host's "Direct" device): the capture side writes, the output
/// side reads with a very slightly varied speed, so the buffer always stays at its target fill. Without this, the two
/// devices' clocks drift apart and every few minutes the buffer runs over or empty, which is heard as a click.
/// <list type="bullet">
/// <item>Target fill: one block of each side plus 10 ms of reserve for irregular delivery.</item>
/// <item>PI control on the smoothed fill level (time constant about 20 s), at most ±0.2 % speed change.</item>
/// <item>Runs empty: silence, then it refills with 5 ms more reserve, so an irregular device settles at a level that suits it.</item>
/// <item>Far too full (the output paused): the excess is dropped instead of lagging behind.</item>
/// <item>Cubic (Hermite) interpolation for the speed change.</item>
/// </list>
/// </summary>
internal sealed class DriftBuffer
{
    private const double Kp = 0.05, Ki = Kp * Kp / 4.0; // critically damped
    private const double MaxDeviation = 0.002;           // ±0.2 % (real drift: about 0.01 %)
    private const double SmoothingSeconds = 1.0;

    private readonly object _gate = new();
    private readonly int _channels, _capacity, _maxTarget;
    private readonly float[] _ring;
    private readonly double _baseRatio, _sampleRate;
    private long _write, _read; // frame counters
    private double _frac, _ratio = 1, _integral, _filteredFill;
    private int _target;
    private bool _primed;
    private int _dropouts;

    /// <param name="writeBlock">Frames the writer adds at a time (the processing block).</param>
    /// <param name="readBlock">Frames the reader takes at a time (the output device's buffer).</param>
    public DriftBuffer(int channels, int inRate, int outRate, int writeBlock, int readBlock = 0)
    {
        _channels = channels;
        _sampleRate = inRate;
        _baseRatio = (double)inRate / outRate;
        _target = Math.Max(64, writeBlock) + Math.Max(64, readBlock > 0 ? readBlock : writeBlock) + (int)(0.010 * inRate);
        _capacity = Math.Max(_target * 4, inRate / 2);
        _maxTarget = _capacity / 3;
        _ring = new float[_capacity * channels];
    }

    public int Channels => _channels;
    public int TargetFill { get { lock (_gate) return _target; } }
    public int TakeDropouts() { lock (_gate) { var d = _dropouts; _dropouts = 0; return d; } }

    public void Write(float[] interleaved, int frames)
    {
        lock (_gate)
        {
            var free = _capacity - (int)(_write - _read) - 4;
            if (frames > free) { _dropouts++; frames = Math.Max(0, free); } // full: the reader stopped or fell far behind
            for (var f = 0; f < frames; f++)
            {
                var slot = (int)(_write % _capacity) * _channels;
                Array.Copy(interleaved, f * _channels, _ring, slot, _channels);
                _write++;
            }
        }
    }

    public void Read(float[] output, int offset, int frames)
    {
        lock (_gate)
        {
            var ready = (int)(_write - _read);
            if (!_primed)
            {
                // Start (or restart after running empty) only once the target fill is reached.
                if (ready < _target) { Array.Clear(output, offset, frames * _channels); return; }
                _primed = true;
                _filteredFill = ready;
                _frac = 0;
            }

            // Far too full (e.g. the output device paused): drop the excess instead of lagging behind.
            if (ready > _target * 3)
            {
                _read = _write - _target;
                ready = _target;
                _filteredFill = _target;
                _dropouts++;
            }

            var step = _baseRatio * _ratio;
            var need = (int)Math.Ceiling(frames * step + _frac) + 3;
            if (ready < need)
            {
                // Ran empty (the input came late or stopped): silence, then refill with 5 ms more reserve.
                _target = Math.Min(_maxTarget, _target + (int)(0.005 * _sampleRate));
                _primed = false;
                _dropouts++;
                Array.Clear(output, offset, frames * _channels);
                return;
            }

            for (var f = 0; f < frames; f++)
            {
                // Cubic Hermite between frames 1 and 2 of p0..p3.
                var i0 = (int)((_read - 1 + _capacity) % _capacity) * _channels;
                var i1 = (int)(_read % _capacity) * _channels;
                var i2 = (int)((_read + 1) % _capacity) * _channels;
                var i3 = (int)((_read + 2) % _capacity) * _channels;
                var t = (float)_frac;
                for (var c = 0; c < _channels; c++)
                {
                    float p0 = _ring[i0 + c], p1 = _ring[i1 + c], p2 = _ring[i2 + c], p3 = _ring[i3 + c];
                    var a = -0.5f * p0 + 1.5f * p1 - 1.5f * p2 + 0.5f * p3;
                    var b = p0 - 2.5f * p1 + 2f * p2 - 0.5f * p3;
                    var cc = -0.5f * p0 + 0.5f * p2;
                    output[offset + f * _channels + c] = ((a * t + b) * t + cc) * t + p1;
                }
                _frac += step;
                var whole = (long)_frac;
                _read += whole;
                _frac -= whole;
            }

            // Keep the smoothed fill at the target by reading slightly faster or slower (PI control).
            var dt = frames / _sampleRate;
            _filteredFill += ((_write - _read) - _filteredFill) * Math.Min(1.0, dt / SmoothingSeconds);
            var error = (_filteredFill - _target) / _sampleRate; // seconds of audio too many (+) or too few (-)
            _integral = Math.Clamp(_integral + Ki * error * dt, -MaxDeviation, MaxDeviation);
            _ratio = 1.0 + Math.Clamp(Kp * error + _integral, -MaxDeviation, MaxDeviation);
        }
    }
}
