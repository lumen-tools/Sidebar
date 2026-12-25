using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Sidebar;

/// <summary>
/// The user's own shaders (.slangp and .slang), as WinGlass's "Import custom..." and "Recent imports": the file stays
/// where it is and WinGlass compiles it. Sidebar's WinGlass does that once without a window when a file is imported
/// (-describe) and tells its parameters, for the sliders, or why it does not work.
/// A preset of this kind has the id "Imported/" and the file's full path.
/// </summary>
internal static class ShaderImports
{
    public const string Category = "Imported";
    private const int MaxRecent = 20;                   // as WinGlass's MAX_RECENT_IMPORTS
    private const string Prefix = Category + "/";

    public static bool Is(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    public static string PathOf(string id) => id[Prefix.Length..];

    /// <summary>A preset id with a full path to a shader file that WinGlass's profile can hold.</summary>
    public static bool IsId(string? id) =>
        Is(id) && PathOf(id!) is { Length: < 260 } p && Path.IsPathFullyQualified(p) && p.IndexOfAny(['"', '/', '\r', '\n', '\0']) < 0 && IsShaderFile(p);

    private static bool IsShaderFile(string path) =>
        path.EndsWith(".slangp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".slang", StringComparison.OrdinalIgnoreCase);

    public sealed class Entry
    {
        public string Path { get; set; } = "";
        public long Compiled { get; set; }              // when WinGlass read it; a new import starts the shader anew
        public bool Listed { get; set; } = true;        // no longer among the recent ones: still known while a setting uses it
        public List<ShaderParam> Params { get; set; } = [];
    }

    private static readonly object Gate = new();
    private static readonly object Compiling = new();   // one file at a time
    private static List<Entry>? _entries;
    private static readonly Dictionary<string, (long Written, string Error)> Failed = new(StringComparer.OrdinalIgnoreCase);

    private static string DataDir => Path.Combine(AppPaths.DataDir, "shader");
    /// <summary>In a folder of its own: it belongs to the settings, which an uninstall keeps or deletes as a whole.</summary>
    private static string ListDir => Path.Combine(AppPaths.DataDir, "shaders");
    private static string ListFile => Path.Combine(ListDir, "imports.json");
    private static string Exe => Path.Combine(AppContext.BaseDirectory, "engines", "shader", "WinGlass.exe");

    private static List<Entry> Entries()
    {
        if (_entries is not null) return _entries;
        try
        {
            // The first build of 2.4.2 had the list in WinGlass's folder.
            var old = Path.Combine(DataDir, "imports.json");
            if (File.Exists(old) && !File.Exists(ListFile)) { Directory.CreateDirectory(ListDir); File.Move(old, ListFile); }
            if (File.Exists(ListFile)) _entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(ListFile));
        }
        catch (Exception ex) { Log.Error("[shader] the list of imported shaders could not be read", ex); }
        return _entries ??= [];
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(ListDir);
            File.WriteAllText(ListFile, JsonSerializer.Serialize(_entries));
        }
        catch (Exception ex) { Log.Error("[shader] the list of imported shaders could not be saved", ex); }
    }

    private static Entry? Find(string path) => Entries().FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The imported shaders, the newest first.</summary>
    public static List<string> Ids() { lock (Gate) return Entries().Where(e => e.Listed).Select(e => Prefix + e.Path).ToList(); }

    /// <summary>Shaders whose file is no longer where it was go off the list. True if there was one.</summary>
    public static bool DropMissing()
    {
        string[] paths;
        lock (Gate) paths = Entries().Select(e => e.Path).ToArray();
        var missing = paths.Where(p => !File.Exists(p)).ToHashSet(StringComparer.OrdinalIgnoreCase); // may take a moment on a network drive
        if (missing.Count == 0) return false;
        lock (Gate)
        {
            if (Entries().RemoveAll(e => missing.Contains(e.Path)) == 0) return false;
            Save();
        }
        Log.Info($"[shader] no longer on this PC, off the list: {string.Join(", ", missing.Select(Path.GetFileName))}");
        return true;
    }

    /// <summary>Its parameters as they were when it was compiled (empty while it is not yet).</summary>
    public static List<ShaderParam> Params(string path) { lock (Gate) return Find(path)?.Params ?? []; }

    /// <summary>When it was compiled last (0: never).</summary>
    public static long Compiled(string path) { lock (Gate) return Find(path)?.Compiled ?? 0; }

    /// <summary>Known already, or compiled now (takes a moment). Returns what is wrong, or null.</summary>
    public static string? Ensure(string path)
    {
        if (!File.Exists(path)) return $"The file is not there any more: {path}";
        lock (Gate)
        {
            if (Find(path) is not null) return null;
            if (Failed.TryGetValue(path, out var f) && f.Written == File.GetLastWriteTimeUtc(path).Ticks) return f.Error;
        }
        return Import(path, list: false);
    }

    /// <summary>
    /// Compiles the file and puts it at the top of the list, also when it is chosen from the list, as WinGlass does; one
    /// that does not work any more (deleted, moved) goes off the list. Returns what is wrong, or null.
    /// </summary>
    public static string? Import(string path, bool list = true)
    {
        lock (Compiling)
        {
            string? error;
            List<ShaderParam> items = [];
            try
            {
                if (!IsId(Prefix + path)) return "Only .slangp and .slang files on a drive of this PC can be imported, with a path of less than 260 characters.";
                error = File.Exists(path) ? Describe(path, items) : $"The file is not there any more: {path}";
            }
            catch (Exception ex)
            {
                Log.Error($"[shader] {path} could not be imported", ex);
                error = "WinGlass could not read this file.";
            }
            lock (Gate)
            {
                if (error is not null)
                {
                    try { Failed[path] = (File.GetLastWriteTimeUtc(path).Ticks, error); } catch { }
                    Log.Info($"[shader] import of {Path.GetFileName(path)} failed: {error}");
                    if (list && Entries().RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) > 0) Save();
                    return error;
                }
                Failed.Remove(path);
                var listed = list || Find(path)?.Listed == true;
                Entries().RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                Entries().Insert(0, new Entry { Path = path, Compiled = DateTime.UtcNow.Ticks, Params = items, Listed = listed });
                foreach (var old in Entries().Where(e => e.Listed).Skip(MaxRecent).ToList()) old.Listed = false;
                Save();
            }
            Log.Info($"[shader] imported {Path.GetFileName(path)}: {items.Count} parameters");
            return null;
        }
    }

    private static string? Describe(string path, List<ShaderParam> items)
    {
        if (!File.Exists(Exe)) return "WinGlass is missing in Sidebar's folder.";
        Directory.CreateDirectory(DataDir);
        var result = Path.Combine(DataDir, "import-result.json");
        if (File.Exists(result)) File.Delete(result);
        using var process = Process.Start(new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Exe)!,
            ArgumentList = { "-embedded", DataDir, "-describe", path, result },
        });
        ChildProcesses.Add(process, "WinGlass");
        if (process is null) return "WinGlass could not be started.";
        if (!process.WaitForExit(300_000))
        {
            process.Kill();
            return "It took WinGlass more than five minutes to compile this shader.";
        }
        if (!File.Exists(result)) return "WinGlass could not read this file.";
        using var doc = JsonDocument.Parse(File.ReadAllText(result));
        File.Delete(result);
        if (doc.RootElement.TryGetProperty("error", out var error))
        {
            var lines = (error.GetString() ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var text = string.Join(" ", lines);
            if (text.Length > 400) text = text[..400] + "\u2026";
            // As WinGlass says it: a pack made for RetroArch uses files of RetroArch's own shader folder.
            return doc.RootElement.TryGetProperty("missing", out _)
                ? text + " A preset pack for RetroArch has to be in RetroArch's shader folder: put it there and import it from there."
                : text;
        }
        foreach (var p in doc.RootElement.GetProperty("params").EnumerateArray())
        {
            var (pass, name, desc) = (p[0].GetInt32(), p[1].GetString() ?? "", p[2].GetString() ?? "");
            if (items.FindIndex(i => i.Name == name) is var at and >= 0)
            {
                items[at] = items[at] with { Passes = [.. items[at].Passes, pass] };
                continue;
            }
            items.Add(new ShaderParam(name, desc.Length > 0 ? desc : name, p[3].GetDouble(), p[4].GetDouble(), p[5].GetDouble(), p[6].GetDouble(), [pass]));
        }
        return null;
    }
}
