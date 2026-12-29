using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// HWiNFO for the RTSS overlay's battery (its layouts read the battery from HWiNFO's shared memory). Like RTSS, Sidebar
/// runs its own copy of the HWiNFO installed on this PC: copied to Sidebar's folder, with its own settings (sensors
/// only, shared memory on, no welcome screen), started unseen - no window, no tray icon - while the RTSS overlay is on.
/// The desktop HWiNFO is closed as long as Sidebar runs (two copies would share one shared memory).
/// HWiNFO may not be shipped with Sidebar (its licence allows bundling only with the author's approval), so the copy
/// comes from the user's own installation. The free version's shared memory limit is left as it is: when it ends,
/// Sidebar does not restart HWiNFO to get around it.
/// </summary>
internal sealed class HwInfoEngine : IEngine, IDisposable, IDesktopCounterpart
{
    /// <summary>True while Sidebar's own copy runs. The desktop HWiNFO is closed as long as Sidebar runs, like RTSS.</summary>
    public bool Active => _process is { HasExited: false };
    public string[] DesktopNames { get; } = ["HWiNFO64", "HWiNFO32"];

    private readonly string _copyDir = Path.Combine(AppPaths.DataDir, "hwinfo");
    private volatile Process? _process;
    private bool _endedByItself;
    private bool _failed;
    private bool _recovered;
    private readonly object _gate = new();

    public string Name => "hwinfo";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        if (!_recovered)
        {
            // Sidebar did not end cleanly last time: the desktop HWiNFO gets its settings back, whatever is on now.
            _recovered = true;
            Restore();
            HwInfoTrace.EndOrphan();
            HwInfoTrace.EndOrphan("PresentMonDataProvider", "PresentMon"); // RTSS's, if Sidebar was ended in between
        }
        var want = settings.OverlayOn && settings.OverlayEngine == "rtss" && settings.Overlay != "0"; // level 0 shows no battery
        if (!want) { Stop(); _endedByItself = false; _failed = false; return; }
        if (_process is { HasExited: false } || _failed) return;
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
            // Own settings, not the desktop HWiNFO's: the RTSS overlays read HWiNFO's shared memory only, so HWiNFO's own
            // OSD (sensors sent to RTSS by HWiNFO) stays off - it would add its text to the overlay.
            // Written anew each time: nothing an earlier copy took along or changed stays in it.
            var ini = Path.ChangeExtension(exe, ".INI");
            File.Delete(ini);
            WriteSettings(ini);

            if (!Launcher.IsElevated())
            {
                // Never a UAC prompt in the middle of a game: without administrator rights Sidebar does not start it.
                Log.Info("[hwinfo] Sidebar runs without administrator rights: HWiNFO is not started");
                _failed = true;
                return;
            }
            DesktopCloser.Close(Path.GetFileNameWithoutExtension(exe));
            // Its sensor settings are in the registry, shared by every HWiNFO: the desktop's are put aside meanwhile.
            // (After closing the desktop HWiNFO, which writes them when it ends.)
            try { HwInfoIsolation.SaveAndPrepare(); }
            catch (Exception ex) { Log.Error("[hwinfo] desktop HWiNFO's sensor settings could not be put aside", ex); Restore(); }
            _process = OwnDesktop ? StartOutOfSight(exe, _copyDir) : StartWithoutFocus(exe, _copyDir);
            if (_process is null) { Restore(); return; }
            ChildProcesses.Add(_process, "HWiNFO");
            Log.Info($"[hwinfo] Sidebar's HWiNFO started ({FileVersionInfo.GetVersionInfo(exe).FileVersion})");
            var started = _process;
            started.Exited += (_, _) =>
            {
                // It ended by itself: the desktop's settings come back right away. (Not if a new one runs already.)
                lock (_gate) if (ReferenceEquals(_process, started)) { Restore(); HwInfoTrace.EndOrphan(); }
            };
            started.EnableRaisingEvents = true;
            // Watched before its windows are hidden: hiding them would pass the focus on to any window.
            new Thread(() => FocusKeeper.Watch(started, "hwinfo", TimeSpan.FromSeconds(30))) { IsBackground = true, Name = "HWiNFO focus" }.Start();
            new Thread(() => TrayHider.HideIconsOf(started, TimeSpan.FromSeconds(30), "hwinfo", hideWindows: true)) { IsBackground = true, Name = "HWiNFO tray" }.Start();
            new Thread(() => HwInfoBattery.Watch(started)) { IsBackground = true, Name = "HWiNFO battery" }.Start();
        }
        catch (Exception ex)
        {
            // Tried once per switching on: no new attempt (and log entry) with every change in the panel.
            _failed = true;
            Log.Error("[hwinfo] could not be started", ex);
            Restore();
        }
    }

    /// <summary>For tests.</summary>
    internal static bool OwnDesktop { get; set; } = true;
    private static IntPtr _desktop; // kept as long as Sidebar runs

    /// <summary>
    /// On a desktop of its own that is never shown. About three seconds after its start HWiNFO makes its windows and takes
    /// the focus, however it is started; the task view and the Game Bar close at once then, and giving it back is too late.
    /// From another desktop it cannot take it, and has no window and no tray icon where the user is.
    /// </summary>
    private static Process StartOutOfSight(string exe, string folder)
    {
        const string name = "SidebarHWiNFO";
        if (_desktop == IntPtr.Zero) _desktop = CreateDesktopW(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000 /* GENERIC_ALL */, IntPtr.Zero);
        if (_desktop == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var info = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = "WinSta0\\" + name, dwFlags = 1 /* STARTF_USESHOWWINDOW */, wShowWindow = 7 /* SW_SHOWMINNOACTIVE */ };
        // It asks for administrator rights, which only the shell can grant, and the shell cannot start it on another desktop.
        // Sidebar has them already: it is told to run with Sidebar's.
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.OrdinalIgnoreCase);
        environment["__COMPAT_LAYER"] = "RunAsInvoker";
        var block = Marshal.StringToHGlobalUni(string.Concat(environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(e => $"{e.Key}={e.Value}\0")) + "\0");
        try
        {
            if (!CreateProcessW(exe, new System.Text.StringBuilder("\"" + exe + "\""), IntPtr.Zero, IntPtr.Zero, false, 0x400 /* CREATE_UNICODE_ENVIRONMENT */, block, folder, ref info, out var its))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try { return Process.GetProcessById((int)its.dwProcessId); }
            finally { Native.CloseHandle(its.hThread); Native.CloseHandle(its.hProcess); }
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION process);

    /// <summary>
    /// Minimized and without the focus, which stays with the game. (.NET's own "minimized" makes the program the active
    /// one, and Lossless Scaling then waits for the game to come back.)
    /// </summary>
    private static Process? StartWithoutFocus(string exe, string folder)
    {
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            fMask = 0x40 /* SEE_MASK_NOCLOSEPROCESS */ | 0x100 /* SEE_MASK_NOASYNC */ | 0x400 /* SEE_MASK_FLAG_NO_UI */,
            lpVerb = "runas", lpFile = exe, lpDirectory = folder,
            nShow = 7 /* SW_SHOWMINNOACTIVE */,
        };
        if (!ShellExecuteExW(ref info)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (info.hProcess == IntPtr.Zero) return null;
        try { return Process.GetProcessById((int)GetProcessId(info.hProcess)); }
        finally { Native.CloseHandle(info.hProcess); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow;
        public IntPtr hInstApp, lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon, hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO info);
    [DllImport("kernel32.dll")] private static extern uint GetProcessId(IntPtr process);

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
    /// automatic updates, no welcome or registration screens. Autostart is not needed: Sidebar starts it. Its tray icon
    /// and windows are removed as long as it runs.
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
        lock (_gate)
        {
            if (_process is not { HasExited: false }) { if (_process is not null) Restore(); _process = null; return; }
        }
        var p = _process!;
        try
        {
            if (!p.CloseMainWindow() || !p.WaitForExit(3000)) // out of sight it has no window to be asked with { p.Kill(); p.WaitForExit(3000); }
            Log.Info("[hwinfo] Sidebar's HWiNFO ended");
        }
        catch { }
        lock (_gate) { _process = null; Restore(); }
        HwInfoTrace.EndOrphan();
    }

    private static void Restore()
    {
        try { HwInfoIsolation.Restore(); }
        catch (Exception ex) { Log.Error("[hwinfo] desktop HWiNFO's sensor settings could not be restored (tried again at the next start)", ex); }
    }

    public void Dispose() => Stop();
}
