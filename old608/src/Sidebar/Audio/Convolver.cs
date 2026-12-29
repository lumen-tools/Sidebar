using System.Numerics;

namespace Sidebar.Audio;

/// <summary>Radix-2 complex FFT on separate real/imaginary arrays (in place).</summary>
internal sealed class Fft
{
    private readonly int _n;
    private readonly int[] _rev;
    private readonly float[] _cos, _sin;

    public Fft(int n)
    {
        if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("FFT size must be a power of two");
        _n = n;
        _rev = new int[n];
        var bits = (int)Math.Log2(n);
        for (var i = 0; i < n; i++)
        {
            var r = 0;
            for (var b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
        _cos = new float[n / 2];
        _sin = new float[n / 2];
        for (var i = 0; i < n / 2; i++)
        {
            _cos[i] = (float)Math.Cos(2 * Math.PI * i / n);
            _sin[i] = (float)Math.Sin(2 * Math.PI * i / n);
        }
    }

    /// <summary>Forward transform when inverse is false. The inverse is not scaled by 1/n.</summary>
    public void Transform(float[] re, float[] im, bool inverse)
    {
        var n = _n;
        for (var i = 0; i < n; i++)
        {
            var j = _rev[i];
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        var sign = inverse ? 1f : -1f;
        for (var size = 2; size <= n; size <<= 1)
        {
            var half = size >> 1;
            var step = n / size;
            for (var start = 0; start < n; start += size)
            {
                for (var k = 0; k < half; k++)
                {
                    var wr = _cos[k * step];
                    var wi = sign * _sin[k * step];
                    var a = start + k;
                    var b = a + half;
                    var tr = re[b] * wr - im[b] * wi;
                    var ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}

/// <summary>
/// Uniformly partitioned overlap-save convolution of several inputs into two outputs (the two ears).
/// Every input has one impulse response per ear; all products are summed in the frequency domain, so each
/// block costs one FFT per input and one inverse FFT per ear. The block size is the chain's buffer size (as a VST host
/// hands its buffer to a convolver plugin): smaller blocks mean less delay and more CPU, larger ones the opposite.
/// </summary>
internal sealed class BinauralConvolver
{
    public int Block { get; }
    private readonly int N, Bins, Padded;

    private readonly Fft _fft;
    private readonly int _inputs, _partitions;
    // [input][ear][partition] -> spectrum (re, im)
    private readonly float[][][][] _hRe, _hIm;
    // [input][slot] -> spectrum of an input frame (frequency-domain delay line)
    private readonly float[][][] _xRe, _xIm;
    private readonly float[][] _history; // last block of each input (overlap-save)
    private int _head;

    private readonly float[] _re, _im;
    private readonly float[] _accRe, _accIm;

    /// <param name="impulses">[input][ear] impulse response, all of equal length.</param>
    /// <param name="block">Block size in samples, a power of two (64 to 1024).</param>
    public BinauralConvolver(float[][][] impulses, int block = 256)
    {
        if (block < 16 || (block & (block - 1)) != 0) throw new ArgumentException("block size must be a power of two");
        Block = block;
        N = block * 2;
        Bins = N / 2 + 1;
        Padded = (Bins + Vector<float>.Count - 1) / Vector<float>.Count * Vector<float>.Count;
        _fft = new Fft(N);
        _re = new float[N]; _im = new float[N];
        _accRe = new float[Padded]; _accIm = new float[Padded];

        _inputs = impulses.Length;
        var length = impulses.Max(i => Math.Max(i[0].Length, i[1].Length));
        _partitions = Math.Max(1, (length + Block - 1) / Block);

        _hRe = new float[_inputs][][][];
        _hIm = new float[_inputs][][][];
        for (var s = 0; s < _inputs; s++)
        {
            _hRe[s] = new float[2][][];
            _hIm[s] = new float[2][][];
            for (var ear = 0; ear < 2; ear++)
            {
                _hRe[s][ear] = new float[_partitions][];
                _hIm[s][ear] = new float[_partitions][];
                var h = impulses[s][ear];
                for (var p = 0; p < _partitions; p++)
                {
                    Array.Clear(_re);
                    Array.Clear(_im);
                    for (var i = 0; i < Block; i++)
                    {
                        var idx = p * Block + i;
                        if (idx < h.Length) _re[i] = h[idx];
                    }
                    _fft.Transform(_re, _im, inverse: false);
                    var r = new float[Padded];
                    var m = new float[Padded];
                    Array.Copy(_re, r, Bins);
                    Array.Copy(_im, m, Bins);
                    _hRe[s][ear][p] = r;
                    _hIm[s][ear][p] = m;
                }
            }
        }

        _xRe = new float[_inputs][][];
        _xIm = new float[_inputs][][];
        _history = new float[_inputs][];
        for (var s = 0; s < _inputs; s++)
        {
            _xRe[s] = new float[_partitions][];
            _xIm[s] = new float[_partitions][];
            for (var p = 0; p < _partitions; p++)
            {
                _xRe[s][p] = new float[Padded];
                _xIm[s][p] = new float[Padded];
            }
            _history[s] = new float[Block];
        }
    }

    /// <summary>Processes one block. input[s] holds Block samples of input s; left/right receive Block samples.</summary>
    public void Process(float[][] input, float[] left, float[] right)
    {
        _head = (_head + _partitions - 1) % _partitions;
        for (var s = 0; s < _inputs; s++)
        {
            // Frame = previous block followed by the new block.
            Array.Copy(_history[s], 0, _re, 0, Block);
            Array.Copy(input[s], 0, _re, Block, Block);
            Array.Clear(_im);
            Array.Copy(input[s], _history[s], Block);
            _fft.Transform(_re, _im, inverse: false);
            Array.Copy(_re, _xRe[s][_head], Bins);
            Array.Copy(_im, _xIm[s][_head], Bins);
        }

        Ear(0, left);
        Ear(1, right);
    }

    private void Ear(int ear, float[] output)
    {
        Array.Clear(_accRe);
        Array.Clear(_accIm);
        var vc = Vector<float>.Count;
        for (var s = 0; s < _inputs; s++)
        {
            for (var p = 0; p < _partitions; p++)
            {
                var slot = (_head + p) % _partitions;
                var xr = _xRe[s][slot]; var xi = _xIm[s][slot];
                var hr = _hRe[s][ear][p]; var hi = _hIm[s][ear][p];
                for (var k = 0; k < Padded; k += vc)
                {
                    var a = new Vector<float>(xr, k); var b = new Vector<float>(xi, k);
                    var c = new Vector<float>(hr, k); var d = new Vector<float>(hi, k);
                    (new Vector<float>(_accRe, k) + a * c - b * d).CopyTo(_accRe, k);
                    (new Vector<float>(_accIm, k) + a * d + b * c).CopyTo(_accIm, k);
                }
            }
        }

        // Rebuild the full spectrum from the half spectrum (real signal) and transform back.
        for (var k = 0; k < Bins; k++) { _re[k] = _accRe[k]; _im[k] = _accIm[k]; }
        for (var k = Bins; k < N; k++) { _re[k] = _accRe[N - k]; _im[k] = -_accIm[N - k]; }
        _fft.Transform(_re, _im, inverse: true);
        var scale = 1f / N;
        for (var i = 0; i < Block; i++) output[i] = _re[Block + i] * scale; // overlap-save: keep the second half
    }
}

/// <summary>RBJ biquad low-pass (used for the LFE channel).</summary>
internal sealed class LowPass
{
    private readonly float _b0, _b1, _b2, _a1, _a2;
    private float _x1, _x2, _y1, _y2;

    public LowPass(double cutoff, double sampleRate, double q = 0.707)
    {
        var w0 = 2 * Math.PI * cutoff / sampleRate;
        var alpha = Math.Sin(w0) / (2 * q);
        var cos = Math.Cos(w0);
        var a0 = 1 + alpha;
        _b0 = (float)((1 - cos) / 2 / a0);
        _b1 = (float)((1 - cos) / a0);
        _b2 = _b0;
        _a1 = (float)(-2 * cos / a0);
        _a2 = (float)((1 - alpha) / a0);
    }

    public float Next(float x)
    {
        var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
        return y;
    }
}

/// <summary>
/// Keeps the output below the ceiling without a crackle: it looks 2 ms ahead, goes down gradually, stays down for 25 ms
/// (longer than half a wave of a bass note) and comes back slowly. The old way, down within a single sample at every
/// peak, put audible edges into a hard kick.
/// </summary>
internal sealed class Limiter
{
    private readonly float _ceiling, _release;
    private readonly int _ahead, _holdFor;
    private readonly float[] _left, _right, _gains;
    private double _sum;
    private float _gain = 1f;
    private int _hold, _pos;

    public Limiter(double sampleRate, float ceiling = 0.89f)
    {
        _ceiling = ceiling;
        _ahead = Math.Max(1, (int)(0.002 * sampleRate));
        _holdFor = Math.Max(_ahead, (int)(0.025 * sampleRate));
        _release = (float)Math.Exp(-1.0 / (0.15 * sampleRate));
        _left = new float[_ahead];
        _right = new float[_ahead];
        _gains = new float[_ahead];
        Array.Fill(_gains, 1f);
        _sum = _ahead;
    }

    public void Process(float[] left, float[] right, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var peak = Math.Max(Math.Abs(left[i]), Math.Abs(right[i]));
            var need = peak > _ceiling ? _ceiling / peak : 1f;
            if (need <= _gain) { _gain = need; _hold = _holdFor; }
            else if (_hold > 0) _hold--;
            else _gain = need + (_gain - need) * _release;
            _sum += (double)_gain - _gains[_pos];
            _gains[_pos] = _gain; _left[_pos] = left[i]; _right[_pos] = right[i];
            _pos = _pos + 1 < _ahead ? _pos + 1 : 0; // now the oldest one
            var g = (float)(_sum / _ahead);
            left[i] = _left[_pos] * g;
            right[i] = _right[_pos] * g;
        }
    }
}
