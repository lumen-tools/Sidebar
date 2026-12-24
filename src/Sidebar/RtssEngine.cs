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
    private string? _wantLayout;   // RTSS overlay layout for the panel's level, size and 1% low
    private bool _wantOsd;         // the RTSS overlay is the overlay and is on
    private IntPtr _noteWindow;    // the game that was running when RTSS restarted for a new layout
    private string? _loadedLayout; // layout written into the Overlay editor's settings before RTSS started
    private bool? _osdOn;          // EnableOSD as last set in the global profile

    public string Name => "fps-limit";
    public bool Active => IsOurRtssRunning();
    public string[] DesktopNames { get; } = [DesktopCloser.Rtss];
    public string Status { get; private set; } = "";

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var limit = !settings.FpsLimitOn || settings.FpsLimit == "off" ? 0 : int.Parse(settings.FpsLimit);
        // RTSS only gets properly into games that start after it: Sidebar's RTSS starts with Sidebar,
        // not when the first game appears.
        // Known before RTSS starts, so it starts with the right overlay layout - also while LT MangoHud is the overlay,
        // so switching to the RTSS overlays later is live.
        // The variant that measures on screen only while it is shown: its measuring runs as long as it is loaded.
        var driverFrames = settings.OverlayDriverFrames && settings.OverlayOn && settings.OverlayEngine == "rtss";
        if (driverFrames && Directory.Exists(_copyDir) && !File.Exists(FrameProvider) && IsOurRtssRunning())
        {
            Log.Once("frame-provider", "[overlay] this RTSS has no PresentMon data provider: driver frames cannot be counted");
            driverFrames = false;
        }
        _wantLayout = RtssOverlays.LayoutFor(settings, ScreenHeight(game), driverFrames);
        _wantOsd = settings.OverlayOn && settings.OverlayEngine == "rtss" && _wantLayout is not null;
        // The note to restart the game goes once that game window is gone (restarted or another game).
        if ((Status.StartsWith("Restart the game to see") || Status.StartsWith("RTSS overlay:") || Status.StartsWith("The new RTSS overlay")) &&
            (game is null || game.Window != _noteWindow || (Status == RestartNote && _wantLayout == _loadedLayout)))
        { Status = ""; StatusChanged?.Invoke(); }
        if (!(settings.OverlayOn && settings.OverlayEngine == "rtss")) _checkedWindow = IntPtr.Zero;
        if (!_startedEarly) { _startedEarly = true; if (InstalledRtssDir() is not null || Directory.Exists(_copyDir)) EnsureRunning(); }
        ApplyOverlay(game, settings);
        if (!driverFrames) EndFrameProvider(wait: false);
        lock (_meterGate)
        {
            _meterGame = _wantOsd && settings.OverlayLiveMeter && !(game is not null && _hiddenApps.Contains(game.Exe, StringComparer.OrdinalIgnoreCase)) ? game : null;
            ShowMeter();
        }
        FollowLossless(settings.OverlayLsFrames && _wantOsd && game is not null);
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
            if (!Status.StartsWith("Restart the game to see") && !Status.StartsWith("RTSS overlay:")) Status = ""; // the overlay's notes stay until the game changes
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
                    // RTSS lists a game only a while after it started (here 10-20 s): asked again every 5 s for 30 s
                    // before the panel says so, and the note goes again if RTSS lists the game later after all.
                    const string note = "RTSS is not in this game yet: restart the game";
                    for (var waited = 5; waited <= 90; waited += 5)
                    {
                        Thread.Sleep(5000);
                        report = HookReport(pid, exe);
                        if (report.Hooked)
                        {
                            Log.Info($"[fps-limit] {exe} ({waited} s later): {report.Text}");
                            // RTSS only got into the game now: the limit set before is put in once more, so the
                            // game takes it (it did only after switching the limit off and on again).
                            try
                            {
                                if (_globalLimit == limit && IsOurRtssRunning())
                                {
                                    _hooks?.SetGlobal("FramerateLimit", limit);
                                    Log.Info($"[fps-limit] {exe}: {limit} fps set again now that RTSS is in the game");
                                }
                            }
                            catch (Exception ex) { Log.Error("[fps-limit] limit could not be set again", ex); }
                            if (Status == note) { Status = ""; StatusChanged?.Invoke(); }
                            return;
                        }
                        if (waited == 30)
                        {
                            Log.Info($"[fps-limit] {exe} ({waited} s later): {report.Text}");
                            if (Status == "") { Status = note; StatusChanged?.Invoke(); }
                        }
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

    /// <summary>Live Meter in the RTSS overlay.</summary>
    public RtssMeter? Meter { get; set; }

    public event Action? StatusChanged;

    // ---------- the RTSS overlays (MangoHud look) ----------

    /// <summary>
    /// Overlay engine "RTSS": Sidebar's RTSS draws one of the MangoHud RTSS overlays through its Overlay editor plugin.
    /// The OSD is switched live in the global profile. Another level, size or 1% low is loaded live,
    /// see LoadLayoutLive; only if that does not work, Sidebar's RTSS restarts with the new layout.
    /// </summary>
    private void ApplyOverlay(GameInfo? game, PanelSettings settings)
    {
        var want = settings.OverlayOn && settings.OverlayEngine == "rtss";
        if (want && _wantLayout is null) Log.Error("[overlay] RTSS overlay file missing in engines\\rtss-overlays");
        if (!IsOurRtssRunning() && !_wantOsd) return;

        // Without the live way another layout needs a restart of Sidebar's RTSS (it reads the layout when it starts).
        // Under a running game that leaves the overlay in the wrong place (a bar in the middle of the picture), so it
        // waits until the game has ended - or happens at once for a game that has only just started. Meanwhile the game
        // keeps the overlay it has and the panel says to restart the game.
        if (_wantLayout is not null && _wantLayout != _loadedLayout && IsOurRtssRunning() && LoadLayoutLive(_wantLayout))
        {
            if (Status == RestartNote) { Status = ""; StatusChanged?.Invoke(); }
        }
        else if (_wantLayout is not null && _wantLayout != _loadedLayout && IsOurRtssRunning())
        {
            if (game is null || JustStarted(game))
            {
                Log.Info($"[overlay] RTSS restarts with the layout {Path.GetFileName(_wantLayout)}");
                StopCopy();
            }
            else if (_wantOsd && !Status.StartsWith(RestartNote))
            {
                Log.Info($"[overlay] new layout {Path.GetFileName(_wantLayout)} waits until {game.Exe} has ended");
                Status = RestartNote;
                _noteWindow = game.Window;
                StatusChanged?.Invoke();
            }
        }
        if (!EnsureRunning()) return;
        SetOsd(OsdInGame);
        if (_wantOsd && game is not null && game.Window != _checkedWindow)
        {
            _checkedWindow = game.Window;
            var g = game;
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(6000); CheckOverlay(g); });
        }
    }

    private IntPtr _checkedWindow;

    /// <summary>
    /// Is the RTSS overlay really there? Checked a few seconds after it was turned on in a game: whether RTSS loaded its
    /// Overlay editor plugin, whether that plugin puts text into RTSS's OSD, and whether RTSS is in the game. The result
    /// goes into the log and, if something is missing, into the panel.
    /// </summary>
    private void CheckOverlay(GameInfo game)
    {
        try
        {
            var rtssPid = _process is { HasExited: false } p ? (uint)p.Id : 0u;
            var plugin = rtssPid != 0 && ModuleLoaded(rtssPid, "OverlayEditor.dll");
            var (slot, textLength) = OverlaySlot();
            Native.GetWindowThreadProcessId(game.Window, out var gamePid);
            var hook = HookReport(gamePid, game.Exe);
            // RTSS lists a game only some seconds after the OSD is on: asked again for up to 20 s before saying so.
            for (var i = 0; i < 4 && !hook.Hooked; i++)
            {
                Thread.Sleep(5000);
                hook = HookReport(gamePid, game.Exe);
            }
            var editorDll = File.Exists(Path.Combine(_copyDir, "Plugins", "Client", "OverlayEditor.dll"));
            var pluginEntry = Ini.Read(Path.Combine(_copyDir, "Profiles", "Config"), "Plugins", "OverlayEditor.dll");
            var layout = Ini.Read(Path.Combine(_copyDir, "Plugins", "Client", "OverlayEditor.cfg"), "Settings", "Layout");
            // The OSD must really be on in RTSS's global profile; if RTSS put it back to off, it is switched on again.
            int? osd = null;
            try { osd = _hooks?.GetGlobal("EnableOSD"); } catch { }
            if (OsdInGame && osd == 0)
            {
                _osdOn = null;
                SetOsd(true);
                Log.Info("[overlay] RTSS had the OSD off again in its global profile; switched on again");
            }
            Log.Info($"[overlay] RTSS overlay check in {game.Exe}: plugin file {(editorDll ? "there" : "MISSING")}, " +
                     $"[Plugins] OverlayEditor.dll={pluginEntry ?? "(none)"}, plugin {(plugin ? "loaded" : "NOT loaded")} in RTSS, " +
                     $"OSD slot {(slot ? $"with {textLength} characters" : "MISSING")}, layout {layout ?? "(none)"} " +
                     $"({(layout is not null && File.Exists(layout) ? "found" : "NOT found")}), EnableOSD {osd?.ToString() ?? "?"}; game: {hook.Text}");
            var problem = !editorDll ? "Overlay editor plugin missing in Sidebar's RTSS"
                : !plugin ? "RTSS did not load its Overlay editor plugin"
                // an empty text slot is only logged: the Overlay editor may draw without its text there
                : !hook.Hooked ? "RTSS is not in this game: restart the game"
                : null;
            if (problem is not null && Status == "")
            {
                Status = "RTSS overlay: " + problem;
                _noteWindow = game.Window;
                StatusChanged?.Invoke();
            }
        }
        catch (Exception ex) { Log.Error("[overlay] RTSS overlay check failed", ex); }
    }

    /// <summary>The Overlay editor's OSD slot in RTSS's shared memory (owner "RTSSOverlayEditor") and its text length.</summary>
    private static (bool Found, int TextLength) OverlaySlot()
    {
        try
        {
            using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", System.IO.MemoryMappedFiles.MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
            if (view.ReadUInt32(0) != 0x52545353) return (false, 0);
            var entrySize = view.ReadUInt32(20);
            var arrOffset = view.ReadUInt32(24);
            var arrSize = view.ReadUInt32(28);
            for (uint i = 0; i < arrSize; i++)
            {
                long at = arrOffset + i * (long)entrySize;
                if (ReadText(view, at + 256, 256) != "RTSSOverlayEditor") continue;
                // szOSD, szOSDEx and (newer RTSS) szOSDEx2 after the 256 KB buffer: the Overlay editor writes to the last.
                var text = ReadText(view, at, 256).Length + (entrySize > 512 ? ReadText(view, at + 512, 4096).Length : 0)
                           + (entrySize >= 512 + 4096 + 262144 + 32768 ? ReadText(view, at + 512 + 4096 + 262144, 32768).Length : 0);
                return (true, text);
            }
        }
        catch { }
        return (false, 0);
    }

    private static string ReadText(System.IO.MemoryMappedFiles.MemoryMappedViewAccessor view, long at, int max)
    {
        var bytes = new byte[max];
        view.ReadArray(at, bytes, 0, max);
        var end = Array.IndexOf(bytes, (byte)0);
        return System.Text.Encoding.Latin1.GetString(bytes, 0, end < 0 ? max : end);
    }

    private static bool ModuleLoaded(uint pid, string file)
    {
        var h = OpenProcess(0x0400 | 0x0010, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            var modules = new IntPtr[2048];
            if (!EnumProcessModulesEx(h, modules, modules.Length * IntPtr.Size, out var needed, 0x03)) return false;
            var name = new System.Text.StringBuilder(1024);
            for (var i = 0; i < Math.Min(modules.Length, needed / IntPtr.Size); i++)
            {
                name.Clear();
                if (GetModuleFileNameExW(h, modules[i], name, name.Capacity) != 0 && Path.GetFileName(name.ToString()).Equals(file, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        finally { CloseHandle(h); }
        return false;
    }

    // ---------- generated frames (Lossless Scaling) ----------
    // RTSS counts a program's own frames: in the game that is what the game draws, without the frames Lossless Scaling
    // adds. Those are drawn by Lossless Scaling itself. With "Show generated frames" the overlay moves there while it
    // scales: on in Lossless Scaling (its own RTSS profile), off in the game (the global profile, which games follow
    // live), as its overlay would be in the picture a second time.

    private const string LosslessExe = "LosslessScaling.exe";
    private volatile bool _inLossless;    // the overlay is in Lossless Scaling's picture now
    private bool? _losslessProfile;       // Lossless Scaling's profile as last written (overlay on or off there)
    private volatile bool _followLossless;
    private Thread? _losslessThread;
    private readonly object _meterGate = new();
    private GameInfo? _meterGame;         // where Live Meter belongs (null: off)
    private IntPtr _losslessWindow;
    private bool OsdInGame => _wantOsd && !_inLossless;

    private void ShowMeter()
    {
        var where = _meterGame;
        if (where is not null && _inLossless && _losslessWindow != IntPtr.Zero)
            where = new GameInfo(LosslessExe, "Lossless Scaling", LosslessExe, _losslessWindow);
        Meter?.Show(where, _loadedLayout ?? _wantLayout);
    }

    private void FollowLossless(bool on)
    {
        // Lossless Scaling takes its profile when it starts, so it is written before.
        if (IsOurRtssRunning() && _losslessProfile != on && (on || _losslessProfile is not null)) WriteLosslessProfile(on);
        _followLossless = on;
        if (on && _losslessThread is null)
        {
            _losslessThread = new Thread(WatchLossless) { IsBackground = true, Name = "Sidebar.RtssLossless" };
            _losslessThread.Start();
        }
    }

    private void WriteLosslessProfile(bool on)
    {
        _losslessProfile = on;
        try
        {
            _hooks ??= new Hooks(Path.Combine(_copyDir, "RTSSHooks64.dll"));
            // Never the game's limit there: it would hold the generated frames too.
            _hooks.SetApp(LosslessExe, "FramerateLimit", 0);
            _hooks.SetApp(LosslessExe, "EnableOSD", on ? 1 : 0);
            // Low detection may pass over a program with a window like Lossless Scaling's.
            if (on) try { _hooks.SetApp(LosslessExe, "AppDetectionLevel", 3); } catch (InvalidOperationException) { }
            var file = Path.Combine(_copyDir, "Profiles", LosslessExe + ".cfg");
            if (on && File.Exists(file)) { Ini.Write(file, "Hooking", "EnableHooking", "1"); _hooks.Update(); }
            Log.Info($"[overlay] RTSS profile for Lossless Scaling: overlay {(on ? "on" : "off")}, no limit, detection level {_hooks.GetApp(LosslessExe, "AppDetectionLevel")?.ToString() ?? "?"}");
        }
        catch (Exception ex) { Log.Error("[overlay] RTSS profile for Lossless Scaling could not be written", ex); }
    }

    private void WatchLossless()
    {
        var reported = IntPtr.Zero; // the picture window RTSS was not in
        DateTime? since = null;
        while (!_disposed)
        {
            Thread.Sleep(_followLossless || _inLossless ? 400 : 1000);
            try
            {
                var window = _followLossless && IsOurRtssRunning() ? LsController.PictureWindow() : IntPtr.Zero;
                if (window == IntPtr.Zero)
                {
                    since = null;
                    if (_inLossless) MoveOverlay(IntPtr.Zero);
                    continue;
                }
                since ??= DateTime.UtcNow;
                if (_inLossless && window == _losslessWindow) continue;
                var pid = Native.PidOf(window);
                // In RTSS's list is not enough (its hidden settings window could be meant): it has to count frames now.
                var frames = CountedFrames(pid);
                var (hooked, text) = HookReport(pid, LosslessExe);
                text += $", {frames} fps";
                if (hooked && frames >= 10)
                {
                    Log.Info($"[overlay] Lossless Scaling: {text}");
                    MoveOverlay(window);
                }
                else if (reported != window && DateTime.UtcNow - since > TimeSpan.FromSeconds(6))
                {
                    reported = window;
                    Log.Info($"[overlay] RTSS counts no frames in Lossless Scaling, the overlay stays in the game: {text}");
                }
            }
            catch (Exception ex) { Log.Once("rtss-lossless", "[overlay] Lossless Scaling could not be followed: " + ex.Message); }
        }
    }

    /// <summary>The frames per second RTSS counts in a process at this moment (0: none, or RTSS is not in it).</summary>
    private static int CountedFrames(uint pid)
    {
        try
        {
            using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", System.IO.MemoryMappedFiles.MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
            if (view.ReadUInt32(0) != 0x52545353) return 0;
            long size = view.ReadUInt32(8), offset = view.ReadUInt32(12), count = view.ReadUInt32(16);
            for (long i = 0; i < count; i++)
            {
                var at = offset + i * size;
                if (view.ReadUInt32(at) != pid) continue;
                // After pid, name (260) and flags: the start and end of the last period (GetTickCount), its frames.
                uint start = view.ReadUInt32(at + 268), end = view.ReadUInt32(at + 272), frames = view.ReadUInt32(at + 276);
                if (end == start || unchecked((uint)Environment.TickCount - end) > 3000) return 0;
                return (int)Math.Min(9999, frames * 1000L / unchecked(end - start));
            }
        }
        catch (FileNotFoundException) { }
        return 0;
    }

    private void MoveOverlay(IntPtr window)
    {
        _losslessWindow = window;
        _inLossless = window != IntPtr.Zero;
        SetOsd(OsdInGame);
        lock (_meterGate) ShowMeter();
    }

    // ---------- frames shown on screen (NVIDIA Smooth Motion, AMD AFMF) ----------
    // The graphics driver adds its frames after the game handed over its own, so RTSS does not count them. RTSS comes
    // with a second way: its Overlay editor starts PresentMonDataProvider.exe, which reads from Windows (PresentMon)
    // when frames were shown. The overlays with "(Driver frames)" in their name take FPS and frame times from there.

    private string FrameProvider => Path.Combine(_copyDir, "Plugins", "Client", "PresentMonDataProvider", "PresentMonDataProvider.exe");
    private int _endingProvider;

    /// <summary>
    /// Ends the measuring when no overlay needs it. It is asked to quit, never killed: killed, its trace session would
    /// stay in Windows without a reader and disturb other frame counters (see HwInfoTrace).
    /// </summary>
    private void EndFrameProvider(bool wait)
    {
        if (!File.Exists(FrameProvider) || Interlocked.Exchange(ref _endingProvider, 1) == 1) return;
        void End()
        {
            try
            {
                // The Overlay editor starts it again if the old layout is updated once more.
                for (var i = 0; i < 40; i++)
                {
                    if (!wait && _loadedLayout?.Contains("(Driver frames)") == true) return; // switched on again
                    var window = FindWindowExW(IntPtr.Zero, IntPtr.Zero, null, "PresentMonDataProviderConnectWnd");
                    if (window == IntPtr.Zero) { if (i == 0) return; break; }
                    var pid = Native.PidOf(window);
                    if (Native.GetProcessPath(pid)?.StartsWith(_copyDir, StringComparison.OrdinalIgnoreCase) != true) return; // not ours
                    PostMessageW(window, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(250);
                }
                for (var i = 0; i < 24 && Process.GetProcessesByName("PresentMonDataProvider").Length > 0; i++) Thread.Sleep(250);
                HwInfoTrace.EndOrphan("PresentMonDataProvider", "PresentMon");
                Log.Info("[overlay] measuring of the frames on screen ended");
            }
            catch (Exception ex) { Log.Error("[overlay] PresentMon data provider could not be ended", ex); }
            finally { Volatile.Write(ref _endingProvider, 0); }
        }
        if (wait) End(); else ThreadPool.QueueUserWorkItem(_ => End());
    }

    /// <summary>Its settings: PresentMon as a program (no service needed). Sidebar's copy takes no .cfg file along.</summary>
    private void WriteFrameProviderSettings()
    {
        try
        {
            var dir = Path.GetDirectoryName(FrameProvider)!;
            if (!File.Exists(FrameProvider)) return;
            // The newest PresentMon RTSS comes with; the "-DLSS4" one tells generated frames apart.
            var console = Directory.GetFiles(dir, "PresentMon-*.exe").Select(f => Path.GetFileName(f)!)
                .OrderByDescending(n => Version.TryParse(n.Split('-')[1], out var v) ? v : new Version(0, 0))
                .ThenByDescending(n => n.Contains("DLSS4", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
            if (console is null) { Log.Info("[overlay] RTSS's PresentMon is missing: driver frames cannot be counted"); return; }
            var cfg = Path.ChangeExtension(FrameProvider, ".cfg");
            Ini.Write(cfg, "Settings", "ConsoleMode", "2");
            Ini.Write(cfg, "Settings", "ConsolePath", console);
            Ini.Write(cfg, "Settings", "ConsoleCmd", "");
            Ini.Write(cfg, "Settings", "SleepPeriod", "100");
            Ini.Write(cfg, "Settings", "BurstDelay", "2500");
        }
        catch (Exception ex) { Log.Error("[overlay] PresentMon data provider's settings could not be written", ex); }
    }

    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private const string LayoutPlugin = "SidebarLayout.dll";

    /// <summary>
    /// Another layout in the running RTSS, also under a running game: Sidebar's small RTSS plugin (engines/rtss-layout)
    /// passes the file on to RTSS's Overlay editor, which has a "Load" message for it. False if the plugin does not
    /// answer (an RTSS that was started without it, or an Overlay editor without that message).
    /// </summary>
    private bool LoadLayoutLive(string layout)
    {
        try
        {
            var window = IntPtr.Zero;
            while ((window = FindWindowExW(new IntPtr(-3) /* HWND_MESSAGE */, window, "SidebarLayoutWnd", null)) != IntPtr.Zero)
                if (_process is { HasExited: false } && Native.PidOf(window) == (uint)_process.Id) break;
            if (window == IntPtr.Zero) { LogLive("its plugin is not there"); return false; }

            var text = Marshal.StringToHGlobalUni(layout);
            try
            {
                var data = new COPYDATASTRUCT { dwData = new IntPtr(0x53424C31), cbData = layout.Length * 2, lpData = text };
                if (SendMessageTimeoutW(window, 0x004A /* WM_COPYDATA */, IntPtr.Zero, ref data, 0x0002 /* SMTO_ABORTIFHUNG */, 1500, out var answer) == IntPtr.Zero)
                { LogLive("RTSS does not answer"); return false; }
                if (answer != new IntPtr(1)) { LogLive($"answer {answer}"); return false; }
            }
            finally { Marshal.FreeHGlobal(text); }
            _loadedLayout = layout;
            // For RTSS's next start as well.
            Ini.Write(Path.Combine(_copyDir, "Plugins", "Client", "OverlayEditor.cfg"), "Settings", "Layout", layout);
            Log.Info($"[overlay] layout {Path.GetFileName(layout)} loaded while RTSS runs");
            return true;
        }
        catch (Exception ex) { Log.Error("[overlay] layout could not be loaded while RTSS runs", ex); return false; }
    }

    private string? _liveProblem;
    private void LogLive(string problem)
    {
        if (_liveProblem == problem) return; // asked again with every change in the panel
        _liveProblem = problem;
        Log.Info($"[overlay] no layout change while RTSS runs: {problem}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);

    private const string RestartNote = "Restart the game to see the new RTSS overlay";

    /// <summary>The game's process started less than 10 seconds ago (before it draws, RTSS can still be swapped).</summary>
    private static bool JustStarted(GameInfo game)
    {
        try
        {
            Native.GetWindowThreadProcessId(game.Window, out var pid);
            using var p = Process.GetProcessById((int)pid);
            return DateTime.Now - p.StartTime < TimeSpan.FromSeconds(10);
        }
        catch { return false; }
    }

    private void SetOsd(bool on)
    {
        if (_osdOn == on) return;
        try
        {
            _hooks ??= new Hooks(Path.Combine(_copyDir, "RTSSHooks64.dll"));
            _hooks.SetGlobal("EnableOSD", on ? 1 : 0);
            _osdOn = on;
            Log.Info($"[overlay] RTSS overlay {(on ? "on: " + Path.GetFileName(_loadedLayout) : _inLossless ? "off in the game, on in Lossless Scaling" : "off")}");
        }
        catch (Exception ex) { Log.Error("[overlay] RTSS OSD could not be switched", ex); }
    }

    /// <summary>The height of the game's screen (or the primary screen), for the overlay's size.</summary>
    private static int ScreenHeight(GameInfo? game)
    {
        var monitor = Native.MonitorOf(game?.Window ?? Native.GetDesktopWindow());
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        return Native.GetMonitorInfo(monitor, ref info) ? info.rcMonitor.Bottom - info.rcMonitor.Top : 0;
    }

    /// <summary>
    /// Written while Sidebar's RTSS is not running (RTSS reads these files when it starts and writes its Config when it
    /// ends). The settings of the MangoHud RTSS overlays' README: benchmark mode on (needed for the 1% low), percentile
    /// buffer "ring", percentile calculation "linear", frame time measured at frame presentation; the Overlay editor
    /// plugin on, with the layout the panel asks for. Only Sidebar's copy is changed, never the desktop RTSS.
    /// </summary>
    private void PrepareOverlayConfig()
    {
        try
        {
            var profiles = Path.Combine(_copyDir, "Profiles");
            Directory.CreateDirectory(profiles);
            var config = Path.Combine(profiles, "Config");
            var global = Path.Combine(profiles, "Global");

            // Benchmark mode is bit 0x100 of [Shared] Flags (RTSS's template has 00000001).
            var flagsText = Ini.Read(config, "Shared", "Flags") ?? Ini.Read(Path.Combine(_copyDir, "ProfileTemplates", "Config"), "Shared", "Flags") ?? "00000001";
            var flags = uint.TryParse(flagsText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var f) ? f : 1u;
            Ini.Write(config, "Shared", "Flags", (flags | 0x100).ToString("X8"));
            Ini.Write(config, "Plugins", "OverlayEditor.dll", "1");
            AddLayoutPlugin(config);

            Ini.Write(global, "Statistics", "PercentileBuffer", "1"); // ring
            Ini.Write(global, "Statistics", "PercentileCalc", "1");   // linear
            Ini.Write(global, "Statistics", "FrametimeCalc", "1");    // frame presentation
            // Everything else stays RTSS's default, except as on SteamOS: the limiter in front edge sync mode and no
            // passive waiting.
            Ini.Write(global, "Framerate", "SyncLimiter", "1");       // front edge sync
            Ini.Write(global, "Framerate", "PassiveWait", "0");       // passive waiting off

            if (_wantLayout is not null)
            {
                var editor = Path.Combine(_copyDir, "Plugins", "Client", "OverlayEditor.cfg");
                Directory.CreateDirectory(Path.GetDirectoryName(editor)!);
                WriteEditorSettings();
                WriteFrameProviderSettings();
                Ini.Write(editor, "Settings", "Layout", _wantLayout);
                _loadedLayout = _wantLayout;
            }
        }
        catch (Exception ex) { Log.Error("[overlay] RTSS settings for the overlays could not be written", ex); }
    }

    /// <summary>Sidebar's plugin for changing the layout live, into Sidebar's copy of RTSS only.</summary>
    private void AddLayoutPlugin(string config)
    {
        _liveProblem = null;
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "engines", "rtss-layout", LayoutPlugin);
            if (!File.Exists(source)) return;
            var target = Path.Combine(_copyDir, "Plugins", "Client", LayoutPlugin);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
            Ini.Write(config, "Plugins", LayoutPlugin, "1");
        }
        catch (Exception ex) { Log.Error("[overlay] the layout plugin could not be put into RTSS", ex); }
    }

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
        // "separate-2": copies made before Sidebar 1.0.9 had no Overlay editor plugin; they are completed (profiles stay).
        // "separate-3": the Overlay editor's driver (RTCoreMini) comes along too: without it the overlay has no CPU power.
        // "separate-4": no settings file (.cfg) of the desktop RTSS at all; copies before took them along once.
        // "separate-5": with the PresentMon data provider (frames shown on screen).
        var sourceVersion = (FileVersionInfo.GetVersionInfo(Path.Combine(source, "RTSS.exe")).FileVersion ?? "") + "|separate-5";
        var stamp = Path.Combine(_copyDir, "sidebar-source-version.txt");
        if (File.Exists(copyExe) && File.Exists(stamp) && File.ReadAllText(stamp) == sourceVersion) return true;

        Log.Info($"[fps-limit] copying RTSS {sourceVersion} from {source}");
        var stampText = File.Exists(stamp) ? File.ReadAllText(stamp) : "";
        if (!stampText.EndsWith("|separate-4") && !stampText.EndsWith("|separate-5") && Directory.Exists(_copyDir))
        {
            // Settings files an earlier copy took from the desktop RTSS: gone, Sidebar's RTSS starts from RTSS's defaults.
            foreach (var cfg in Directory.EnumerateFiles(_copyDir, "*.cfg", SearchOption.AllDirectories))
                try { File.Delete(cfg); } catch (Exception ex) { Log.Error($"[fps-limit] {cfg} could not be removed", ex); }
        }
        if (!stampText.EndsWith("|separate-1") && !stampText.EndsWith("|separate-2") && !stampText.EndsWith("|separate-3") && !stampText.EndsWith("|separate-4") && !stampText.EndsWith("|separate-5"))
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
            if (rel.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)) continue; // settings files: none of the desktop RTSS's
            // RTSS's plugins (hardware monitoring, some with kernel drivers) are not needed, except the Overlay editor,
            // which draws the RTSS overlays (MangoHud look).
            if (rel.StartsWith("Plugins" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !IsOverlayEditor(rel)) continue;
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
                    if (!IsOverlayEditor(Path.GetRelativePath(_copyDir, f))) try { File.Delete(f); } catch { }
        }
        catch { }
        // Global profile from RTSS's template, as RTSS itself does on first save.
        var global = Path.Combine(_copyDir, "Profiles", "Global");
        var template = Path.Combine(_copyDir, "ProfileTemplates", "Global");
        Directory.CreateDirectory(Path.Combine(_copyDir, "Profiles"));
        if (!File.Exists(global) && File.Exists(template)) File.Copy(template, global);
        WriteEditorSettings();
        File.WriteAllText(stamp, sourceVersion);
        return true;
    }

    /// <summary>
    /// The Overlay editor's own settings, set by Sidebar (nothing from the desktop RTSS): its driver on, so the overlays
    /// can show CPU power; no SMART polling. The layout is written when an overlay is chosen.
    /// </summary>
    private void WriteEditorSettings()
    {
        var editor = Path.Combine(_copyDir, "Plugins", "Client", "OverlayEditor.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(editor)!);
        Ini.Write(editor, "Settings", "Driver", "1");
        Ini.Write(editor, "Settings", "SMART", "0");
    }

    /// <summary>The Overlay editor plugin (Plugins\Client\OverlayEditor.*), the only plugin Sidebar's RTSS keeps.</summary>
    /// <summary>
    /// The Overlay editor plugin (Plugins\Client\OverlayEditor.*) and the driver its hardware readings use
    /// (RTCoreMini: CPU power and temperatures come from the processor's registers): the only plugin files kept.
    /// </summary>
    private static bool IsOverlayEditor(string rel) =>
        rel.StartsWith(Path.Combine("Plugins", "Client", "OverlayEditor"), StringComparison.OrdinalIgnoreCase) ||
        rel.StartsWith(Path.Combine("Plugins", "Client", "RTCore"), StringComparison.OrdinalIgnoreCase) ||
        rel.StartsWith(Path.Combine("Plugins", "Client", "PresentMonDataProvider"), StringComparison.OrdinalIgnoreCase); // frames shown on screen

    // ---------- the process ----------

    private bool IsOurRtssRunning() => _process is { HasExited: false };

    private bool EnsureRunning()
    {
        if (IsOurRtssRunning()) return true;

        // Never two RTSS side by side: the desktop RTSS is closed while Sidebar's copy works.
        // A short pause after closing it lets its hooks let go; otherwise RTSS warns that it cannot hook yet.
        if (DesktopCloser.Close(DesktopCloser.Rtss) > 0) Thread.Sleep(2000);

        var ours = Process.GetProcessesByName("RTSS").FirstOrDefault(IsOurs);
        if (ours is not null) { _process = ours; _loadedLayout = Ini.Read(Path.Combine(_copyDir, "Plugins", "Client", "OverlayEditor.cfg"), "Settings", "Layout"); StartTrayHider(ours); ResetGlobalProfile(); return true; }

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
            EndCopyHelpers(); // left over from a session that did not end cleanly
            RemoveGameProfiles(); // a game profile would hide the global limit from that game (and removes the
                                  // profiles for Sidebar's own processes that 1.2.24 and 1.2.25 wrote: RTSS ended with them)
            _globalLimit = null;
            _osdOn = null;
            _inLossless = false;
            _losslessProfile = null;
            PrepareOverlayConfig();
            // The OSD switch goes into the global profile before RTSS starts: RTSS keeps the profile it read at its
            // start and writes it back later, so a switch made while it was still starting got lost (overlay
            // switched on, but RTSS and the game kept "OSD 0").
            try
            {
                var global = Path.Combine(_copyDir, "Profiles", "Global");
                if (File.Exists(global)) Ini.Write(global, "OSD", "EnableOSD", _wantOsd ? "1" : "0");
            }
            catch (Exception ex) { Log.Error("[overlay] RTSS global profile could not be prepared", ex); }
            KeepOutOfOwnProcesses();
            RtssIsolation.SaveAndPrepare(_copyDir);
            _process = Process.Start(new ProcessStartInfo(Path.Combine(_copyDir, "RTSS.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = _copyDir,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            ChildProcesses.Add(_process, "RTSS");
            Log.Info("[fps-limit] RTSS copy started");
            StartTrayHider(_process!);
            var started = _process!;
            ThreadPool.QueueUserWorkItem(_ => DialogDismisser.Watch(started, TimeSpan.FromSeconds(30)));
            ResetGlobalProfile();
            ReassertOsdLater(started);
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
        EndFrameProvider(wait: true);
        // RTSS's helpers from Sidebar's copy end with it. RTSSHooksLoader keeps loading the copy's hooks into every
        // program that starts; left running, the desktop RTSS could no longer get into any game (no overlay at all,
        // even after Sidebar was uninstalled).
        EndCopyHelpers();
        // Sidebar's RTSS has ended: the desktop RTSS gets its entries back.
        try { RtssIsolation.Restore(); } catch (Exception ex) { Log.Error("[fps-limit] restore failed", ex); }
    }

    /// <summary>Ends RTSS's helper processes (hooks loaders, encoder server) that run from Sidebar's copy.</summary>
    private void EndCopyHelpers()
    {
        foreach (var name in new[] { "RTSSHooksLoader64", "RTSSHooksLoader", "EncoderServer64", "EncoderServer" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                {
                    try
                    {
                        if (!IsOurs(p)) continue;
                        p.Kill();
                        p.WaitForExit(2000);
                        Log.Info($"[fps-limit] {name} of Sidebar's RTSS ended");
                    }
                    catch (Exception ex) { Log.Error($"[fps-limit] {name} of Sidebar's RTSS could not be ended", ex); }
                }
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
    /// Sidebar's RTSS limits frames; its on-screen display is on only for the RTSS overlays (otherwise LT MangoHud draws).
    /// Application detection must not be off ("None"): then RTSS only hooks games with a profile of their own, and
    /// Sidebar keeps the limit in the global profile so it changes live. "Low" is RTSS's own default. The values found
    /// are logged, to tell apart a game RTSS missed at its start from a profile that keeps RTSS out.
    /// </summary>
    /// <summary>
    /// RTSS reads and writes back its global profile while it starts, so an overlay switched on in the first moments
    /// could end up off again (the 1.3.4 log: "EnableOSD 0" when the game came, no overlay). A few seconds after the
    /// start the switch is checked again and set as wanted.
    /// </summary>
    private void ReassertOsdLater(Process started) => ThreadPool.QueueUserWorkItem(_ =>
    {
        foreach (var wait in new[] { 3000, 5000, 10000 })
        {
            Thread.Sleep(wait);
            try
            {
                if (!ReferenceEquals(_process, started) || started.HasExited) return;
                FreeOwnWindows();
                var osd = _hooks?.GetGlobal("EnableOSD");
                if (osd is null || osd == (OsdInGame ? 1 : 0)) continue;
                _osdOn = null;
                SetOsd(OsdInGame);
                Log.Info($"[overlay] RTSS had the OSD {(osd == 1 ? "on" : "off")} after its start; set {(OsdInGame ? "on" : "off")} again");
            }
            catch (Exception ex) { Log.Error("[overlay] RTSS OSD could not be checked after the start", ex); }
        }
    });

    /// <summary>
    /// The FPS limit lives in RTSS's global profile, and RTSS is in Sidebar's frame generation window too: it held the
    /// generated frames at the game's limit (60 limit: 60 shown instead of 120, and the engine, waiting, missed frames
    /// from the game - its counter jumped between 49 and 58 while RTSS showed 60). Sidebar's own programs get a
    /// profile of their own with no limit and no OSD, set through RTSS's own functions (RTSS writes the profile).
    /// </summary>
    /// <summary>
    /// RTSS never hooks Sidebar's own programs or the panel's web view. Hooked, the panel's window could stay
    /// invisible after a restart (Sidebar running, panel "open", nothing on screen), and RTSS asked again and again to
    /// restart Sidebar ("Direct3D9Ex components cannot be hooked right now"). Written before RTSS starts.
    /// </summary>
    private string[] _hiddenApps = [];

    /// <summary>
    /// The programs the RTSS overlay never shows in: their RTSS profile gets the OSD off. Taken out of the list, the
    /// setting is removed from the profile again (the program follows the overlay switch once more).
    /// </summary>
    public void SetHidden(IReadOnlyList<string> exes)
    {
        var before = _hiddenApps;
        _hiddenApps = exes.ToArray();
        try
        {
            foreach (var exe in _hiddenApps) WriteOsdOff(exe, true);
            foreach (var exe in before.Except(_hiddenApps, StringComparer.OrdinalIgnoreCase)) WriteOsdOff(exe, false);
            if (_hooks is not null && _process is { HasExited: false }) _hooks.Update();
        }
        catch (Exception ex) { Log.Error("[overlay] RTSS exception list could not be written", ex); }
    }

    private void WriteOsdOff(string exe, bool off)
    {
        var file = Path.Combine(_copyDir, "Profiles", exe + ".cfg");
        if (off)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!File.Exists(file)) File.WriteAllText(file, "");
            Ini.Write(file, "OSD", "EnableOSD", "0");
            return;
        }
        if (!File.Exists(file)) return;
        // Only the key goes: other values of the profile (a per-game limit) stay.
        var lines = File.ReadAllLines(file).ToList();
        var section = "";
        lines.RemoveAll(line =>
        {
            var t = line.Trim();
            if (t.StartsWith('[')) { section = t; return false; }
            return section.Equals("[OSD]", StringComparison.OrdinalIgnoreCase) && t.StartsWith("EnableOSD=", StringComparison.OrdinalIgnoreCase);
        });
        File.WriteAllLines(file, lines);
    }

    private void KeepOutOfOwnProcesses()
    {
        foreach (var exe in _hiddenApps)
            try { WriteOsdOff(exe, true); } catch (Exception ex) { Log.Error($"[overlay] RTSS profile for {exe} could not be written", ex); }
        foreach (var exe in new[] { "Sidebar.exe", "SidebarStart.exe", "msedgewebview2.exe" })
        {
            try
            {
                var file = Path.Combine(_copyDir, "Profiles", exe + ".cfg");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                if (!File.Exists(file)) File.WriteAllText(file, "");
                Ini.Write(file, "Hooking", "EnableHooking", "0");
            }
            catch (Exception ex) { Log.Error($"[fps-limit] RTSS profile for {exe} could not be written", ex); }
        }
    }

    private void FreeOwnWindows()
    {
        if (_hooks is null) return;
        foreach (var exe in new[] { "Sidebar.exe", "SidebarStart.exe" })
        {
            // Without a profile file of its own the values come from the global profile, which changes with the limit.
            var own = File.Exists(Path.Combine(_copyDir, "Profiles", exe + ".cfg"));
            if (own && _hooks.GetApp(exe, "FramerateLimit") is 0 && _hooks.GetApp(exe, "EnableOSD") is 0) continue;
            _hooks.SetApp(exe, "FramerateLimit", 0);
            _hooks.SetApp(exe, "EnableOSD", 0);
            Log.Info($"[fps-limit] {exe}: own RTSS profile without limit and OSD (frame generation is not held at the game's limit)");
        }
    }

    private void ResetGlobalProfile()
    {
        try
        {
            _hooks ??= new Hooks(Path.Combine(_copyDir, "RTSSHooks64.dll"));
            var detection = _hooks.GetGlobal("AppDetectionLevel");
            var osd = _hooks.GetGlobal("EnableOSD");
            var limit = _hooks.GetGlobal("FramerateLimit");
            Log.Info($"[fps-limit] RTSS global profile: detection level {detection?.ToString() ?? "?"}, OSD {osd?.ToString() ?? "?"}, limit {limit?.ToString() ?? "?"}");
            // The OSD is on only for the RTSS overlays (LT MangoHud draws its own).
            _hooks.SetGlobal("EnableOSD", _wantOsd ? 1 : 0);
            _osdOn = _wantOsd;
            // RTSS stays out of Sidebar's own processes. The limit lives in the global profile, so RTSS hooked the
            // frame generation window too and held it at the game's limit (40 fps game, 40 fps shown: frame
            // generation without any effect). Lossless Scaling's own window is not limited either.

            if (detection is null or < 1)
            {
                _hooks.SetGlobal("AppDetectionLevel", 1);
                Log.Info("[fps-limit] RTSS application detection turned on (Low): games without their own profile are hooked");
            }
        }
        catch (Exception ex) { Log.Error("RTSS global profile could not be set", ex); }
    }

    private volatile bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        Meter?.Dispose();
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
        private readonly object _one = new(); // the DLL works on one loaded profile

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
        public void SetApp(string exe, string property, int value) => Set(exe, property, value);

        /// <summary>A value of an application profile (the global one's if the application has none).</summary>
        public int? GetApp(string exe, string property)
        {
            lock (_one)
            {
                _load(exe);
                var value = 0;
                return _get(property, ref value, sizeof(int)) ? value : null;
            }
        }

        /// <summary>A value of the global profile, or null if RTSS does not know the property.</summary>
        public int? GetGlobal(string property)
        {
            lock (_one)
            {
                _load("");
                var value = 0;
                return _get(property, ref value, sizeof(int)) ? value : null;
            }
        }

        private void Set(string profile, string property, int value)
        {
            // Loading a missing app profile loads the global one; saving it under the app's name creates the app profile.
            lock (_one)
            {
                _load(profile);
                if (!_set(property, ref value, sizeof(int))) throw new InvalidOperationException($"RTSS refused {property}");
                _save(profile);
                _update();
            }
        }

        /// <summary>RTSS reads the profile files again (after Sidebar changed one directly).</summary>
        public void Update() => _update();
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
    public static void HideIconsOf(Process process, TimeSpan within, string what = "RTSS", bool hideWindows = false)
    {
        var firstTry = DateTime.UtcNow + within;
        var logged = false;
        (IntPtr Hwnd, uint Id)? wideId = null;
        while (!process.HasExited)
        {
            var removed = 0;
            var windows = WindowsOf((uint)process.Id);
            foreach (var hwnd in windows)
            {
                // Windows of a program that should run unseen (HWiNFO's sensor window) are hidden as well.
                if (hideWindows && IsWindowVisible(hwnd)) ShowWindow(hwnd, 0 /* SW_HIDE */);
                foreach (var id in Ids(hwnd))
                {
                    var nid = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = id, szTip = "", szInfo = "", szInfoTitle = "" };
                    if (Shell_NotifyIcon(NIM_DELETE, ref nid)) removed++;
                }
            }
            if (removed > 0) { Log.Info($"[{what}] tray icon removed"); logged = true; }
            else if (!logged && DateTime.UtcNow > firstTry)
            {
                // Not one of the usual ids (HWiNFO): every id up to 4095 is tried once, on every window of the program.
                // The id found is then tried first from now on (the icon comes back when Explorer restarts).
                foreach (var hwnd in windows)
                    for (uint id = 32; id < 4096 && wideId is null; id++)
                    {
                        var nid = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = id, szTip = "", szInfo = "", szInfoTitle = "" };
                        if (Shell_NotifyIcon(NIM_DELETE, ref nid)) { wideId = (hwnd, id); removed++; }
                    }
                Log.Info(wideId is { } w ? $"[{what}] tray icon removed (id {w.Id})" : $"[{what}] tray icon not found ({windows.Count} windows, ids up to 4095 tried)");
                logged = true;
            }
            if (wideId is { } known)
            {
                var nid = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = known.Hwnd, uID = known.Id, szTip = "", szInfo = "", szInfoTitle = "" };
                Shell_NotifyIcon(NIM_DELETE, ref nid);
            }
            Thread.Sleep(removed > 0 || DateTime.UtcNow > firstTry ? 5000 : 500);
        }
    }

    /// <summary>Icon ids to try: the window's own handle (RTSS uses it) and small numbers (most programs use 0-31 or 100).</summary>
    private static IEnumerable<uint> Ids(IntPtr hwnd)
    {
        yield return unchecked((uint)hwnd.ToInt64());
        for (uint i = 0; i < 32; i++) yield return i;
        yield return 100u;
        yield return 128u;
        // HWiNFO: Windows lists its icon with the id 4294967294 (0xFFFFFFFE) under Control Panel\NotifyIconSettings.
        yield return 0xFFFFFFFEu;
        yield return 0xFFFFFFFFu;
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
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
