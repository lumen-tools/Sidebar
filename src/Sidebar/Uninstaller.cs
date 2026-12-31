using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace Sidebar;

/// <summary>
/// Run by the uninstaller (Sidebar.exe --uninstall). Everything Sidebar created is its own, so it all goes:
/// the running instance and its engines, the autostart task, the data folder (profiles, the RTSS copy, logs)
/// and its registry keys. The one setting outside Sidebar, the Windows default audio device, is given back.
/// External programs (HiFi-Cable, Lossless Scaling) are not touched here: the setup asks about them.
/// </summary>
internal static class Uninstaller
{
    public static void Run(string quitEventName)
    {
        Log.Info("Uninstall");

        // 1. Stop the running Sidebar; it stops its engines and restores the audio device itself.
        Launcher.Signal(quitEventName);
        var me = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("Sidebar").Where(p => p.Id != me))
        {
            try { if (!p.WaitForExit(10000)) p.Kill(); } catch { }
        }
        // Engines that might have been left behind by a crash.
        foreach (var name in new[] { "LTMangoHudWindows", "WinGlass", "RTSS", "RTSSHooksLoader64", "RTSSHooksLoader", "EncoderServer64", "EncoderServer", "HWiNFO64", "HWiNFO32", "SidebarStart", "Sidebar" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (p.Id == me) continue; // the uninstall runs as SidebarStart.exe itself
                    var path = Native.GetProcessPath((uint)p.Id) ?? "";
                    if (path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase)) p.Kill();
                }
                catch { }
            }

        // 2. Audio device and the desktop RTSS's entries, in case Sidebar was not running cleanly.
        RestoreDefaultDevice();
        try { ControllerBridge.Restore(); } catch (Exception ex) { Log.Error("controllers could not be shown again", ex); }
        try { RtssIsolation.Restore(); } catch (Exception ex) { Log.Error("RTSS entries could not be restored", ex); }

        try { HwInfoIsolation.Restore(); } catch (Exception ex) { Log.Error("HWiNFO settings could not be restored", ex); }

        // 3. Autostart task.
        Autostart.Set(false);

        // 4. Registry keys of Sidebar and its engines.
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\lumen-tools\Sidebar", throwOnMissingSubKey: false); } catch { }
        CrashNote.Forget();

        // 5. Data folder (profiles, RTSS copy, engine settings, WebView2 cache, logs). The user's settings stay when the
        //    uninstaller was told to keep them (the default): a new version or a reinstall starts with them.
        var data = AppPaths.DataDir;
        var marker = Path.Combine(data, "keep-settings");
        if (File.Exists(marker))
        {
            var keep = new[] { "profiles.json", "surround.json", "setup-done", "rooms", "shaders" };
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var left = false;
                foreach (var entry in Directory.EnumerateFileSystemEntries(data))
                {
                    if (keep.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)) continue;
                    try { if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry); }
                    catch { left = true; }
                }
                if (!left) break;
                Thread.Sleep(500);
            }
            return;
        }
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { if (Directory.Exists(data)) Directory.Delete(data, recursive: true); break; }
            catch { Thread.Sleep(500); }
        }
    }

    /// <summary>
    /// Windows still plays to Hi-Fi Cable, where nothing is heard without Sidebar: back to the device surround
    /// played on, else the one before it, else the first there is. True if Windows was switched. After a crash not if a
    /// new Sidebar runs already: it would take the change for the user's choice.
    /// </summary>
    internal static bool RestoreDefaultDevice(bool afterCrash = false)
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            if (!SurroundEngine.IsCable(e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))) return false;

            var there = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Where(d => !SurroundEngine.IsCable(d)).ToList();
            var before = new List<string?>();
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppPaths.DataDir, "surround.json")));
                foreach (var name in new[] { "HeardOnId", "PreviousDefaultId", "HeadphonesDeviceId" })
                    if (doc.RootElement.TryGetProperty(name, out var id)) before.Add(id.GetString());
            }
            catch { } // no surround.json: the first there is
            var back = before.Select(id => there.FirstOrDefault(d => d.ID == id)).FirstOrDefault(d => d is not null) ?? there.FirstOrDefault();
            if (back is null || (afterCrash && CrashNote.SidebarRuns()) || !Audio.PolicyConfig.SetDefault(back.ID)) return false;
            Log.Info($"[surround] Windows plays to {back.FriendlyName} again");
            return true;
        }
        catch (Exception ex) { Log.Error("[surround] the Windows output could not be given back", ex); return false; }
    }
}
