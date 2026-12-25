using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Sidebar;

/// <summary>
/// The user's own shaders (.slangp and .slang), as WinGlass's "Import custom...". An imported shader is copied with all
/// files it uses into Sidebar's settings folder (shaders\name), so the original can be deleted. Sidebar's WinGlass compiles
/// it once without a window (-describe) and tells its parameters, for the sliders, or why it does not work.
/// A preset of this kind has the id "Imported/" and the full path of its file.
/// </summary>
internal static class ShaderImports
{
    public const string Category = "Imported";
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
        public string Source { get; set; } = "";        // where it was imported from; empty: the file is used where it is
        public long Compiled { get; set; }              // when WinGlass read it; a new import starts the shader anew
        public bool Listed { get; set; } = true;        // taken off the list: still known while a setting uses it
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

    /// <summary>Its parameters as they were when it was compiled (empty while it is not yet).</summary>
    public static List<ShaderParam> Params(string path) { lock (Gate) return Find(path)?.Params ?? []; }

    /// <summary>When it was compiled last (0: never).</summary>
    public static long Compiled(string path) { lock (Gate) return Find(path)?.Compiled ?? 0; }

    /// <summary>Known already, or compiled now (takes a moment). Returns what is wrong, or null.</summary>
    public static string? Ensure(string path)
    {
        if (!File.Exists(path))
            return ShaderFiles.IsBelow(path, ListDir)
                ? "It was removed from the imported shaders. Import it again to use it."
                : $"The file is not there any more: {path}";
        lock (Gate)
        {
            if (Find(path) is not null) return null;
            if (Failed.TryGetValue(path, out var f) && f.Written == File.GetLastWriteTimeUtc(path).Ticks) return f.Error;
        }
        return Add(path, list: false);
    }

    /// <summary>Copies the shader with all files it uses into Sidebar's folder and puts it at the top of the list.</summary>
    public static (string? Id, string? Error) Import(string file)
    {
        lock (Compiling)
        {
            file = Path.GetFullPath(file);
            string? copy = null;
            if (!ShaderFiles.IsBelow(file, ListDir))
            {
                try { copy = CopyIn(file); }
                catch (Exception ex) { Log.Error($"[shader] {file} could not be copied", ex); }
            }
            if (copy is not null)
            {
                var works = Add(copy, source: file) is null;
                if (!works) DeleteCopy(copy);
                KeepOrDropOld(FolderOf(copy), drop: works);
                if (works) return (Prefix + copy, null);
            }
            // The copy does not work: the original says why. If that one works, it is used where it is.
            var error = Add(file);
            if (error is null) Log.Info($"[shader] {Path.GetFileName(file)} is used where it is: {file}");
            return error is null ? (Prefix + file, null) : (null, error);
        }
    }

    /// <summary>A shader imported again replaces its copy, so the settings and save states with it stay valid.</summary>
    private static string? CopyIn(string file)
    {
        if (!File.Exists(file) || !IsShaderFile(file) || ShaderFiles.Collect(file) is not { } found) return null;
        string? folder;
        lock (Gate) folder = Entries().FirstOrDefault(e => e.Source.Equals(file, StringComparison.OrdinalIgnoreCase))?.Path is { } known ? FolderOf(known) : null;
        if (folder is null)
        {
            var name = Path.GetFileNameWithoutExtension(file).Trim(' ', '.');
            if (name.Length > 60) name = name[..60].Trim(' ', '.');
            if (name.Length == 0) name = "shader";
            folder = Path.Combine(ListDir, name);
            for (var i = 2; Directory.Exists(folder); i++) folder = Path.Combine(ListDir, $"{name} {i}");
        }
        else if (Directory.Exists(folder))
        {
            if (Directory.Exists(folder + Old)) Directory.Delete(folder + Old, true);
            Directory.Move(folder, folder + Old); // back again if the new one does not work
        }
        var copy = ShaderFiles.Copy(found.Files, found.Root, folder);
        Log.Info($"[shader] {Path.GetFileName(file)}: {found.Files.Count} files copied to {folder}");
        return copy;
    }

    private const string Old = ".old";

    private static void KeepOrDropOld(string folder, bool drop)
    {
        try
        {
            if (!Directory.Exists(folder + Old)) return;
            if (drop) Directory.Delete(folder + Old, true);
            else if (!Directory.Exists(folder)) Directory.Move(folder + Old, folder);
        }
        catch (Exception ex) { Log.Error($"[shader] {folder + Old} is left over", ex); }
    }

    /// <summary>The folder of a copy: the one directly in "shaders".</summary>
    private static string FolderOf(string copy) =>
        Path.Combine(ListDir, Path.GetRelativePath(ListDir, copy).Split(Path.DirectorySeparatorChar)[0]);

    private static void DeleteCopy(string copy)
    {
        try { if (ShaderFiles.IsBelow(copy, ListDir) && Directory.Exists(FolderOf(copy))) Directory.Delete(FolderOf(copy), true); }
        catch (Exception ex) { Log.Error($"[shader] the copy {copy} could not be deleted", ex); }
    }

    /// <summary>Compiles the file and puts it at the top of the list. Returns what is wrong, or null.</summary>
    private static string? Add(string path, bool list = true, string source = "")
    {
        lock (Compiling)
        {
            string? error;
            List<ShaderParam> items = [];
            try
            {
                if (!IsId(Prefix + path)) return "Only .slangp and .slang files on a drive of this PC can be imported, with a path of less than 260 characters.";
                error = Describe(path, items);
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
                    return error;
                }
                Failed.Remove(path);
                var listed = list || Find(path)?.Listed == true;
                if (source.Length == 0) source = Find(path)?.Source ?? "";
                // Its copy takes the place of the same file used where it is.
                Entries().RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || (source.Length > 0 && e.Path.Equals(source, StringComparison.OrdinalIgnoreCase)));
                Entries().Insert(0, new Entry { Path = path, Source = source, Compiled = DateTime.UtcNow.Ticks, Params = items, Listed = listed });
                Save();
            }
            Log.Info($"[shader] imported {Path.GetFileName(path)}: {items.Count} parameters");
            return null;
        }
    }

    /// <summary>Takes a shader off the list and deletes Sidebar's copy; the user's own file stays.</summary>
    public static void Remove(string path)
    {
        lock (Gate)
        {
            if (Find(path) is not { } e) return;
            if (ShaderFiles.IsBelow(path, ListDir)) { Entries().Remove(e); DeleteCopy(path); }
            else e.Listed = false; // used where it is: still known while a setting uses it
            Save();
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
