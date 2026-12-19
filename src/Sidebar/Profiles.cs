using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sidebar;

/// <summary>Everything the panel can set. One instance is the global profile, others belong to single games.</summary>
public sealed class PanelSettings
{
    public string Overlay { get; set; } = "off";        // off, 1, 2, 3, 4
    public string OverlaySize { get; set; } = "linux";  // linux (24 px, as MangoHud on Linux), screen (same size on every screen)
    public string OverlayMode { get; set; } = "games";  // games (only in games), always
    public bool OverlayOnePct { get; set; }             // show the 1% low (levels 2–4)
    public bool OverlaySmoothLs { get; set; } = true;   // draw on the CPU while frames are generated (smoother)
    public string FpsLimit { get; set; } = "off";       // off, or 10 up to the monitor's refresh rate
    // Lossless Scaling engine (Frame Gen and scaling)
    public string FrameGen { get; set; } = "off";       // off, x2, x3, x4, adaptive
    public string FgTarget { get; set; } = "0";         // adaptive target fps (0 = the monitor's refresh rate)
    public string FlowScale { get; set; } = "100";      // 25–100 (% of the resolution used for motion)
    public string FgCapture { get; set; } = "wgc";      // wgc, dxgi
    public string FgSync { get; set; } = "vsync";       // vsync, off (allow tearing, for G-Sync / FreeSync)
    public string FgLatency { get; set; } = "1";        // max frame latency 1–3
    public string Scaling { get; set; } = "none";       // none, ls1, fsr, nis, sgsr, bicubic, sharpbilinear, bilinear, integer, nearest
    public string ScaleSharpness { get; set; } = "5";   // 0–10
    public string ScaleFit { get; set; } = "fit";       // fit (keep aspect ratio), stretch
    public bool Ls1Performance { get; set; }
    public bool SwapSideRear { get; set; }              // surround: side and rear channels trade places (7.1)
    public bool FgPerformance { get; set; }             // LSFG performance mode (lighter on the GPU)
    public bool Surround { get; set; }
    public string SurroundMode { get; set; } = "headphones"; // headphones, speakers51, speakers71
    public string SpeakerOrder { get; set; } = "standard";  // standard (1 2 3 4 7 8 5 6), straight (1 2 3 4 5 6 7 8)
    public string SurroundRoom { get; set; } = "Studio Small - WDR Control Room 1";
    public bool Shader { get; set; }
    public string ShaderPreset { get; set; } = "crt-vibe/notexture-any-game"; // WinGlass category/name
    public string ShaderSource { get; set; } = "native";   // native (pixel size 1), 240p, 480p, 144p, 160p, 192p, manual
    public string ShaderPixelSize { get; set; } = "1";     // manual pixel size 1–20
    public bool ShaderBilinear { get; set; } = true;       // average each source pixel when scaling down (Decky Glass)
    public Dictionary<string, double> ShaderParams { get; set; } = []; // changed parameters of the current preset

    public PanelSettings Clone()
    {
        var copy = (PanelSettings)MemberwiseClone();
        copy.ShaderParams = new Dictionary<string, double>(ShaderParams);
        return copy;
    }

    /// <summary>
    /// Sets one value by the key the UI uses. Returns false for unknown keys or values.
    /// The shader (WinGlass) and the Lossless Scaling engine (Frame Gen, scaling) each capture the game window and show
    /// it in a window of their own, so they cannot be stacked: turning one on turns the other off.
    /// </summary>
    public bool TrySet(string key, JsonElement value)
    {
        if (!TrySetValue(key, value)) return false;
        if (key == "shader" && Shader) { FrameGen = "off"; Scaling = "none"; }
        if ((key == "frameGen" && FrameGen != "off") || (key == "scaling" && Scaling != "none")) Shader = false;
        return true;
    }

    private bool TrySetValue(string key, JsonElement value)
    {
        switch (key)
        {
            case "overlay" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "off", "1", "2", "3", "4"):
                Overlay = value.GetString()!; return true;
            case "overlayMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "games", "always"):
                OverlayMode = value.GetString()!; return true;
            case "overlayOnePct" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                OverlayOnePct = value.GetBoolean(); return true;
            case "overlaySmoothLs" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                OverlaySmoothLs = value.GetBoolean(); return true;
            case "overlaySize" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "linux", "screen"):
                OverlaySize = value.GetString()!; return true;
            case "fpsLimit" when value.ValueKind == JsonValueKind.String && (value.GetString() == "off" || InRange(value.GetString(), 10, 1000)):
                FpsLimit = value.GetString()!; return true;
            case "frameGen" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "off", "x2", "x3", "x4", "adaptive"):
                FrameGen = value.GetString()!; return true;
            case "fgTarget" when value.ValueKind == JsonValueKind.String && (value.GetString() == "0" || InRange(value.GetString(), 30, 1000)):
                FgTarget = value.GetString()!; return true;
            case "fgCapture" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "wgc", "dxgi"):
                FgCapture = value.GetString()!; return true;
            case "fgSync" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "vsync", "off"):
                FgSync = value.GetString()!; return true;
            case "fgLatency" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "1", "2", "3"):
                FgLatency = value.GetString()!; return true;
            case "scaling" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), global::Sidebar.FrameGen.Scaler.Methods):
                Scaling = value.GetString()!; return true;
            case "scaleSharpness" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 0, 10):
                ScaleSharpness = value.GetString()!; return true;
            case "scaleFit" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "fit", "stretch"):
                ScaleFit = value.GetString()!; return true;
            case "ls1Performance" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Ls1Performance = value.GetBoolean(); return true;
            case "swapSideRear" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SwapSideRear = value.GetBoolean(); return true;
            case "fgPerformance" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgPerformance = value.GetBoolean(); return true;
            case "flowScale" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 25, 100):
                FlowScale = value.GetString()!; return true;
            case "surroundMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "headphones", "speakers51", "speakers71"):
                SurroundMode = value.GetString()!; return true;
            case "speakerOrder" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "standard", "straight"):
                SpeakerOrder = value.GetString()!; return true;
            case "surroundRoom" when value.ValueKind == JsonValueKind.String && IsRoomId(value.GetString()):
                SurroundRoom = value.GetString()!; return true;
            case "shaderPreset" when value.ValueKind == JsonValueKind.String && IsPresetId(value.GetString()):
                // Parameters belong to one preset: another preset starts with its own defaults (as in Decky Glass).
                if (ShaderPreset != value.GetString()) ShaderParams = [];
                ShaderPreset = value.GetString()!; return true;
            case "shaderSource" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "native", "240p", "480p", "144p", "160p", "192p", "manual"):
                ShaderSource = value.GetString()!; return true;
            case "shaderPixelSize" when value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var px) && px >= 1 && px <= 20:
                ShaderPixelSize = px.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); return true;
            case "shaderBilinear" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderBilinear = value.GetBoolean(); return true;
            case "shaderParam" when value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("name", out var pn) && pn.ValueKind == JsonValueKind.String &&
                value.TryGetProperty("value", out var pv) && pv.ValueKind == JsonValueKind.Number:
            {
                var known = ShaderEngine.Parameters(ShaderPreset).FirstOrDefault(p => p.Name == pn.GetString());
                if (known is null) return false;
                var v = Math.Clamp(pv.GetDouble(), known.Min, known.Max);
                ShaderParams = new Dictionary<string, double>(ShaderParams);
                if (Math.Abs(v - known.Default) < 1e-9) ShaderParams.Remove(known.Name); else ShaderParams[known.Name] = v;
                return true;
            }
            case "shaderParamsReset":
                ShaderParams = []; return true;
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

    private static bool InRange(string? v, int min, int max) =>
        int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min && n <= max && n.ToString() == v;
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
