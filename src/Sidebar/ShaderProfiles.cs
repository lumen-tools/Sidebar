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

    public static bool Clone(PanelSettings s) => s.ShaderMode == "" ? s.ShaderScope != "global" : s.ShaderMode == "clone";

    /// <param name="source">The input's lines: (CaptureDesktop, name), (CaptureWindow, title) or (CaptureDevice, name), (CaptureFormat, id).</param>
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

        string? category = null, name = null, path = null, window = null, desktop = null, device = null, format = null, scale = null;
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
                case "CaptureDevice": device = value; break;
                case "CaptureFormat": format = value; break;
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

        // The input, in WinGlass's order: device, window, desktop.
        var windowed = true;
        if (!string.IsNullOrEmpty(device) && !string.IsNullOrEmpty(format)) { s.ShaderScope = "device"; s.ShaderDevice = device; s.ShaderDeviceFormat = format; }
        else if (!string.IsNullOrEmpty(window))
        {
            // The window of the game in front, or one that is not open: the game. Another open window: that one.
            var other = !inputs.IsGame(window) && inputs.IsOpen(window);
            s.ShaderScope = other ? "window" : "game";
            if (other) s.ShaderWindowTitle = window;
        }
        else if (!string.IsNullOrEmpty(desktop))
        {
            s.ShaderScope = "global";
            s.ShaderDisplay = inputs.IsDisplay(desktop) ? desktop : "";
            windowed = false;
        }
        else windowed = s.ShaderScope != "global";
        if (scale is not null) s.ShaderScale = windowed && s.ShaderScope != "device" && !s.ShaderRetain ? "" : scale;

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
internal sealed record ShaderInputs(Func<string, bool> IsGame, Func<string, bool> IsOpen, Func<string, bool> IsDisplay, double DpiScale);

/// <summary>
/// The profiles in Documents\Sidebar\Profiles (the folder can be copied as a backup) and the recent ones: Sidebar's, and
/// those of a desktop WinGlass on this PC, which is only read.
/// </summary>
internal static class ShaderProfiles
{
    public sealed record Item(string Id, string Name, string Preset, string PixelSize);

    private const int MaxRecent = 20; // as WinGlass
    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Sidebar");
    public static string Folder => Path.Combine(Root, "Profiles");
    private static string RecentFile => Path.Combine(AppPaths.DataDir, "shaders", "recent-profiles.json");

    private static Item? Describe(string file)
    {
        try
        {
            var e = ShaderProfile.Parse(File.ReadAllText(file));
            string Get(string key) => e.LastOrDefault(x => x.Key == key).Value ?? "";
            var shader = Get("ShaderPath") is { Length: > 0 } p ? Path.GetFileName(p) : Get("ShaderName");
            return new Item(file, Path.GetFileNameWithoutExtension(file), shader, Get("PixelSize"));
        }
        catch (Exception ex) { Log.Once("sgp:" + file, $"[shader] profile {file} could not be read", ex); return null; }
    }

    public static List<Item> All()
    {
        lock (Converting) Convert();
        try
        {
            return !Directory.Exists(Folder) ? [] : Directory.GetFiles(Folder, "*.sgp").Select(Describe).OfType<Item>()
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) { Log.Error("[shader] the profiles could not be listed", ex); return []; }
    }

    /// <summary>"Recent profiles": outside the folder above, Sidebar's first, then those of the desktop WinGlass.</summary>
    public static List<Item> Recent() =>
        Own().Concat(Desktop()).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !IsOwn(f) && File.Exists(f)).Select(Describe).OfType<Item>().ToList();

    private static List<string> Own()
    {
        try { return File.Exists(RecentFile) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentFile)) ?? [] : []; }
        catch (Exception ex) { Log.Error("[shader] the recent profiles could not be read", ex); return []; }
    }

    private static List<string> Desktop()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WinGlass\Recent");
            return k is null ? [] : k.GetValueNames().OrderBy(n => int.TryParse(n, out var i) ? i : 99).Select(n => (k.GetValue(n) as string ?? "").TrimEnd('\0'))
                .Where(f => f.EndsWith(".sgp", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(f)).ToList();
        }
        catch (Exception ex) { Log.Error("[shader] WinGlass's recent profiles could not be read", ex); return []; }
    }

    public static void AddRecent(string file)
    {
        if (IsOwn(file)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecentFile)!);
            File.WriteAllText(RecentFile, JsonSerializer.Serialize(Own().Where(f => !f.Equals(file, StringComparison.OrdinalIgnoreCase)).Prepend(file).Take(MaxRecent)));
        }
        catch (Exception ex) { Log.Error("[shader] the recent profiles could not be saved", ex); }
    }

    public static bool IsOwn(string file) => string.Equals(Path.GetDirectoryName(file), Folder, StringComparison.OrdinalIgnoreCase);

    public static string? FileFor(string name) => SafeName(name) is { Length: > 0 } safe ? Path.Combine(Folder, safe + ".sgp") : null;

    public static bool Save(string file, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text, new UTF8Encoding(false)); // as WinGlass: no byte order mark
            AddRecent(file);
            Log.Info($"[shader] profile saved: {file}");
            return true;
        }
        catch (Exception ex) { Log.Error($"[shader] profile {file} could not be saved", ex); return false; }
    }

    public static void Delete(string file)
    {
        if (!IsOwn(file)) return;
        try { File.Delete(file); Log.Info($"[shader] profile deleted: {file}"); }
        catch (Exception ex) { Log.Error("[shader] profile could not be deleted", ex); }
    }

    /// <summary>A name that works as a file name.</summary>
    public static string SafeName(string name)
    {
        var chars = name.Trim().Select(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '_' or '-' ? c : '-').ToArray();
        var s = new string(chars).Trim(' ', '.');
        return s.Length > 80 ? s[..80] : s;
    }

    private static readonly object Converting = new();

    private sealed record OldState(string Name, string Preset, string PixelSize, bool Bilinear, Dictionary<string, double>? Params);

    /// <summary>
    /// Until 2.4 Sidebar had files of its own (Save States\*.json). Each becomes a profile once; the old file stays, with
    /// ".converted" at its end. As in WinGlass, what they did not hold stays as it is when they are loaded.
    /// </summary>
    private static void Convert()
    {
        try
        {
            var old = Path.Combine(Root, "Save States");
            if (!Directory.Exists(old)) return;
            foreach (var file in Directory.GetFiles(old, "*.json"))
                try
                {
                    var target = Path.Combine(Folder, Path.GetFileNameWithoutExtension(file) + ".sgp");
                    if (!File.Exists(target) && JsonSerializer.Deserialize<OldState>(File.ReadAllText(file)) is { Preset.Length: > 0 } o)
                    {
                        var s = new PanelSettings { ShaderPreset = o.Preset, ShaderPixelSize = o.PixelSize, ShaderBilinear = o.Bilinear, ShaderParams = o.Params ?? [] };
                        // An imported shader's passes are known once it is compiled; later, if its file is not here now.
                        if (ShaderImports.Is(o.Preset) && ShaderImports.Ensure(ShaderImports.PathOf(o.Preset)) is { } problem)
                        {
                            Log.Once("convert:" + file, $"[shader] {Path.GetFileName(file)} is not converted yet: {problem}");
                            continue;
                        }
                        string[] keep = ["ProfileVersion", "PixelSize", "Bilinear", "ShaderCategory", "ShaderName", "ShaderPath"];
                        var lines = ShaderProfile.Write(s, [], ShaderEngine.Parameters(o.Preset), engine: false).Split("\r\n")
                            .Where(l => l.StartsWith("Param-") || keep.Contains(l.Split(' ')[0]));
                        Directory.CreateDirectory(Folder);
                        File.WriteAllText(target, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
                    }
                    File.Move(file, file + ".converted", overwrite: true);
                    Log.Info($"[shader] {Path.GetFileName(file)} is now the profile {target}");
                }
                catch (Exception ex) { Log.Once("convert:" + file, $"[shader] {file} could not be converted", ex); }
        }
        catch (Exception ex) { Log.Error("[shader] the old files could not be converted", ex); }
    }
}
