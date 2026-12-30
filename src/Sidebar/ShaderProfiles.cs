using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sidebar;

/// <summary>
/// WinGlass's profile files (.sgp), read and written exactly as WinGlass does ("Load profile...", "Save profile as..."),
/// so a profile goes from one to the other and back. Sidebar's own WinGlass is started with a file from here too: there
/// is only one place that knows the format.
/// </summary>
internal static class ShaderProfile
{
    public static readonly string[] Scales = ["Free", "25", "50", "75", "100", "150", "200", "250", "300", "350", "400", "500", "600", "700", "800", "900", "1000"];
    public static readonly string[] Fps = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "12", "14", "16", "18", "20"];

    private static readonly Regex Entry = new("(\\S+)[ \\t]+(?:\"((?:[^\"\\\\]|\\\\.)*)\"|(\\S+))", RegexOptions.Compiled | RegexOptions.Singleline);

    public static List<(string Key, string Value)> Parse(string text)
    {
        var list = new List<(string, string)>();
        foreach (Match m in Entry.Matches(text.TrimStart('\uFEFF')))
            list.Add((m.Groups[1].Value, m.Groups[2].Success ? Regex.Replace(m.Groups[2].Value, @"\\(.)", "$1", RegexOptions.Singleline) : m.Groups[3].Value));
        return list;
    }

    private static string Quoted(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    public static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    private static string Bit(bool v) => v ? "1" : "0";
    private static bool TryNum(string v, out double n) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n);

    /// <summary>"left top right bottom" in whole numbers, or null.</summary>
    public static int[]? Rect(string? v)
    {
        var parts = (v ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var r = new int[4];
        if (parts.Length != 4) return null;
        for (var i = 0; i < 4; i++) if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out r[i])) return null;
        return r;
    }

    /// <summary>The scale in effect. As in WinGlass, a window or device starts with Free and the desktop has no Free.</summary>
    public static string Scale(PanelSettings s) =>
        s.ShaderAspect == "0" ? "Free"
        : s.ShaderScope == "global" ? (s.ShaderScale is "" or "Free" ? "100" : s.ShaderScale)
        : s.ShaderScale == "" ? "Free" : s.ShaderScale;

    /// <summary>The input was changed: without "Retain" the scale starts anew, as in WinGlass.</summary>
    public static void InputChanged(PanelSettings s)
    {
        if (!s.ShaderRetain) s.ShaderScale = "";
        s.ShaderMode = "";      // the desktop starts as Glass, a window or device as Clone
        s.ShaderSolid = true;
    }

    /// <summary>
    /// The file name suggested for a profile: pack, preset and pixel size, "retro-crisis-ps2-dirty-2x". The pack is left out
    /// where the preset names it itself (crt-royale-3x), and so is what all of Retro Crisis's presets begin with.
    /// </summary>
    public static string FileName(PanelSettings s)
    {
        var id = (s.ShaderPreset ?? "").Replace('\\', '/');
        var name = id[(id.LastIndexOf('/') + 1)..];
        var pack = "";
        if (ShaderImports.Is(s.ShaderPreset ?? "")) name = System.IO.Path.GetFileNameWithoutExtension(name);
        else if (id.Contains('/')) pack = Plain(id[..id.IndexOf('/')]);
        const string crisis = "RC GDV-NTSC - ";
        if (name.StartsWith(crisis, StringComparison.OrdinalIgnoreCase)) name = name[crisis.Length..];
        name = Plain(name);
        if (pack != "" && !$"-{name}-".Contains($"-{pack}-")) name = $"{pack}-{name}";
        if (name.Length > 80) name = name[..80].TrimEnd('-');
        return $"{(name == "" ? "shader" : name)}-{s.ShaderPixelSize}x";

        static string Plain(string text) =>
            string.Join("-", new string(text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool Clone(PanelSettings s) => s.ShaderMode == "" ? s.ShaderScope != "global" : s.ShaderMode == "clone";

    /// <param name="source">The input's lines: (CaptureDesktop, name) or (CaptureWindow, title).</param>
    /// <param name="engine">For Sidebar's running WinGlass: the picture always lets the mouse through to the game.</param>
    public static string Write(PanelSettings s, IReadOnlyList<(string Key, string Value)> source, IReadOnlyList<ShaderParam> known, bool engine)
    {
        var desktop = s.ShaderScope == "global";
        var scale = Scale(s);
        var t = new StringBuilder();
        void Line(string key, string value) => t.Append(key).Append(' ').Append(Quoted(value)).Append("\r\n");
        Line("ProfileVersion", "1.1");
        Line("PixelSize", s.ShaderPixelSize);
        Line("Bilinear", Bit(s.ShaderBilinear));
        Line("DPIScaling", Bit(s.ShaderDpi));
        Line("AspectRatio", s.ShaderAspect);
        if (ShaderImports.Is(s.ShaderPreset)) Line("ShaderPath", ShaderImports.PathOf(s.ShaderPreset));
        else
        {
            var cut = s.ShaderPreset.LastIndexOf('/');
            Line("ShaderCategory", cut > 0 ? s.ShaderPreset[..cut] : "");
            Line("ShaderName", s.ShaderPreset[(cut + 1)..]);
        }
        Line("FrameSkip", s.ShaderFps);
        Line("OutputScale", scale);
        Line("FlipH", Bit(s.ShaderFlipH));
        Line("FlipV", Bit(s.ShaderFlipV));
        Line("Vertical", Bit(s.ShaderVertical));
        Line("Clone", Bit(Clone(s)));
        Line("CaptureCursor", Bit(s.ShaderCursor));
        Line("Transparent", Bit(engine || (desktop && !Clone(s)) || !s.ShaderSolid));
        // Without "Retain" WinGlass goes back to Free as soon as it loads a window: a chosen scale would be lost.
        Line("ScaleLocked", Bit(s.ShaderRetain || (!desktop && scale != "Free")));
        Line("InputArea", s.ShaderArea);
        if (!desktop) Line("CroppedArea", s.ShaderCrop);
        foreach (var (key, value) in source) Line(key, value);
        foreach (var (name, value) in s.ShaderParams)
            if (name.StartsWith('#')) Line("Param-" + name[1..], Num(value));
            else if (known.FirstOrDefault(p => p.Name == name) is { } p)
                foreach (var pass in p.Passes) Line($"Param-{pass}-{name}", Num(value));
        return t.ToString();
    }

    /// <summary>
    /// Loads a profile into the settings, as WinGlass's LoadProfile: what the file does not mention stays as it is.
    /// Returns what is wrong with the file, or null.
    /// </summary>
    public static string? Read(PanelSettings s, string text, Func<string, bool> presetExists, Func<string, List<ShaderParam>> parameters, ShaderInputs inputs)
    {
        var entries = Parse(text);
        if (!entries.Any(e => e.Key == "ProfileVersion")) return "This is not a WinGlass profile.";
        if (entries.Any(e => e.Key == "ProfileVersion" && !e.Value.StartsWith("1."))) return "This profile is from a newer WinGlass.";

        string? category = null, name = null, path = null, window = null, desktop = null, scale = null;
        bool? bilinear = null;
        double? pixel = null;
        var values = new List<(int Pass, string Name, double Value)>();
        // The shader first: nothing is changed when it does not exist here.
        foreach (var (key, value) in entries)
            switch (key)
            {
                case "ShaderCategory":
                    // As WinGlass: early 1.4.0 builds had one more level in this category.
                    category = value.StartsWith("lola-retro/") ? "lola-retro/" + value["lola-retro/".Length..].Replace('/', '-') : value;
                    break;
                case "ShaderName": name = value; break;
                case "ShaderPath": path = value.Replace('/', '\\'); break;
            }
        string? preset = null;
        if (!string.IsNullOrEmpty(path))
        {
            preset = ShaderImports.Category + "/" + path;
            if (!ShaderImports.IsId(preset)) return $"This profile's shader file cannot be used: {path}";
        }
        else if (!string.IsNullOrEmpty(name))
        {
            preset = category + "/" + name;
            if (!presetExists(preset)) return $"This profile's shader is not in Sidebar's WinGlass: {preset}";
        }

        foreach (var (key, value) in entries)
            switch (key)
            {
                case "PixelSize" when TryNum(value, out var px) && px is >= 1 and <= 20:
                    pixel = px; s.ShaderPixelSize = px.ToString("0.##", CultureInfo.InvariantCulture); s.ShaderSource = "manual"; break;
                case "Bilinear": bilinear = value == "1"; break;
                case "DPIScaling": s.ShaderDpi = value == "1"; break;
                case "AspectRatio" when TryNum(value, out var ar) && ar is >= 0 and <= 100: s.ShaderAspect = value == "2.0" ? value : Num(ar); break;
                case "FrameSkip" when Fps.Contains(value): s.ShaderFps = value; break;
                case "OutputScale" when Scales.Contains(value): scale = value; break;
                case "FlipH": s.ShaderFlipH = value == "1"; break;
                case "FlipV": s.ShaderFlipV = value == "1"; break;
                case "Vertical": s.ShaderVertical = value == "1"; break;
                case "Clone": s.ShaderMode = value == "1" ? "clone" : "glass"; break;
                case "CaptureCursor": s.ShaderCursor = value == "1"; break;
                case "Transparent": s.ShaderSolid = value != "1"; break;
                case "ScaleLocked": s.ShaderRetain = value == "1"; break;
                case "InputArea" when Rect(value) is { } area: s.ShaderArea = string.Join(' ', area); break;
                case "CroppedArea" when Rect(value) is { } crop: s.ShaderCrop = string.Join(' ', crop); break;
                case "CaptureWindow": window = value; break;
                case "CaptureDesktop": desktop = value; break;
                default:
                    // Param-<pass>-<name>
                    if (key.StartsWith("Param-") && key.IndexOf('-', 6) is > 6 and var cut && cut < key.Length - 1
                        && int.TryParse(key[6..cut], NumberStyles.None, CultureInfo.InvariantCulture, out var pass) && TryNum(value, out var number))
                        values.Add((pass, key[(cut + 1)..], number));
                    break;
            }
        // Profiles from before WinGlass 1.3.1 have no "Bilinear": on when the picture is scaled down.
        if (bilinear is null && pixel is not null) bilinear = pixel.Value * (s.ShaderDpi ? inputs.DpiScale : 1) > 1.01;
        if (bilinear is not null) s.ShaderBilinear = bilinear.Value;
        if (preset is not null) s.ShaderPreset = preset;

        // The input: a window is the game in front here, whichever it was in WinGlass. One from a capture device leaves it as it is.
        if (!string.IsNullOrEmpty(window)) s.ShaderScope = "game";
        else if (!string.IsNullOrEmpty(desktop))
        {
            s.ShaderScope = "global";
            s.ShaderDisplay = inputs.IsDisplay(desktop) ? desktop : "";
        }
        // As in WinGlass: without "Retain" a window starts with Free.
        if (scale is not null) s.ShaderScale = s.ShaderScope == "game" && !s.ShaderRetain ? "" : scale;

        s.ShaderParams = Group(values, s.ShaderPreset, parameters);
        return null;
    }

    /// <summary>
    /// WinGlass keeps a value for each pass, Sidebar one for all passes that have the parameter. Where a profile's passes
    /// differ, each keeps its own ("#pass-name"), so nothing is lost.
    /// </summary>
    private static Dictionary<string, double> Group(List<(int Pass, string Name, double Value)> values, string preset, Func<string, List<ShaderParam>> parameters)
    {
        var result = new Dictionary<string, double>();
        if (values.Count == 0) return result;
        var known = parameters(preset).ToDictionary(p => p.Name);
        foreach (var group in values.GroupBy(v => v.Name))
        {
            var byPass = new Dictionary<int, double>();
            foreach (var v in group) byPass[v.Pass] = v.Value;
            if (known.TryGetValue(group.Key, out var p) && p.Passes.All(byPass.ContainsKey) && byPass.Values.Distinct().Count() == 1)
                result[group.Key] = byPass.Values.First();
            else foreach (var (pass, value) in byPass) result[$"#{pass}-{group.Key}"] = value;
        }
        return result;
    }

    /// <summary>"#2-NAME" without its pass; other names as they are.</summary>
    public static string ParamName(string key) => key.StartsWith('#') ? key[(key.IndexOf('-') + 1)..] : key;
}

/// <summary>What a profile's input is compared with on this PC.</summary>
internal sealed record ShaderInputs(Func<string, bool> IsDisplay, double DpiScale);

/// <summary>
/// "Recent profiles", as in WinGlass: the files stay wherever they are and are only deleted there. The list is Sidebar's
/// own; it has nothing to do with a WinGlass on the desktop.
/// </summary>
internal static class ShaderProfiles
{
    private const int MaxRecent = 20; // as WinGlass
    private static string RecentFile => Path.Combine(AppPaths.DataDir, "shaders", "recent-profiles.json");

    /// <summary>The files that are still there, the last one used first.</summary>
    public static List<string> Recent() => Own().Where(File.Exists).ToList();

    private static List<string> Own()
    {
        try { return File.Exists(RecentFile) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentFile)) ?? [] : []; }
        catch (Exception ex) { Log.Error("[shader] the recent profiles could not be read", ex); return []; }
    }

    public static void AddRecent(string file)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecentFile)!);
            File.WriteAllText(RecentFile, JsonSerializer.Serialize(Own().Where(f => !f.Equals(file, StringComparison.OrdinalIgnoreCase)).Prepend(file).Take(MaxRecent)));
        }
        catch (Exception ex) { Log.Error("[shader] the recent profiles could not be saved", ex); }
    }

    public static bool Save(string file, string text)
    {
        try
        {
            File.WriteAllText(file, text, new UTF8Encoding(false)); // as WinGlass: no byte order mark
            AddRecent(file);
            Log.Info($"[shader] profile saved: {file}");
            return true;
        }
        catch (Exception ex) { Log.Error($"[shader] profile {file} could not be saved", ex); return false; }
    }
}
