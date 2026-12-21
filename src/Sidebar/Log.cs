using System.IO;

namespace Sidebar;

/// <summary>Minimal file log in %LocalAppData%\Sidebar\log.txt. Helps when something misbehaves on a test PC.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "log.txt");

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    // Checks that run again and again (every second or every few seconds) log a lasting problem only once:
    // again only when the message changes, or after Clear (the problem was gone in between).
    private static readonly Dictionary<string, string> Last = new();

    public static void Once(string key, string message, Exception? ex = null)
    {
        lock (Last)
        {
            if (Last.TryGetValue(key, out var last) && last == message) return;
            Last[key] = message;
        }
        if (ex is null) Info(message); else Error(message, ex);
    }

    public static void Clear(string key)
    {
        lock (Last) Last.Remove(key);
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 2_000_000) info.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}

internal static class AppPaths
{
    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sidebar");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string UiDir => Path.Combine(AppContext.BaseDirectory, "ui");
}
