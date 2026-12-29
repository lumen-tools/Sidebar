using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Sidebar;

/// <summary>
/// Which frame generation models the installed Lossless Scaling has, read from its own program file (names only, no code
/// is run). Its Settings.xml holds the model by the name in that list ("LSFG3"), so LSFG 4's name is taken from there
/// too: a name Lossless Scaling does not know would make it reject the file.
/// </summary>
internal static class LsModels
{
    /// <param name="Lsfg4">LSFG 4's name for Settings.xml, null if this Lossless Scaling does not have it (before 3.3).</param>
    /// <param name="ProfileValues">The names of a profile's values.</param>
    /// <param name="Models">Every model by name (for the log).</param>
    public sealed record Info(string? Lsfg4, HashSet<string> ProfileValues, List<string> Models);

    private static readonly object Gate = new();
    private static string? _key;
    private static Info _info = new(null, [], []);

    public static Info Read(string dir)
    {
        var file = Path.Combine(dir, "LosslessScaling.dll");
        if (!File.Exists(file)) file = Path.Combine(dir, "LosslessScaling.exe");
        lock (Gate)
        {
            try
            {
                var key = file + File.GetLastWriteTimeUtc(file).Ticks; // read again after an update of Lossless Scaling
                if (key == _key) return _info;
                _info = ReadFile(file);
                _key = key;
                var more = _info.ProfileValues.Where(n => n.StartsWith("LSFG", StringComparison.Ordinal)).Order();
                Log.Info($"[lossless] LSFG 4 in this Lossless Scaling: {_info.Lsfg4 ?? "no"}; models: {string.Join(", ", _info.Models)}; profile values: {string.Join(", ", more)}");
            }
            catch (Exception ex)
            {
                Log.Once("ls-models", $"[lossless] models could not be read from {Path.GetFileName(file)}: {ex.Message}");
                return new(null, [], []);
            }
            return _info;
        }
    }

    internal static Info ReadFile(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        string? lsfg4 = null;
        var models = new List<string>();
        var values = new HashSet<string>();
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            var constants = type.GetFields().Select(md.GetFieldDefinition)
                .Where(f => (f.Attributes & FieldAttributes.Literal) != 0).Select(f => md.GetString(f.Name)).ToList();
            // The list of models: the one with "LSFG3", as Settings.xml has it.
            if (constants.Contains("LSFG3"))
            {
                lsfg4 ??= constants.FirstOrDefault(c => c.StartsWith("LSFG4", StringComparison.Ordinal));
                models.AddRange(constants);
            }
            var properties = type.GetProperties().Select(p => md.GetString(md.GetPropertyDefinition(p).Name)).ToList();
            if (properties.Contains("LSFG3Multiplier") && properties.Contains("FrameGeneration")) values.UnionWith(properties);
        }
        return new(lsfg4, values, models);
    }

    /// <summary>
    /// Values LSFG 4 has of its own get what the LSFG 3 ones have (e.g. LSFG4Multiplier = LSFG3Multiplier); without any,
    /// LSFG 4 uses the LSFG 3 ones.
    /// </summary>
    public static void AddLsfg4Values(Dictionary<string, string> profile, Info info)
    {
        foreach (var (name, value) in profile.Where(kv => kv.Key.StartsWith("LSFG3", StringComparison.Ordinal)).ToList())
        {
            var stem = "LSFG4" + name["LSFG3".Length..];
            foreach (var own in new[] { stem, stem.TrimEnd('1') })
                if (info.ProfileValues.Contains(own)) { profile[own] = value; break; }
        }
    }
}
