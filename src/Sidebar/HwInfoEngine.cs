using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// HWiNFO for the RTSS overlay's battery (its layouts read the battery from HWiNFO's shared memory). Like RTSS, Sidebar
/// runs its own copy of the HWiNFO installed on this PC: copied to Sidebar's folder, with its own settings (sensors
/// only, shared memory on, no welcome screen), started unseen - no window, no tray icon - while the RTSS overlay is on.
/// The desktop HWiNFO is closed meanwhile (two copies would share one shared memory).
/// HWiNFO may not be shipped with Sidebar (its licence allows bundling only with the author's approval), so the copy
/// comes from the user's own installation. The free version's shared memory limit is left as it is: when it ends,
/// Sidebar does not restart HWiNFO to get around it.
/// </summary>
internal sealed class HwInfoEngine : IEngine, IDisposable
{
    private readonly string _copyDir = Path.Combine(AppPaths.DataDir, "hwinfo");
    private Process? _process;
    private bool _endedByItself;

    public string Name => "hwinfo";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var want = settings.OverlayOn && settings.OverlayEngine == "rtss";
        if (!want) { Stop(); _endedByItself = false; return; }
        if (_process is { HasExited: false }) return;
        if (_process is { HasExited: true })
        {
            // It ended by itself (for example the free version's shared memory limit): not started again behind the
            // user's back; turning the overlay off and on starts it again.
            if (!_endedByItself) Log.Info("[hwinfo] Sidebar's HWiNFO has ended; it starts again when the RTSS overlay is turned on again");
            _endedByItself = true;
            return;
        }
        Start();
    }

    private void Start()
    {
        try
        {
            var source = InstalledDir();
            if (source is null)
            {
                Log.Info("[hwinfo] HWiNFO is not installed: the RTSS overlay shows no battery");
                return;
            }
            Copy(source);
            var exe = Path.Combine(_copyDir, Environment.Is64BitOperatingSystem ? "HWiNFO64.exe" : "HWiNFO32.exe");
            if (!File.Exists(exe)) exe = Directory.GetFiles(_copyDir, "HWiNFO*.exe").FirstOrDefault() ?? exe;
            var ini = Path.ChangeExtension(exe, ".INI");
            // Your HWiNFO's settings are the starting point (sensors chosen for the OSD, units, license entries ...):
            // copied, never changed. Then the copy gets what it needs to run unseen for the overlay.
            var desktopIni = Path.Combine(source, Path.GetFileName(ini));
            if (File.Exists(desktopIni)) File.Copy(desktopIni, ini, overwrite: true);
            WriteSettings(ini);

            DesktopCloser.Close(Path.GetFileNameWithoutExtension(exe));
            _process = Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = _copyDir,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
            });
            if (_process is null) return;
            Log.Info($"[hwinfo] Sidebar's HWiNFO started ({FileVersionInfo.GetVersionInfo(exe).FileVersion})");
            var started = _process;
            new Thread(() => TrayHider.HideIconsOf(started, TimeSpan.FromSeconds(30), "hwinfo", hideWindows: true)) { IsBackground = true, Name = "HWiNFO tray" }.Start();
        }
        catch (Exception ex) { Log.Error("[hwinfo] could not be started", ex); }
    }

    /// <summary>The installed HWiNFO's folder (installer or a folder in Program Files), or null.</summary>
    public static string? InstalledDir()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var k = uninstall.OpenSubKey(name);
                    if (k?.GetValue("DisplayName") is not string display || !display.StartsWith("HWiNFO", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.GetValue("InstallLocation") is string dir && Directory.Exists(dir) && Directory.GetFiles(dir, "HWiNFO*.exe").Length > 0)
                        return dir.TrimEnd('\\');
                }
            }
            catch { }
        }
        foreach (var dir in new[] { @"C:\Program Files\HWiNFO64", @"C:\Program Files (x86)\HWiNFO64", @"C:\Program Files\HWiNFO32" })
            if (Directory.Exists(dir) && Directory.GetFiles(dir, "HWiNFO*.exe").Length > 0) return dir;
        return null;
    }

    private void Copy(string source)
    {
        Directory.CreateDirectory(_copyDir);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            // Settings are copied separately (and adjusted); the uninstaller is not needed.
            if (rel.EndsWith(".INI", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) continue;
            var dest = Path.Combine(_copyDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var target = new FileInfo(dest);
            var origin = new FileInfo(file);
            if (target.Exists && target.Length == origin.Length && target.LastWriteTimeUtc == origin.LastWriteTimeUtc) continue;
            try { File.Copy(file, dest, overwrite: true); }
            catch (IOException ex) { Log.Error($"[hwinfo] {rel} is in use and was not updated", ex); }
        }
    }

    /// <summary>
    /// What the copy always needs (the list that keeps HWiNFO running for an RTSS overlay): shared memory on, sensors
    /// only and shown at start, main window and sensors minimized at start, sensors minimized instead of closed, no
    /// automatic updates, no welcome or registration screens. Autostart is not needed: Sidebar starts it.
    /// Which sensors go to the OSD comes with your own settings.
    /// </summary>
    private static void WriteSettings(string ini)
    {
        Ini.Write(ini, "Settings", "SensorsOnly", "1");
        Ini.Write(ini, "Settings", "SensorsSM", "1");
        Ini.Write(ini, "Settings", "ShowWelcomeAndProgress", "0");
        Ini.Write(ini, "Settings", "MinimalizeSensors", "1");
        Ini.Write(ini, "Settings", "MinimalizeMainWnd", "1");
        Ini.Write(ini, "Settings", "ShowRegDialog", "0");
        Ini.Write(ini, "Settings", "AutoUpdate", "0");
        Ini.Write(ini, "Settings", "MinimalizeSensorsClose", "1");
    }

    private void Stop()
    {
        if (_process is not { HasExited: false } p) { _process = null; return; }
        try
        {
            p.CloseMainWindow();
            if (!p.WaitForExit(3000)) p.Kill();
            Log.Info("[hwinfo] Sidebar's HWiNFO ended");
        }
        catch { }
        _process = null;
    }

    public void Dispose() => Stop();
}
