using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// FPS limit through Sidebar's own copy of RivaTuner Statistics Server. RTSS is never shipped with Sidebar:
/// the copy is made from the RTSS installed on this PC, into %LocalAppData%\Sidebar\rtss, with its own profiles.
/// The desktop RTSS keeps its settings. Only one RTSS can run at a time, so Sidebar leaves a running desktop
/// RTSS alone and reports it instead of starting its copy.
/// </summary>
internal sealed class RtssEngine : IEngine, IDisposable, IDesktopCounterpart
{
    private readonly string _copyDir = Path.Combine(AppPaths.DataDir, "rtss");
    private Process? _process;
    private Hooks? _hooks;
    private readonly Dictionary<string, int> _applied = new(StringComparer.OrdinalIgnoreCase);
    private bool _startedEarly;
    private int? _globalLimit; // the limit now in the global profile (null: not set since RTSS started)

    public string Name => "fps-limit";
    public bool Active => IsOurRtssRunning();
    public string[] DesktopNames { get; } = [DesktopCloser.Rtss];
    public string Status { get; private set; } = "";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var limit = !settings.FpsLimitOn || settings.FpsLimit == "off" ? 0 : int.Parse(settings.FpsLimit);
        // RTSS only gets properly into games that start after it: Sidebar's RTSS starts with Sidebar,
        // not when the first game appears.
        if (!_startedEarly) { _startedEarly = true; if (InstalledRtssDir() is not null || Directory.Exists(_copyDir)) EnsureRunning(); }
        if (game is null) return; // the limit is per game executable

        // The limit lives in RTSS's global profile, which every hooked game reads live: a game picks its profile when
        // it starts, so a per-game profile made later would only work after a restart of the game. Sidebar keeps
        // the per-game values itself and puts the current game's value into the global profile.
        if (_globalLimit == limit && IsOurRtssRunning()) { _applied[game.Exe] = limit; return; }
        if (limit == 0 && _globalLimit is null && !Directory.Exists(_copyDir)) return; // nothing to undo

        if (!EnsureRunning()) return;
        try
        {
            _hooks ??= new Hooks(Path.Combine(_copyDir, "RTSSHooks64.dll"));
            _hooks.SetGlobal("FramerateLimit", limit);
            _globalLimit = limit;
            _applied[game.Exe] = limit;
            Status = "";
            // RTSS's hooks stay in a game until it ends: a game started while the desktop RTSS ran still reads
            // the desktop's profiles and never sees Sidebar's limit.
            Native.GetWindowThreadProcessId(game.Window, out var pid);
            var foreign = ForeignHooks(pid);
            if (foreign is not null)
            {
                Status = "Restart the game: it still runs with the desktop RTSS";
                Log.Info($"[fps-limit] {game.Exe} has the desktop RTSS loaded ({foreign}); the limit applies after a restart of the game");
            }
            Log.Info($"[fps-limit] {game.Exe}: {(limit == 0 ? "off" : limit + " fps")}");
            if (limit > 0 && foreign is null)
            {
                // Is RTSS really in the game? Checked now and once more a few seconds later (hooks can come late).
                var exe = game.Exe;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var report = HookReport(pid, exe);
                    Log.Info($"[fps-limit] {exe}: {report.Text}");
                    if (report.Hooked) return;
                    Thread.Sleep(4000);
                    report = HookReport(pid, exe);
                    Log.Info($"[fps-limit] {exe} (4 s later): {report.Text}");
                    if (!report.Hooked)
                    {
                        Status = "RTSS is not in this game yet: restart the game";
                        StatusChanged?.Invoke();
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Status = "FPS limit could not be set";
            Log.Error("RTSS profile could not be changed", ex);
        }
    }

    public event Action? StatusChanged;

    private static readonly string[] ApiNames =
        ["?", "OpenGL", "DirectDraw", "Direct3D 8", "Direct3D 9", "Direct3D 9Ex", "Direct3D 10", "Direct3D 11", "Direct3D 12", "Direct3D 12 AFR", "Vulkan"];

    /// <summary>Whether RTSS's hooks are in the game: its modules and its entry in RTSS's shared memory (with the graphics API).</summary>
    private (bool Hooked, string Text) HookReport(uint pid, string exe)
    {
        var modules = RtssModules(pid);
        string shared;
        var inShared = false;
        try
        {
            using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", System.IO.MemoryMappedFiles.MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
            var signature = view.ReadUInt32(0);
            var entrySize = view.ReadUInt32(8);
            var arrOffset = view.ReadUInt32(12);
            var arrSize = view.ReadUInt32(16);
            shared = signature == 0x52545353 ? "not in RTSS's list" : "RTSS's list not ready";
            for (uint i = 0; signature == 0x52545353 && i < arrSize; i++)
            {
                long at = arrOffset + i * (long)entrySize;
                if (view.ReadUInt32(at) != pid) continue;
                var flags = view.ReadUInt32(at + 4 + 260);
                var api = (int)(flags & 0xFFFF);
                shared = $"in RTSS's list, {(api < ApiNames.Length ? ApiNames[api] : "API " + api)}";
                inShared = true;
                break;
            }
        }
        catch (FileNotFoundException) { shared = "RTSS's list does not exist (RTSS not running?)"; }
        catch (Exception ex) { shared = "RTSS's list unreadable: " + ex.Message; }
        var mods = modules.Count == 0 ? "no RTSS hooks loaded" : "hooks: " + string.Join(", ", modules.Select(m => m.StartsWith(_copyDir, StringComparison.OrdinalIgnoreCase) ? "Sidebar's " + Path.GetFileName(m) : m));
        // RTSS's list is the real test: a game is in it only once RTSS has hooked its graphics. Hooks that were loaded
        // into a game that was already running often never get there.
        var listReadable = shared.StartsWith("in RTSS") || shared.StartsWith("not in RTSS");
        var hooked = listReadable ? inShared : modules.Any(m => m.StartsWith(_copyDir, StringComparison.OrdinalIgnoreCase));
        return (hooked, $"pid {pid}, {mods}; {shared}");
    }

    /// <summary>The paths of all RTSS hook DLLs loaded in a process.</summary>
    private static List<string> RtssModules(uint pid)
    {
        var found = new List<string>();
        if (pid == 0) return found;
        var h = OpenProcess(0x0400 | 0x0010 /* QUERY_INFORMATION | VM_READ */, false, pid);
        if (h == IntPtr.Zero) return found;
        try
        {
            var modules = new IntPtr[2048];
            if (!EnumProcessModulesEx(h, modules, modules.Length * IntPtr.Size, out var needed, 0x03 /* LIST_MODULES_ALL */)) return found;
            var count = Math.Min(modules.Length, needed / IntPtr.Size);
            var name = new System.Text.StringBuilder(1024);
            for (var i = 0; i < count; i++)
            {
                name.Clear();
                if (GetModuleFileNameExW(h, modules[i], name, name.Capacity) == 0) continue;
                var file = Path.GetFileName(name.ToString());
                if (file.StartsWith("RTSSHooks", StringComparison.OrdinalIgnoreCase) || file.StartsWith("RTSSVkLayer", StringComparison.OrdinalIgnoreCase))
                    found.Add(name.ToString());
            }
        }
        catch { }
        finally { CloseHandle(h); }
        return found;
    }

    /// <summary>The path of an RTSS hook DLL in the game that is not Sidebar's copy, or null.</summary>
    private string? ForeignHooks(uint pid)
    {
        if (pid == 0) return null;
        var h = OpenProcess(0x0400 | 0x0010 /* QUERY_INFORMATION | VM_READ */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var modules = new IntPtr[1024];
            if (!EnumProcessModulesEx(h, modules, modules.Length * IntPtr.Size, out var needed, 0x03 /* LIST_MODULES_ALL */)) return null;
            var count = Math.Min(modules.Length, needed / IntPtr.Size);
            var name = new System.Text.StringBuilder(1024);
            for (var i = 0; i < count; i++)
            {
                name.Clear();
                if (GetModuleFileNameExW(h, modules[i], name, name.Capacity) == 0) continue;
                var path = name.ToString();
                var file = Path.GetFileName(path);
                if (!file.Equals("RTSSHooks64.dll", StringComparison.OrdinalIgnoreCase) && !file.Equals("RTSSHooks.dll", StringComparison.OrdinalIgnoreCase)) continue;
                if (!path.StartsWith(_copyDir, StringComparison.OrdinalIgnoreCase)) return path;
            }
            return null;
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool EnumProcessModulesEx(IntPtr process, [Out] IntPtr[] modules, int size, out int needed, uint filter);
    [DllImport("psapi.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleFileNameExW(IntPtr process, IntPtr module, System.Text.StringBuilder name, int size);

    // ---------- the copy ----------

    private static string? InstalledRtssDir()
    {
        foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Unwinder\RTSS", @"SOFTWARE\Unwinder\RTSS" })
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            if (k?.GetValue("InstallDir") is string dir && File.Exists(Path.Combine(dir, "RTSS.exe"))) return dir;
        }
        foreach (var dir in new[] { @"C:\Program Files (x86)\RivaTuner Statistics Server", @"C:\Program Files\RivaTuner Statistics Server" })
            if (File.Exists(Path.Combine(dir, "RTSS.exe"))) return dir;
        return null;
    }

    /// <summary>Copies RTSS once (and again after the installed RTSS was updated), without its profiles.</summary>
    private bool EnsureCopy()
    {
        var source = InstalledRtssDir();
        var copyExe = Path.Combine(_copyDir, "RTSS.exe");
        if (source is null)
        {
            if (File.Exists(copyExe)) return true; // a copy made earlier still works
            Status = "RTSS is not installed";
            Log.Error("RTSS not found on this PC");
            return false;
        }

        // "separate-1": copies made by Sidebar 1.0.0/1.0.1 took the desktop's global profile along; they are made again.
        var sourceVersion = (FileVersionInfo.GetVersionInfo(Path.Combine(source, "RTSS.exe")).FileVersion ?? "") + "|separate-1";
        var stamp = Path.Combine(_copyDir, "sidebar-source-version.txt");
        if (File.Exists(copyExe) && File.Exists(stamp) && File.ReadAllText(stamp) == sourceVersion) return true;

        Log.Info($"[fps-limit] copying RTSS {sourceVersion} from {source}");
        var stampText = File.Exists(stamp) ? File.ReadAllText(stamp) : "";
        if (!stampText.EndsWith("|separate-1"))
        {
            // Profiles of an earlier copy may come from the desktop RTSS: start them over (Sidebar sets its limits again).
            var oldProfiles = Path.Combine(_copyDir, "Profiles");
            try { if (Directory.Exists(oldProfiles)) Directory.Delete(oldProfiles, true); } catch (Exception ex) { Log.Error("old RTSS copy profiles could not be removed", ex); }
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            // Nothing of the desktop RTSS's settings comes along: no profiles (not even Global), no plugin settings.
            // The copy starts from RTSS's own templates (ProfileTemplates) and keeps its own from then on.
            if (rel.StartsWith("Profiles" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(_copyDir, rel))) continue;
            // RTSS's plugins (hardware monitoring, some with kernel drivers) are not needed for the FPS limit.
            if (rel.StartsWith("Plugins" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var dest = Path.Combine(_copyDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var target = new FileInfo(dest);
            var origin = new FileInfo(file);
            if (target.Exists && target.Length == origin.Length && target.LastWriteTimeUtc == origin.LastWriteTimeUtc) continue; // unchanged
            try { File.Copy(file, dest, overwrite: true); }
            catch (IOException ex) when (target.Exists)
            {
                // In use (a driver or DLL still loaded): the old file stays. Only RTSS itself and its hooks must be current.
                var essential = rel.Equals("RTSS.exe", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("RTSSHooks", StringComparison.OrdinalIgnoreCase);
                Log.Error($"[fps-limit] {rel} is in use and was not updated", essential ? ex : null);
                if (essential) throw;
            }
        }
        // Plugins from earlier copies stay unused: RTSS of Sidebar loads no plugins (removed where possible).
        try
        {
            var plugins = Path.Combine(_copyDir, "Plugins");
            if (Directory.Exists(plugins))
                foreach (var f in Directory.EnumerateFiles(plugins, "*.dll", SearchOption.AllDirectories))
                    try { File.Delete(f); } catch { }
        }
        catch { }
        // Global profile from RTSS's template, as RTSS itself does on first save.
        var global = Path.Combine(_copyDir, "Profiles", "Global");
        var template = Path.Combine(_copyDir, "ProfileTemplates", "Global");
        Directory.CreateDirectory(Path.Combine(_copyDir, "Profiles"));
        if (!File.Exists(global) && File.Exists(template)) File.Copy(template, global);
        File.WriteAllText(stamp, sourceVersion);
        return true;
    }

    // ---------- the process ----------

    private bool IsOurRtssRunning() => _process is { HasExited: false };

    private bool EnsureRunning()
    {
        if (IsOurRtssRunning()) return true;

        // Never two RTSS side by side: the desktop RTSS is closed while Sidebar's copy works.
        // A short pause after closing it lets its hooks let go; otherwise RTSS warns that it cannot hook yet.
        if (DesktopCloser.Close(DesktopCloser.Rtss) > 0) Thread.Sleep(2000);

        var ours = Process.GetProcessesByName("RTSS").FirstOrDefault(IsOurs);
        if (ours is not null) { _process = ours; StartTrayHider(ours); ResetGlobalProfile(); return true; }

        try { if (!EnsureCopy()) return false; }
        catch (Exception ex)
        {
            Status = "RTSS could not be prepared (see log.txt)";
            Log.Error("[fps-limit] RTSS copy could not be made", ex);
            return false;
        }
        try
        {
            // RTSS's system-wide entries (registry, Vulkan layer, autostart) are saved and put back afterwards.
            RemoveGameProfiles(); // a game profile would hide the global limit from that game
            _globalLimit = null;
            RtssIsolation.SaveAndPrepare(_copyDir);
            _process = Process.Start(new ProcessStartInfo(Path.Combine(_copyDir, "RTSS.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = _copyDir,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            Log.Info("[fps-limit] RTSS copy started");
            StartTrayHider(_process!);
            var started = _process!;
            ThreadPool.QueueUserWorkItem(_ => DialogDismisser.Watch(started, TimeSpan.FromSeconds(30)));
            ResetGlobalProfile();
            return true;
        }
        catch (Exception ex)
        {
            Status = "RTSS could not start";
            Log.Error("RTSS copy could not start", ex);
            return false;
        }
    }

    private void StopCopy()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.CloseMainWindow();
                if (!_process.WaitForExit(2000)) _process.Kill();
                _process.WaitForExit(2000);
            }
        }
        catch { }
        _process = null;
        // Sidebar's RTSS has ended: the desktop RTSS gets its entries back.
        try { RtssIsolation.Restore(); } catch (Exception ex) { Log.Error("[fps-limit] restore failed", ex); }
    }

    /// <summary>Removes per-game profiles of Sidebar's RTSS (earlier versions made them); only Global stays.</summary>
    private void RemoveGameProfiles()
    {
        try
        {
            var dir = Path.Combine(_copyDir, "Profiles");
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*.cfg"))
            {
                if (Path.GetFileName(file).Equals("Global", StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(file); } catch (Exception ex) { Log.Error($"[fps-limit] {Path.GetFileName(file)} could not be removed", ex); }
            }
        }
        catch (Exception ex) { Log.Error("[fps-limit] game profiles could not be removed", ex); }
    }

    private static void StartTrayHider(Process process) =>
        new Thread(() => TrayHider.HideIconsOf(process, TimeSpan.FromSeconds(30))) { IsBackground = true, Name = "RTSS tray" }.Start();

    private bool IsOurs(Process p)
    {
        try
        {
            var path = Native.GetProcessPath((uint)p.Id);
            return path is not null && path.StartsWith(_copyDir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Sidebar's RTSS only limits frames: its own on-screen display stays off (the overlay engine shows the numbers).
    /// Application detection must be on: the copy's global profile comes from RTSS's template, and with detection
    /// "None" RTSS loads its hooks into every game but only hooks the graphics of games with their own profile, which
    /// Sidebar does not make (the limit lives in the global profile so it changes live). Then no limit ever reached a
    /// game that had no profile. "Low" is RTSS's own default.
    /// </summary>
    private void ResetGlobalProfile()
    {
        try
        {
            _hooks ??= new Hooks(Path.Combine(_copyDir, "RTSSHooks64.dll"));
            var detection = _hooks.GetGlobal("AppDetectionLevel");
            var osd = _hooks.GetGlobal("EnableOSD");
            var limit = _hooks.GetGlobal("FramerateLimit");
            Log.Info($"[fps-limit] RTSS global profile: detection level {detection?.ToString() ?? "?"}, OSD {osd?.ToString() ?? "?"}, limit {limit?.ToString() ?? "?"}");
            _hooks.SetGlobal("EnableOSD", 0);
            if (detection is null or < 1)
            {
                _hooks.SetGlobal("AppDetectionLevel", 1);
                Log.Info("[fps-limit] RTSS application detection turned on (Low): games without their own profile are hooked");
            }
        }
        catch (Exception ex) { Log.Error("RTSS global profile could not be set", ex); }
    }

    public void Dispose()
    {
        StopCopy();
    }

    /// <summary>At Sidebar's start: puts the desktop RTSS's entries back if Sidebar's RTSS did not end cleanly last time.</summary>
    public static void RecoverAtStart(string copyDir)
    {
        if (!RtssIsolation.Saved) return;
        var copyRunning = Process.GetProcessesByName("RTSS").Any(p =>
        {
            try { return (Native.GetProcessPath((uint)p.Id) ?? "").StartsWith(copyDir, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        });
        if (!copyRunning) RtssIsolation.Restore();
    }

    /// <summary>The profile interface RTSS exports from RTSSHooks64.dll (the same one rtss-cli and other tools use).</summary>
    private sealed class Hooks
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ProfileFn([MarshalAs(UnmanagedType.LPStr)] string profile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate bool PropertyFn([MarshalAs(UnmanagedType.LPStr)] string name, ref int data, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UpdateFn();

        private readonly ProfileFn _load, _save;
        private readonly PropertyFn _set, _get;
        private readonly UpdateFn _update;

        public Hooks(string dllPath)
        {
            var lib = NativeLibrary.Load(dllPath);
            _load = Marshal.GetDelegateForFunctionPointer<ProfileFn>(NativeLibrary.GetExport(lib, "LoadProfile"));
            _save = Marshal.GetDelegateForFunctionPointer<ProfileFn>(NativeLibrary.GetExport(lib, "SaveProfile"));
            _set = Marshal.GetDelegateForFunctionPointer<PropertyFn>(NativeLibrary.GetExport(lib, "SetProfileProperty"));
            _get = Marshal.GetDelegateForFunctionPointer<PropertyFn>(NativeLibrary.GetExport(lib, "GetProfileProperty"));
            _update = Marshal.GetDelegateForFunctionPointer<UpdateFn>(NativeLibrary.GetExport(lib, "UpdateProfiles"));
        }

        public void SetFramerateLimit(string exe, int limit) => Set(exe, "FramerateLimit", limit);
        public void SetGlobal(string property, int value) => Set("", property, value);

        /// <summary>A value of the global profile, or null if RTSS does not know the property.</summary>
        public int? GetGlobal(string property)
        {
            _load("");
            var value = 0;
            return _get(property, ref value, sizeof(int)) ? value : null;
        }

        private void Set(string profile, string property, int value)
        {
            // Loading a missing app profile loads the global one; saving it under the app's name creates the app profile.
            _load(profile);
            if (!_set(property, ref value, sizeof(int))) throw new InvalidOperationException($"RTSS refused {property}");
            _save(profile);
            _update();
        }
    }
}

/// <summary>
/// RTSS has no option to run without a tray icon. After it starts, Sidebar asks the taskbar to drop the icons
/// of RTSS's windows. Best effort: if Windows refuses, the icon stays and the limiter still works.
/// </summary>
internal static class TrayHider
{
    private const uint NIM_DELETE = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA data);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    /// <summary>
    /// Removes the tray icon of Sidebar's RTSS. RTSS uses its main window's handle as the icon's id, so every window
    /// of the process is tried with its own handle (and a few small ids). Runs as long as RTSS does: Explorer asks
    /// programs to add their icons again when it restarts.
    /// </summary>
    public static void HideIconsOf(Process process, TimeSpan within)
    {
        var firstTry = DateTime.UtcNow + within;
        var logged = false;
        while (!process.HasExited)
        {
            var removed = 0;
            var windows = WindowsOf((uint)process.Id);
            foreach (var hwnd in windows)
                foreach (var id in new[] { unchecked((uint)hwnd.ToInt64()), 0u, 1u, 100u, 128u })
                {
                    var nid = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = id, szTip = "", szInfo = "", szInfoTitle = "" };
                    if (Shell_NotifyIcon(NIM_DELETE, ref nid)) removed++;
                }
            if (removed > 0) Log.Info("[fps-limit] RTSS tray icon removed");
            else if (!logged && DateTime.UtcNow > firstTry)
            {
                Log.Info($"[fps-limit] RTSS tray icon not found yet ({windows.Count} windows tried)");
                logged = true;
            }
            Thread.Sleep(removed > 0 || DateTime.UtcNow > firstTry ? 5000 : 500);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? cls, string? title);

    /// <summary>All windows of the process, the message-only ones too (tray icons often belong to one of those).</summary>
    private static List<IntPtr> WindowsOf(uint pid)
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out var p);
            if (p == pid) list.Add(h);
            return true;
        }, IntPtr.Zero);
        var messageOnly = new IntPtr(-3); // HWND_MESSAGE
        var w = IntPtr.Zero;
        while ((w = FindWindowExW(messageOnly, w, null, null)) != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(w, out var p);
            if (p == pid) list.Add(w);
        }
        return list;
    }
}

/// <summary>
/// Sidebar's RTSS runs out of sight, so its message boxes (such as "Direct3D9Ex components cannot be hooked right now")
/// are answered with OK and written to the log instead of popping up over the desktop or a game.
/// </summary>
internal static class DialogDismisser
{
    private const uint WM_COMMAND = 0x0111;
    private const int IDOK = 1;
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    public static void Watch(Process process, TimeSpan within)
    {
        var until = DateTime.UtcNow + within;
        try
        {
            while (DateTime.UtcNow < until && !process.HasExited)
            {
                DismissOnce((uint)process.Id);
                Thread.Sleep(100);
            }
        }
        catch { }
    }

    private static void DismissOnce(uint pid)
    {
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || !IsWindowVisible(hwnd) || Class(hwnd) != "#32770") return true;
            var message = new System.Text.StringBuilder();
            EnumChildWindows(hwnd, (child, _) =>
            {
                if (Class(child) == "Static") message.Append(Text(child)).Append(' ');
                return true;
            }, IntPtr.Zero);
            Log.Info($"[fps-limit] RTSS said: {message.ToString().Trim()} (answered OK)");
            PostMessage(hwnd, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    private static string Class(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(64);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string Text(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
