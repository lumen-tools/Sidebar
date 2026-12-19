using System.IO;
using System.Text.Json;

namespace Sidebar;

/// <summary>
/// Shader save states, as in Decky Glass: the preset, pixel size, bilinear filtering and every parameter under a name.
/// Each one is a small file in Documents\Sidebar\Save States, so the folder can simply be copied as a backup and put
/// into the same place on another PC with Sidebar.
/// </summary>
public sealed record ShaderState(string Name, string Preset, string PixelSize, bool Bilinear, Dictionary<string, double> Params);

internal static class ShaderStates
{
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Sidebar", "Save States");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static List<ShaderState> All()
    {
        var list = new List<ShaderState>();
        try
        {
            if (!Directory.Exists(Folder)) return list;
            foreach (var file in Directory.GetFiles(Folder, "*.json"))
            {
                try
                {
                    var s = JsonSerializer.Deserialize<ShaderState>(File.ReadAllText(file));
                    if (s is not null && !string.IsNullOrWhiteSpace(s.Preset))
                        list.Add(s with { Name = Path.GetFileNameWithoutExtension(file), Params = s.Params ?? [] });
                }
                catch (Exception ex) { Log.Error($"[shader] save state {Path.GetFileName(file)} could not be read", ex); }
            }
        }
        catch (Exception ex) { Log.Error("[shader] save states could not be listed", ex); }
        return list.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static ShaderState? Get(string name) => All().FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Saves (or replaces) a save state from the current settings. Returns the name it was saved under.</summary>
    public static string? Save(string name, PanelSettings settings)
    {
        var safe = SafeName(name);
        if (safe.Length == 0) return null;
        Directory.CreateDirectory(Folder);
        var state = new ShaderState(safe, settings.ShaderPreset, settings.ShaderPixelSize, settings.ShaderBilinear, new Dictionary<string, double>(settings.ShaderParams));
        File.WriteAllText(Path.Combine(Folder, safe + ".json"), JsonSerializer.Serialize(state, Json));
        Log.Info($"[shader] save state \"{safe}\" saved: {state.Preset}, pixel size {state.PixelSize}, {state.Params.Count} changed parameters");
        return safe;
    }

    public static void Delete(string name)
    {
        try
        {
            var file = Path.Combine(Folder, SafeName(name) + ".json");
            if (File.Exists(file)) File.Delete(file);
            Log.Info($"[shader] save state \"{name}\" deleted");
        }
        catch (Exception ex) { Log.Error("[shader] save state could not be deleted", ex); }
    }

    /// <summary>A name that works as a file name: letters, digits, spaces and . _ - (as in Decky Glass's examples).</summary>
    public static string SafeName(string name)
    {
        var chars = name.Trim().Select(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '_' or '-' ? c : '-').ToArray();
        var s = new string(chars).Trim(' ', '.');
        return s.Length > 80 ? s[..80] : s;
    }
}
