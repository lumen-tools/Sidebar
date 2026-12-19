using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sidebar;

/// <summary>Everything the panel can set. One instance is the global profile, others belong to single games.</summary>
public sealed class PanelSettings
{
    public string Overlay { get; set; } = "off";        // off, 1, 2, 3, 4
    public string FpsLimit { get; set; } = "off";       // off, 30, 40, 60
    public string FrameGen { get; set; } = "off";       // off, x2, x3, x4
    public string FlowScale { get; set; } = "100";      // 100, 75, 50 (% of the resolution used for motion)
    public bool SwapSideRear { get; set; }              // surround: side and rear channels trade places (7.1)
    public bool FgPerformance { get; set; }             // LSFG performance mode (lighter on the GPU)
    public bool Surround { get; set; }
    public string SurroundMode { get; set; } = "headphones"; // headphones, speakers51, speakers71
    public string SpeakerOrder { get; set; } = "standard";  // standard (1 2 3 4 7 8 5 6), straight (1 2 3 4 5 6 7 8)
    public string SurroundRoom { get; set; } = "Studio Small - WDR Control Room 1";
    public bool Shader { get; set; }
    public string ShaderPreset { get; set; } = "crt-vibe/notexture-any-game"; // WinGlass category/name

    public PanelSettings Clone() => (PanelSettings)MemberwiseClone();

    /// <summary>Sets one value by the key the UI uses. Returns false for unknown keys or values.</summary>
    public bool TrySet(string key, JsonElement value)
    {
        switch (key)
        {
            case "overlay" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "off", "1", "2", "3", "4"):
                Overlay = value.GetString()!; return true;
            case "fpsLimit" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "off", "30", "40", "60"):
                FpsLimit = value.GetString()!; return true;
            case "frameGen" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "off", "x2", "x3", "x4"):
                FrameGen = value.GetString()!; return true;
            case "swapSideRear" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SwapSideRear = value.GetBoolean(); return true;
            case "fgPerformance" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgPerformance = value.GetBoolean(); return true;
            case "flowScale" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "100", "75", "50"):
                FlowScale = value.GetString()!; return true;
            case "surroundMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "headphones", "speakers51", "speakers71"):
                SurroundMode = value.GetString()!; return true;
            case "speakerOrder" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "standard", "straight"):
                SpeakerOrder = value.GetString()!; return true;
            case "surroundRoom" when value.ValueKind == JsonValueKind.String && IsRoomId(value.GetString()):
                SurroundRoom = value.GetString()!; return true;
            case "shaderPreset" when value.ValueKind == JsonValueKind.String && IsPresetId(value.GetString()):
                ShaderPreset = value.GetString()!; return true;
            case "surround" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Surround = value.GetBoolean(); return true;
            case "shader" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Shader = value.GetBoolean(); return true;
            default:
                return false;
        }
    }

    /// <summary>"category/name" of a WinGlass preset; the engine checks that it exists.</summary>
    private static bool IsPresetId(string? v) =>
        v is { Length: > 2 and < 300 } && v.Contains('/') && !v.Any(c => c is '"' or '\\' or '\r' or '\n' or '\0');

    private static bool IsRoomId(string? v)
    {
        if (string.IsNullOrWhiteSpace(v) || v.Length > 200) return false;
        var name = v.StartsWith("hesuvi:") ? v["hesuvi:".Length..] : v;
        return name.Length > 0 && System.IO.Path.GetFileName(name) == name;
    }

    private static bool Allowed(string? v, params string[] options) => v is not null && options.Contains(v);
}

public sealed class GameProfile
{
    public bool UsePerGame { get; set; }
    public PanelSettings Settings { get; set; } = new();
}

/// <summary>Stores the global profile and one profile per game executable in profiles.json.</summary>
public sealed class ProfileStore
{
    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public PanelSettings Global { get; set; } = new();
        public Dictionary<string, GameProfile> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _path = Path.Combine(AppPaths.DataDir, "profiles.json");
    private FileModel _model = new();

    public ProfileStore() => Load();

    public bool UsesPerGame(string? exe) =>
        exe is not null && _model.Games.TryGetValue(exe, out var g) && g.UsePerGame;

    /// <summary>The settings that apply to this game: its own profile if switched on, otherwise the global one.</summary>
    public PanelSettings Effective(string? exe) =>
        exe is not null && _model.Games.TryGetValue(exe, out var g) && g.UsePerGame ? g.Settings : _model.Global;

    public void SetPerGame(string exe, bool on)
    {
        if (!_model.Games.TryGetValue(exe, out var g))
        {
            // A new per-game profile starts as a copy of the global one, so nothing jumps when it is switched on.
            g = new GameProfile { Settings = _model.Global.Clone() };
            _model.Games[exe] = g;
        }
        g.UsePerGame = on;
        Save();
    }

    public bool TrySet(string? exe, string key, JsonElement value)
    {
        var ok = Effective(exe).TrySet(key, value);
        if (ok) Save();
        return ok;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var loaded = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_path), JsonOptions);
            if (loaded is null) return;
            loaded.Games = new Dictionary<string, GameProfile>(loaded.Games, StringComparer.OrdinalIgnoreCase);
            _model = loaded;
        }
        catch (Exception ex)
        {
            // A broken file is kept aside instead of being overwritten silently.
            Log.Error("profiles.json could not be read, starting with defaults", ex);
            try { File.Copy(_path, _path + ".broken", overwrite: true); } catch { }
        }
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_model, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("profiles.json could not be saved", ex);
        }
    }
}
