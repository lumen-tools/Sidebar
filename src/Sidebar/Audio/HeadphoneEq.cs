using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Sidebar.Audio;

/// <summary>One band of an AutoEq profile.</summary>
internal readonly record struct EqBand(EqBand.Kind Type, double Freq, double GainDb, double Q)
{
    public enum Kind { Peak, LowShelf, HighShelf }
}

/// <summary>An AutoEq "ParametricEQ.txt" profile: preamp and bands.</summary>
internal sealed record EqProfile(double PreampDb, IReadOnlyList<EqBand> Bands)
{
    public bool IsEmpty => Bands.Count == 0 && Math.Abs(PreampDb) < 1e-9;

    /// <summary>"Preamp: -3.1 dB" / "Filter 1: ON PK Fc 156 Hz Gain -5.2 dB Q 0.73" (also LSC/HSC), as Virtual Surround Host reads them.</summary>
    public static EqProfile Parse(string text)
    {
        double preamp = 0;
        var bands = new List<EqBand>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Preamp:", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(line, @"-?\d+(\.\d+)?");
                if (m.Success) preamp = double.Parse(m.Value, CultureInfo.InvariantCulture);
                continue;
            }
            if (!line.StartsWith("Filter", StringComparison.OrdinalIgnoreCase) || !line.Contains(" ON ", StringComparison.OrdinalIgnoreCase)) continue;
            var tokens = line[(line.IndexOf(':') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;
            EqBand.Kind kind;
            switch (tokens[1].ToUpperInvariant())
            {
                case "PK" or "PEQ": kind = EqBand.Kind.Peak; break;
                case "LSC" or "LS": kind = EqBand.Kind.LowShelf; break;
                case "HSC" or "HS": kind = EqBand.Kind.HighShelf; break;
                default: continue; // unsupported filter types are skipped
            }
            double freq = 0, gain = 0, q = 0.707;
            for (var i = 0; i + 1 < tokens.Length; i++)
            {
                if (!double.TryParse(tokens[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
                if (tokens[i] == "Fc") freq = v;
                else if (tokens[i] == "Gain") gain = v;
                else if (tokens[i] == "Q") q = v;
            }
            if (freq > 0 && q > 0) bands.Add(new EqBand(kind, freq, gain, q));
        }
        return new EqProfile(preamp, bands);
    }
}

/// <summary>
/// AutoEq headphone correction on the two output channels: RBJ cookbook biquads, as Equalizer APO and Virtual Surround
/// Host run AutoEq profiles. Works on interleaved stereo blocks after the surround mix.
/// </summary>
internal sealed class HeadphoneEq
{
    private const int MaxBands = 24;
    private readonly double[,] _c = new double[MaxBands, 5];   // b0 b1 b2 a1 a2
    private readonly double[,] _z = new double[2 * MaxBands, 2]; // state per channel and band
    private int _bands;
    private double _preamp = 1;

    public HeadphoneEq(EqProfile profile, int sampleRate)
    {
        _bands = Math.Min(profile.Bands.Count, MaxBands);
        _preamp = Math.Pow(10, profile.PreampDb / 20);
        for (var b = 0; b < _bands; b++)
        {
            var band = profile.Bands[b];
            var A = Math.Pow(10, band.GainDb / 40);
            var w0 = 2 * Math.PI * Math.Clamp(band.Freq, 10, sampleRate * 0.49) / sampleRate;
            var cw = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * band.Q);
            double b0, b1, b2, a0, a1, a2;
            if (band.Type == EqBand.Kind.Peak)
            {
                b0 = 1 + alpha * A; b1 = -2 * cw; b2 = 1 - alpha * A;
                a0 = 1 + alpha / A; a1 = -2 * cw; a2 = 1 - alpha / A;
            }
            else
            {
                var sq = 2 * Math.Sqrt(A) * alpha;
                var sign = band.Type == EqBand.Kind.LowShelf ? 1.0 : -1.0;
                b0 = A * ((A + 1) - sign * (A - 1) * cw + sq);
                b1 = sign * 2 * A * ((A - 1) - sign * (A + 1) * cw);
                b2 = A * ((A + 1) - sign * (A - 1) * cw - sq);
                a0 = (A + 1) + sign * (A - 1) * cw + sq;
                a1 = -sign * 2 * ((A - 1) + sign * (A + 1) * cw);
                a2 = (A + 1) + sign * (A - 1) * cw - sq;
            }
            _c[b, 0] = b0 / a0; _c[b, 1] = b1 / a0; _c[b, 2] = b2 / a0; _c[b, 3] = a1 / a0; _c[b, 4] = a2 / a0;
        }
    }

    public void Process(float[] left, float[] right, int frames)
    {
        Channel(left, 0, frames);
        Channel(right, 1, frames);
    }

    private void Channel(float[] d, int ch, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            var x = d[i] * _preamp;
            for (var b = 0; b < _bands; b++)
            {
                var s = ch * MaxBands + b;
                var y = _c[b, 0] * x + _z[s, 0];
                _z[s, 0] = _c[b, 1] * x - _c[b, 3] * y + _z[s, 1];
                _z[s, 1] = _c[b, 2] * x - _c[b, 4] * y;
                x = y;
            }
            d[i] = (float)x;
        }
    }
}

/// <summary>
/// The AutoEq database on GitHub (github.com/jaakkopasanen/AutoEq), as Virtual Surround Host searches it: the
/// recommended measurement per headphone (results/README.md) and its ParametricEQ.txt.
/// </summary>
internal static class AutoEqDatabase
{
    private const string Base = "https://raw.githubusercontent.com/jaakkopasanen/AutoEq/master/results/";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static List<(string Name, string Source, string Path)>? _index;

    /// <summary>"- [Name](./source/rig/Name%20Encoded)" lines of the recommended list, downloaded once per session.</summary>
    public static async Task<List<(string Name, string Source, string Path)>> IndexAsync()
    {
        if (_index is not null) return _index;
        var text = await Http.GetStringAsync(Base + "README.md");
        var list = new List<(string, string, string)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (!line.StartsWith("- [") || !line.Contains("](./")) continue;
            var name = line[3..line.IndexOf("](./", StringComparison.Ordinal)];
            var rest = line[(line.IndexOf("](./", StringComparison.Ordinal) + 4)..];
            if (!rest.EndsWith(')')) continue;
            var path = rest[..^1];
            var source = Uri.UnescapeDataString(path.Split('/')[0]);
            if (name.Length > 0 && path.Length > 0) list.Add((name, source, path));
        }
        return _index = list;
    }

    public static async Task<List<(string Name, string Source, string Path)>> SearchAsync(string query, int max = 40)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (await IndexAsync())
            .Where(e => words.All(w => (e.Name + " " + e.Source).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Take(max).ToList();
    }

    /// <summary>The ParametricEQ.txt of one entry.</summary>
    public static Task<string> ProfileAsync(string path) =>
        Http.GetStringAsync(Base + path + "/" + path[(path.LastIndexOf('/') + 1)..] + "%20ParametricEQ.txt");
}
