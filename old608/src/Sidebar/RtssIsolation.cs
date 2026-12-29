using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// Keeps Sidebar's RTSS copy apart from the desktop RTSS. RTSS keeps some things in system-wide places that every
/// copy shares, and they cannot be pointed elsewhere without changing RTSS:
/// <list type="bullet">
/// <item>Software\Unwinder\RTSS (its install path and program settings),</item>
/// <item>its Vulkan layer in Software\Khronos\Vulkan\ImplicitLayers (every RTSS registers its own; the desktop's layer
/// would otherwise also run in games and read the desktop profiles),</item>
/// <item>its start with Windows (Run key or a scheduled task).</item>
/// </list>
/// Before Sidebar's RTSS starts, these are saved and the desktop RTSS's Vulkan layer is switched off; when Sidebar's
/// RTSS ends, everything is put back exactly as it was. The saved state is kept on disk, so a shutdown in between is
/// put right at the next start of Sidebar, and by the uninstaller.
/// </summary>
internal static class RtssIsolation
{
    private static readonly string StateFile = Path.Combine(AppPaths.DataDir, "rtss-desktop-state.json");

    private sealed record Value(string Hive, string View, string Key, string Name, string Kind, string Data);
    private sealed record Snapshot(List<Value> Values, List<string[]> Keys, Dictionary<string, string?> Tasks);

    private static readonly (RegistryHive Hive, RegistryView View)[] Places =
    [
        (RegistryHive.CurrentUser, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32),
    ];

    private const string RtssKey = @"Software\Unwinder\RTSS";
    private const string LayersKey = @"Software\Khronos\Vulkan\ImplicitLayers";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly string[] TaskNames = ["RTSS", "RivaTuner Statistics Server", "RivaTunerStatisticsServer"];

    private static bool IsRtssValue(string key, string name) => key switch
    {
        RtssKey => true,
        LayersKey => name.Contains("RTSSVkLayer", StringComparison.OrdinalIgnoreCase),
        RunKey => name.Contains("RTSS", StringComparison.OrdinalIgnoreCase) || name.Contains("RivaTuner", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>True while the desktop state is saved and Sidebar's RTSS may have changed it.</summary>
    public static bool Saved => File.Exists(StateFile);

    /// <summary>Saves the desktop RTSS's shared entries and switches its Vulkan layer off. Call before starting the copy.</summary>
    public static void SaveAndPrepare(string copyDir)
    {
        if (Saved) Restore(); // left over from a session that did not end cleanly
        var snap = new Snapshot([], [], []);
        foreach (var (hive, view) in Places)
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            foreach (var keyPath in new[] { RtssKey, LayersKey, RunKey })
            {
                using var key = root.OpenSubKey(keyPath);
                if (key is null) continue;
                if (keyPath == RtssKey) snap.Keys.Add([hive.ToString(), view.ToString(), keyPath]);
                foreach (var name in key.GetValueNames())
                {
                    if (!IsRtssValue(keyPath, name)) continue;
                    var kind = key.GetValueKind(name);
                    snap.Values.Add(new Value(hive.ToString(), view.ToString(), keyPath, name, kind.ToString(), Encode(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), kind)));
                }
            }
        }
        foreach (var task in TaskNames) snap.Tasks[task] = ExportTask(task);

        Directory.CreateDirectory(AppPaths.DataDir);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(snap));
        Log.Info($"[fps-limit] desktop RTSS state saved ({snap.Values.Count} registry values, {snap.Tasks.Count(t => t.Value is not null)} tasks)");

        // The desktop RTSS's Vulkan layer stays registered but switched off (1) while Sidebar's RTSS runs.
        foreach (var v in snap.Values.Where(v => v.Key == LayersKey))
        {
            if (v.Name.StartsWith(copyDir, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var root = RegistryKey.OpenBaseKey(Enum.Parse<RegistryHive>(v.Hive), Enum.Parse<RegistryView>(v.View));
                using var key = root.OpenSubKey(LayersKey, writable: true);
                key?.SetValue(v.Name, 1, RegistryValueKind.DWord);
            }
            catch (Exception ex) { Log.Error("[fps-limit] desktop RTSS Vulkan layer could not be switched off", ex); }
        }
    }

    /// <summary>Puts the desktop RTSS's shared entries back exactly as they were. Call after the copy has ended.</summary>
    public static void Restore()
    {
        if (!Saved) return;
        Snapshot? snap;
        try { snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(StateFile)); }
        catch (Exception ex) { Log.Error("[fps-limit] saved desktop RTSS state unreadable", ex); File.Delete(StateFile); return; }
        if (snap is null) { File.Delete(StateFile); return; }

        var failed = false;
        foreach (var (hive, view) in Places)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                foreach (var keyPath in new[] { RtssKey, LayersKey, RunKey })
                {
                    var before = snap.Values.Where(v => v.Hive == hive.ToString() && v.View == view.ToString() && v.Key == keyPath).ToList();
                    var keyExisted = keyPath != RtssKey || snap.Keys.Any(k => k[0] == hive.ToString() && k[1] == view.ToString());
                    using var key = root.OpenSubKey(keyPath, writable: true);
                    if (key is null)
                    {
                        if (before.Count == 0) continue;
                        using var created = root.CreateSubKey(keyPath, writable: true);
                        foreach (var v in before) created.SetValue(v.Name, Decode(v), Enum.Parse<RegistryValueKind>(v.Kind));
                        continue;
                    }
                    // Values Sidebar's RTSS added go, values it changed or removed come back.
                    foreach (var name in key.GetValueNames())
                        if (IsRtssValue(keyPath, name) && !before.Any(v => v.Name == name)) key.DeleteValue(name, false);
                    foreach (var v in before) key.SetValue(v.Name, Decode(v), Enum.Parse<RegistryValueKind>(v.Kind));
                    if (keyPath == RtssKey && !keyExisted && key.ValueCount == 0 && key.SubKeyCount == 0)
                    {
                        key.Close();
                        root.DeleteSubKey(keyPath, false);
                    }
                }
            }
            catch (Exception ex) { failed = true; Log.Error($"[fps-limit] desktop RTSS state could not be restored ({hive}, {view})", ex); }
        }

        foreach (var (name, xml) in snap.Tasks)
        {
            var now = ExportTask(name);
            if (now == xml) continue;
            if (xml is null) Schtasks("/Delete", "/F", "/TN", name);
            else
            {
                var file = Path.Combine(Path.GetTempPath(), $"sidebar-rtss-task-{Guid.NewGuid():N}.xml");
                File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
                Schtasks("/Create", "/F", "/TN", name, "/XML", file);
                File.Delete(file);
            }
        }

        if (!failed) File.Delete(StateFile);
        Log.Info(failed ? "[fps-limit] desktop RTSS state partly restored; trying again next time" : "[fps-limit] desktop RTSS state restored");
    }

    private static string Encode(object? data, RegistryValueKind kind) => data switch
    {
        null => "",
        byte[] b => Convert.ToBase64String(b),
        string[] a => JsonSerializer.Serialize(a),
        int i => i.ToString(),
        long l => l.ToString(),
        _ => data.ToString() ?? "",
    };

    private static object Decode(Value v) => Enum.Parse<RegistryValueKind>(v.Kind) switch
    {
        RegistryValueKind.Binary or RegistryValueKind.None => Convert.FromBase64String(v.Data),
        RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(v.Data) ?? [],
        RegistryValueKind.DWord => unchecked((int)long.Parse(v.Data)),
        RegistryValueKind.QWord => long.Parse(v.Data),
        _ => v.Data,
    };

    private static string? ExportTask(string name)
    {
        var (code, output) = Schtasks("/Query", "/TN", name, "/XML");
        return code == 0 && output.Contains("<Task", StringComparison.OrdinalIgnoreCase) ? output : null;
    }

    private static (int Code, string Output) Schtasks(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, output);
        }
        catch { return (-1, ""); }
    }
}
