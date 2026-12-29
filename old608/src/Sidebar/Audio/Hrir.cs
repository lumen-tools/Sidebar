using System.IO;

namespace Sidebar.Audio;

/// <summary>The seven virtual speakers of a 7.1 layout (LFE is not convolved).</summary>
public enum Speaker { FL, FR, FC, BL, BR, SL, SR }

/// <summary>
/// A HeSuVi-style impulse response set: 14 channels (or 7 symmetric ones), two per virtual speaker.
/// Loaded the same way the Headphone Surround plugin prepares it: every speaker is normalised to the same
/// energy, so all presets play at the same loudness while each speaker keeps its interaural level difference.
/// </summary>
public sealed class Hrir
{
    // HeSuVi channel order: FL-L, FL-R, SL-L, SL-R, BL-L, BL-R, FC-L, FR-R, FR-L, SR-R, SR-L, BR-R, BR-L, FC-R.
    // Per speaker: (channel for the left ear, channel for the right ear).
    private static readonly Dictionary<Speaker, (int Left, int Right)> Channels = new()
    {
        [Speaker.FL] = (0, 1),
        [Speaker.SL] = (2, 3),
        [Speaker.BL] = (4, 5),
        [Speaker.FC] = (6, 13),
        [Speaker.FR] = (8, 7),
        [Speaker.SR] = (10, 9),
        [Speaker.BR] = (12, 11),
    };

    public int SampleRate { get; }
    /// <summary>[speaker][ear] impulse response.</summary>
    public float[][][] Impulses { get; }

    private Hrir(int rate, float[][][] impulses) { SampleRate = rate; Impulses = impulses; }

    public static Hrir Load(string path, int targetRate)
    {
        var (rate, data) = ReadWav(path);
        if (data.Length == 7) data = data.Concat(data.Select(c => (float[])c.Clone())).ToArray();
        if (data.Length != 14) throw new InvalidDataException($"Expected a 7 or 14 channel HeSuVi file, got {data.Length} channels");

        var impulses = new float[7][][];
        foreach (var (speaker, (l, r)) in Channels)
        {
            var left = data[l];
            var right = data[r];
            double energy = 0;
            foreach (var x in left) energy += x * x;
            foreach (var x in right) energy += x * x;
            if (energy <= 1e-12) throw new InvalidDataException("The file contains silent channels");
            var g = (float)(1 / Math.Sqrt(energy));
            impulses[(int)speaker] =
            [
                Resample(left.Select(x => x * g).ToArray(), rate, targetRate),
                Resample(right.Select(x => x * g).ToArray(), rate, targetRate),
            ];
        }
        return new Hrir(targetRate, impulses);
    }

    /// <summary>Windowed-sinc resampling, done once when a preset is loaded.</summary>
    private static float[] Resample(float[] x, int from, int to)
    {
        if (from == to) return x;
        var ratio = (double)to / from;
        var n = (int)Math.Ceiling(x.Length * ratio);
        var y = new float[n];
        var cutoff = Math.Min(1.0, ratio);
        const int half = 32;
        for (var i = 0; i < n; i++)
        {
            var t = i / ratio;
            var center = (int)Math.Floor(t);
            double sum = 0;
            for (var k = center - half + 1; k <= center + half; k++)
            {
                if (k < 0 || k >= x.Length) continue;
                var d = t - k;
                var sinc = Math.Abs(d) < 1e-9 ? 1.0 : Math.Sin(Math.PI * d * cutoff) / (Math.PI * d * cutoff);
                var w = 0.5 * (1 + Math.Cos(Math.PI * d / half)); // Hann window
                sum += x[k] * sinc * w * cutoff;
            }
            y[i] = (float)sum;
        }
        return y;
    }

    /// <summary>Reads PCM 16/24/32-bit or IEEE float 32-bit WAV files (WAVE_FORMAT_EXTENSIBLE included).</summary>
    private static (int Rate, float[][] Channels) ReadWav(string path)
    {
        using var br = new BinaryReader(File.OpenRead(path));
        if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException("Not a WAV file");
        br.ReadUInt32();
        if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException("Not a WAV file");

        int channels = 0, rate = 0, bits = 0, format = 0;
        byte[]? data = null;
        while (br.BaseStream.Position + 8 <= br.BaseStream.Length)
        {
            var id = new string(br.ReadChars(4));
            var size = br.ReadUInt32();
            var next = br.BaseStream.Position + size + (size & 1);
            if (id == "fmt ")
            {
                format = br.ReadUInt16();
                channels = br.ReadUInt16();
                rate = (int)br.ReadUInt32();
                br.ReadUInt32();
                br.ReadUInt16();
                bits = br.ReadUInt16();
                if (format == 0xFFFE && size >= 40)
                {
                    br.ReadUInt16(); br.ReadUInt16(); br.ReadUInt32();
                    format = br.ReadUInt16(); // first two bytes of the sub-format GUID: 1 = PCM, 3 = float
                }
            }
            else if (id == "data")
            {
                data = br.ReadBytes((int)Math.Min(size, br.BaseStream.Length - br.BaseStream.Position));
            }
            br.BaseStream.Position = Math.Min(next, br.BaseStream.Length);
        }
        if (data is null || channels == 0) throw new InvalidDataException("WAV file without audio data");

        var bytes = bits / 8;
        var frames = data.Length / (bytes * channels);
        var result = new float[channels][];
        for (var c = 0; c < channels; c++) result[c] = new float[frames];
        for (var f = 0; f < frames; f++)
            for (var c = 0; c < channels; c++)
            {
                var o = (f * channels + c) * bytes;
                result[c][f] = (format, bits) switch
                {
                    (3, 32) => BitConverter.ToSingle(data, o),
                    (1, 16) => BitConverter.ToInt16(data, o) / 32768f,
                    (1, 24) => ((data[o] | (data[o + 1] << 8) | (data[o + 2] << 16)) << 8 >> 8) / 8388608f,
                    (1, 32) => BitConverter.ToInt32(data, o) / 2147483648f,
                    _ => throw new InvalidDataException($"Unsupported WAV format {format}/{bits} bit"),
                };
            }
        return (rate, result);
    }
}
