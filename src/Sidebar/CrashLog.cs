using System.Diagnostics;
using System.IO;

namespace Sidebar;

/// <summary>
/// If Sidebar ends without having been closed, the log says why: an error on one of its own threads at once, and what
/// Windows has noted down (a crash inside Windows' own parts, a freeze) at the next start.
/// </summary>
internal static class CrashLog
{
    private static string Marker => Path.Combine(AppPaths.DataDir, "running");

    public static void Start()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) => { try { Log.Error("Sidebar ends because of an error", args.ExceptionObject as Exception); } catch { } };
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Error("An error in the background", args.Exception); args.SetObserved(); };
        DateTime? since = null;
        try
        {
            if (File.Exists(Marker)) since = File.GetLastWriteTimeUtc(Marker);
            File.WriteAllText(Marker, "");
        }
        catch (Exception ex) { Log.Error("[crash] marker", ex); }
        if (since is { } from) Task.Run(() => Report(from));
    }

    /// <summary>Sidebar was closed in an orderly way.</summary>
    public static void Ended() { try { File.Delete(Marker); } catch { } }

    /// <summary>A Sidebar that has ended was not closed: it crashed or was killed.</summary>
    public static bool Left() { try { return File.Exists(Marker); } catch { return false; } }

    private static void Report(DateTime from)
    {
        try
        {
            Log.Info($"[crash] the Sidebar started at {from.ToLocalTime():yyyy-MM-dd HH:mm:ss} was not closed properly");
            using var log = new EventLog("Application");
            var found = 0;
            for (int i = log.Entries.Count - 1, seen = 0; i >= 0 && seen < 3000 && found < 3; i--, seen++)
            {
                var entry = log.Entries[i];
                if (entry.TimeGenerated.ToUniversalTime() < from) break;
                if (entry.Source is not ("Application Error" or "Application Hang" or ".NET Runtime" or "Windows Error Reporting")) continue;
                if (!entry.Message.Contains("Sidebar", StringComparison.OrdinalIgnoreCase)) continue;
                var text = string.Join(" | ", entry.Message.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
                Log.Info($"[crash] Windows, {entry.TimeGenerated:HH:mm:ss}, {entry.Source}: {text[..Math.Min(text.Length, 900)]}");
                found++;
            }
            if (found == 0) Log.Info("[crash] Windows has noted nothing down about it");
        }
        catch (Exception ex) { Log.Info("[crash] Windows' notes could not be read: " + ex.Message); }
    }
}
