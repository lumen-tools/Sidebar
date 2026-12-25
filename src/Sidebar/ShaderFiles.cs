using System.IO;

namespace Sidebar;

/// <summary>
/// The files a shader consists of: a preset (.slangp) names shaders, pictures and other presets (#reference), a shader
/// (.slang) includes others (#include), all relative to the file that names them. Copied together with their folders,
/// they work from the new place.
/// </summary>
internal static class ShaderFiles
{
    /// <summary>The file and all it uses, or null if one is named with its drive (it would still be read from there).
    /// "Root" is the folder all of them lie in, those their names go through ("..\crt\x.slang") included.</summary>
    public static (List<string> Files, string Root)? Collect(string file)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var open = new Queue<string>([Path.GetFullPath(file)]);
        while (open.TryDequeue(out var current))
        {
            if (!seen.Add(current) || !File.Exists(current)) continue; // a missing one: WinGlass says so when it matters
            found.Add(current);
            var extension = Path.GetExtension(current).ToLowerInvariant();
            if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" || new FileInfo(current).Length > 16 << 20) continue;
            foreach (var name in Names(File.ReadAllLines(current), extension is ".slangp" or ".params"))
            {
                string next;
                try
                {
                    if (Path.IsPathRooted(name))
                    {
                        if (File.Exists(name)) return null;
                        continue;
                    }
                    next = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current)!, name));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (!File.Exists(next)) continue;
                root = Shared(root, Highest(Path.GetDirectoryName(current)!, name));
                open.Enqueue(next);
            }
        }
        return (found, root);
    }

    private static IEnumerable<string> Names(string[] lines, bool preset)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith(preset ? "#reference" : "#include", StringComparison.Ordinal))
            {
                var rest = line[(preset ? "#reference" : "#include").Length..].Trim();
                var name = rest.StartsWith('"') ? Quoted(rest) : rest.Split(' ', '\t')[0];
                if (name.Length > 0) yield return name;
            }
            else if (preset && !line.StartsWith('#') && line.IndexOf('=') is var at and > 0)
            {
                // Any setting that names a file: shader0 = ..., a picture = ...; numbers name none.
                var value = line[(at + 1)..].Trim();
                if (value.StartsWith('"')) value = Quoted(value);
                else if (value.IndexOf("//", StringComparison.Ordinal) is var comment and >= 0) value = value[..comment].Trim();
                if (value.Contains('.')) yield return value;
            }
        }
    }

    private static string Quoted(string text)
    {
        var end = text.IndexOf('"', 1);
        return end > 0 ? text[1..end] : text[1..];
    }

    /// <summary>The highest folder a relative name goes through.</summary>
    private static string Highest(string folder, string name)
    {
        var (depth, lowest) = (0, 0);
        foreach (var part in name.Split('/', '\\'))
        {
            if (part == "..") lowest = Math.Min(lowest, --depth);
            else if (part is not ("" or ".")) depth++;
        }
        for (; lowest < 0 && Path.GetDirectoryName(folder) is { } up; lowest++) folder = up;
        return folder;
    }

    private static string Shared(string a, string b)
    {
        while (a != b && !IsBelow(b, a) && Path.GetDirectoryName(a) is { } up) a = up;
        return a;
    }

    /// <summary>Copies the files with their folders below the root. Returns the first one's place there.</summary>
    public static string Copy(List<string> files, string root, string target)
    {
        foreach (var file in files)
        {
            var to = Path.Combine(target, Path.GetRelativePath(root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: true);
            File.SetAttributes(to, FileAttributes.Normal); // a write-protected copy could not be removed again
        }
        return Path.Combine(target, Path.GetRelativePath(root, files[0]));
    }

    public static bool IsBelow(string file, string folder) =>
        file.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
