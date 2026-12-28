using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Nefarius.Drivers.HidHide;
using Nefarius.Utilities.DeviceManagement.Extensions;
using Nefarius.Utilities.DeviceManagement.PnP;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace Sidebar;

/// <summary>
/// The game gets no controller input while Sidebar's panel is out - the way Handheld Companion does it: the real
/// controllers are hidden from every program but Sidebar (HidHide), and Sidebar passes their input on to virtual Xbox
/// controllers (ViGEmBus) that everything else uses. While the panel is out, or the controller is the mouse, the virtual ones
/// report nothing pressed. For every launcher and game, and for controllers built in or plugged in.
/// In Xbox mode nothing is hidden: Windows gives a controller's input only to the program in front there, so Sidebar could not
/// pass it on. PadFocus keeps it from the game while the panel is out.
/// PlayStation controllers Sidebar reads itself: they are hidden and passed on always, in Xbox mode too, whoever had them.
///
/// Hidden when Sidebar starts, shown again when it ends; after a crash its watcher shows them at once (Watch). A launcher that
/// had the real controller first is parted from it (TakeFromLaunchers), or everything would count twice there; only if that
/// is not possible, nothing is hidden until it is closed. A running game is left alone: it keeps the real one, and the virtual
/// one is silent while it is in front. The built-in controller is never switched off or plugged out. Not started
/// while Handheld Companion runs (both would handle the same controller).
/// </summary>
internal sealed class ControllerBridge : IDisposable
{
    // XInput (XUSB) devices and HID devices.
    private static readonly Guid XusbInterface = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");
    private static readonly Guid HidInterface = new("4D1E55B2-F16F-11CF-88CB-001111000030");
    private static string StateFile => Path.Combine(AppPaths.DataDir, "controller-hidden.txt");
    private static string UpdateMarker => Path.Combine(AppPaths.DataDir, "controllers-stay-hidden"); // the setup asks for it
    private static string KeptMarker => Path.Combine(AppPaths.DataDir, "controllers-kept");          // Sidebar has done it

    /// <summary>True while the panel is out: the game gets "nothing pressed".</summary>
    public volatile bool PanelOpen;
    /// <summary>True while the controller is Sidebar's mouse: the game gets "nothing pressed" as well.</summary>
    public volatile bool CursorOn;

    // Rumble commands from games since the panel last opened, and how many could not be sent: one line per panel
    // opening (only if there were any), so a lost rumble shows whether the game stopped sending or the controller refused.
    private static int _rumbleCommands, _rumbleFailed;

    /// <summary>Called when the panel opens: logs the rumble since the last opening.</summary>
    public static void LogRumble()
    {
        var sent = Interlocked.Exchange(ref _rumbleCommands, 0);
        var failed = Interlocked.Exchange(ref _rumbleFailed, 0);
        if (sent > 0) Log.Info($"[controller] rumble since the panel was last open: {sent} commands from the game{(failed > 0 ? $", {failed} not accepted by the controller" : "")}");
    }

    public string Status { get; private set; } = "";

    private readonly HidHideControlService? _hidHide;
    private readonly List<string> _hidden = new();
    private readonly List<string> _allowed = new();
    private bool _wasActive;
    private readonly VirtualPad?[] _plugged = new VirtualPad?[4];
    private readonly int[] _slot = new int[4]; // the slot in which games find it
    private readonly Thread? _thread;
    private volatile bool _running = true, _suspended;

    // By the real controller's place (0 to 3).
    private readonly IXbox360Controller?[] _virtual = new IXbox360Controller?[4];
    private readonly uint[] _packet = new uint[4];
    private readonly long[] _missingSince = new long[4], _notBefore = new long[4];
    private readonly bool[] _absent = new bool[4]; // no controller here since Sidebar runs: the next one is just being plugged in
    private readonly long[] _arrived = new long[4];
    private readonly bool[] _alone = new bool[4]; // stays as it is: a program would not let go of it
    private readonly bool[] _xboxDown = new bool[4];
    private readonly PadShortcut[] _shortcut = [new(), new(), new(), new()];

    private volatile bool _leftAlone; // a program had the real controller first: nothing hidden, no virtual one
    private List<(uint Pid, DateTime Started, string Name)> _users = new();
    private long _askedUsers;
    private long _hiddenSince = DateTime.MaxValue.Ticks; // UTC

    /// <summary>Uninstall: shows the controllers again that a Sidebar left hidden.</summary>
    public static void Restore() { ShowAgainAfterCrash(); XboxCursor.Restore(); }

    // Installed = in Windows' app list (a driver's service key stays after an uninstall until the next restart).
    public static bool HidHideInstalled() => AppListed("HidHide");
    public static bool ViGEmBusInstalled() => AppListed("ViGEm Bus Driver");

    /// <summary>The setup ends Sidebar for an update: a program that runs meanwhile (Steam) would take the controller if it were shown.</summary>
    public static void StayHiddenForUpdate()
    {
        try { File.WriteAllText(UpdateMarker, ""); } catch (Exception ex) { Log.Error("[controller] update", ex); }
    }

    private static bool Fresh(string marker, double minutes)
    {
        try { return File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromMinutes(minutes); }
        catch { return false; }
    }

    /// <summary>No Sidebar took over after an update: the controllers are shown again.</summary>
    public static void Release() => ShowAgainAfterCrash();

    /// <summary>
    /// A small process beside Sidebar (SidebarStart.exe --watch): waits until Sidebar has ended, however it ended, and shows
    /// the controllers again if Sidebar could not do it itself. So a crash never leaves anyone without a controller.
    /// </summary>
    public static int Watch(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out var pid)) return 1;
        try { using var sidebar = Process.GetProcessById(pid); sidebar.WaitForExit(); } catch { }
        if (!File.Exists(StateFile) || Fresh(KeptMarker, 10)) return 0;
        ShowAgainAfterCrash();
        return 0;
    }

    private static void StartWatcher()
    {
        try { using var p = Process.Start(new ProcessStartInfo(UiAccess.StarterExe, $"--watch {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory }); }
        catch (Exception ex) { Log.Error("[controller] no watcher", ex); }
    }

    /// <summary>What an earlier Sidebar left hidden (an update, or it did not end cleanly) becomes this one's, without showing it in between.</summary>
    private bool TakeOver()
    {
        try { File.Delete(KeptMarker); File.Delete(UpdateMarker); } catch { }
        if (!File.Exists(StateFile)) return false;
        var lines = File.ReadAllLines(StateFile).Where(l => l.Length > 0).ToList();
        var blocked = _hidHide!.BlockedInstanceIds.ToList();
        var apps = _hidHide.ApplicationPaths.ToList();
        foreach (var line in lines)
        {
            if (line == "deactivate") continue;
            if (line.StartsWith("app:"))
            {
                var app = line[4..];
                if (!apps.Contains(app, StringComparer.OrdinalIgnoreCase)) continue;
                // Up to 2.5.0 (Build 579) Windows' own surfaces were let through.
                if (Surfaces.Contains(Path.GetFileNameWithoutExtension(app), StringComparer.OrdinalIgnoreCase)) Try(() => _hidHide.RemoveApplicationPath(app));
                else _allowed.Add(app);
            }
            else if (blocked.Contains(line, StringComparer.OrdinalIgnoreCase)) _hidden.Add(line);
        }
        _wasActive = !lines.Contains("deactivate");
        Log.Info($"[controller] taken over from the Sidebar before: {_hidden.Count} hidden device entries");
        return true;
    }

    public ControllerBridge()
    {
        if (!HidHideInstalled() || !ViGEmBusInstalled())
        {
            ShowAgainAfterCrash();
            Status = "Needs HidHide and ViGEmBus (Components)";
            Log.Info("[controller] HidHide or ViGEmBus not installed: the game still sees the controller while the panel is out");
            return;
        }
        if (Process.GetProcessesByName("HandheldCompanion").Length > 0)
        {
            ShowAgainAfterCrash();
            Status = "Handheld Companion handles the controller";
            Log.Info("[controller] Handheld Companion runs: Sidebar leaves the controller to it");
            return;
        }
        try
        {
            _hidHide = new HidHideControlService();
            if (!_hidHide.IsInstalled)
            {
                Status = "HidHide is not working (restart Windows)";
                Log.Info("[controller] HidHide is installed but its driver does not answer (a restart is pending)");
                _hidHide = null;
                return;
            }
            var tookOver = TakeOver();
            if (!tookOver) _wasActive = _hidHide.IsActive;
            // Sidebar may look through the cloak (both of its exe names).
            foreach (var exe in new[] { Environment.ProcessPath, UiAccess.MainExe, UiAccess.StarterExe }.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe) && !_hidHide.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    _hidHide.AddApplicationPath(exe);
                    _allowed.Add(exe);
                }
            SaveState();
            StartWatcher(); // before anything is hidden
            HideKnown();
            if (tookOver && _hidden.Any(id => SonyPad.Kind(id) == 0) && !RealPad.InXboxMode) { _hidHide.IsActive = true; HideRealControllers(); _hiddenSince = 0; Log.Info(HiddenText); } // nobody has had them
            else _first = true; // on the thread below: it can take a second
            using (new ViGEmClient()) { } // answers, or it cannot start
            SystemEvents.PowerModeChanged += OnPower;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.ControllerBridge", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
        catch (Exception ex)
        {
            Status = "Controller bridge could not start";
            Log.Error("[controller] bridge could not start", ex);
            ShowAgain();
        }
    }

    private string HiddenText => $"[controller] real controllers hidden ({_hidden.Count} device entries), every program gets virtual ones";

    private volatile bool _xbox, _first;
    private readonly long _started = Environment.TickCount64;

    /// <summary>Hides the real controllers, or leaves them alone in Xbox mode and as long as a program runs that has them already.</summary>
    private void HideUnlessUsed()
    {
        _xbox = RealPad.InXboxMode;
        if (_xbox)
        {
            var off = SwitchOffUnheard();
            try
            {
                ShowXbox();
                // After it: programs look for controllers again when one goes, and find the real one.
                for (var place = 0; place < 4; place++) if (!DriverPad.IsSony((uint)place)) Remove(place);
            }
            finally { SwitchOn(off); }
            _hidHide!.IsActive = true;
            SaveState();
            DriverPad.FirstPlaces(VirtualSlots);
            _leftAlone = true;
            _users = new();
            Log.Info(_usersText = "[controller] Xbox mode: every program has the real controller, Sidebar reads along");
            return;
        }
        _askedUsers = Environment.TickCount64;
        _users = RealIds().Count > 0 ? PadUsers.Find() : new();
        var before = _leftAlone;
        HideRealControllers();
        _hidHide!.IsActive = true;
        _leftAlone = _users.Count > 0 && !TakeFromLaunchers();
        if (_leftAlone)
        {
            ShowXbox();
            var text = "[controller] left as they are: " + string.Join(", ", _users.Select(u => u.Name).Distinct()) + " had the controller before Sidebar and keeps it; nothing counts twice this way";
            if (!before || text != _usersText) Log.Info(_usersText = text);
            return;
        }
        Interlocked.Exchange(ref _hiddenSince, DateTime.UtcNow.Ticks);
        Log.Info(HiddenText);
    }
    private string _usersText = "";

    /// <summary>
    /// A controller that was hidden at the moment it connected (switched off and on again on the desktop) is one Windows could
    /// not open for its raw input, and it does not try again when the controller is shown. In Xbox mode nothing would come
    /// from it while a game is in front, so the shortcut would be dead. It is switched off for a moment and comes back shown.
    /// Never done to a handheld's built-in one, which is read from the device itself.
    /// </summary>
    private List<string> SwitchOffUnheard()
    {
        var off = new List<string>();
        try
        {
            if (Handheld.Is && DriverPad.Count < 2) return off;
            foreach (var id in RealIds().Where(id => id.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase) && id.Contains("IG_", StringComparison.OrdinalIgnoreCase) && !RawPad.Knows(id)))
            {
                for (var place = 0; place < 4; place++) if (!DriverPad.IsSony((uint)place)) DriverPad.LetGo(place);
                if (CM_Locate_DevNodeW(out var node, id, 0) != 0) continue;
                var result = CM_Disable_DevNode(node, 0x1 | 0x4 /* without asking the programs, nor the user */);
                if (result == 0) off.Add(id);
                else Log.Info($"[controller] Windows does not listen to {id}, and it could not be switched off for a moment ({result}): the controller's shortcut may not work in Xbox mode");
            }
        }
        catch (Exception ex) { Log.Error("[controller] looking for controllers Windows does not listen to", ex); }
        return off;
    }

    private static void SwitchOn(List<string> off)
    {
        foreach (var id in off)
        {
            var result = -1;
            for (var i = 0; i < 20 && result != 0; i++)
            {
                if (CM_Locate_DevNodeW(out var node, id, 0) == 0) result = CM_Enable_DevNode(node, 0);
                if (result != 0) Thread.Sleep(200);
            }
            var since = Environment.TickCount64;
            while (result == 0 && !RawPad.Knows(id) && Environment.TickCount64 - since < 3000) Thread.Sleep(20);
            Log.Info($"[controller] {id} had connected while it was hidden: switched off and on ({result}), Windows listens to it {(RawPad.Knows(id) ? $"again after {Environment.TickCount64 - since} ms" : "still not")}");
        }
        if (off.Count > 0) DriverPad.LookNow();
    }

    private void ShowXbox()
    {
        foreach (var id in _hidden.Where(id => SonyPad.Kind(id) == 0).ToList()) { Try(() => _hidHide!.RemoveBlockedInstanceId(id)); _hidden.Remove(id); }
        SaveState();
    }

    /// <summary>The running game's process (0: none).</summary>
    public Func<uint> Game { get; set; } = () => 0;

    /// <summary>
    /// The real controllers are hidden: launchers that still have one open are parted from it, and find only the virtual ones
    /// from then on. False if one keeps it.
    /// </summary>
    private bool TakeFromLaunchers()
    {
        try
        {
            // Nothing is ever done to a game, nor asked of it: it could take that for cheating.
            var (game, games) = (Game(), DetectedGames.Read());
            var users = PadUsers.Find();
            var launchers = users.Where(u => u.Name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase) || u.Pid != game && games?.Contains(u.Pid) == false).ToList();
            _keepers = users.Except(launchers).ToList();
            if (_keepers.Count > 0) Log.Info($"[controller] {string.Join(", ", _keepers.Select(u => u.Name).Distinct())} may keep the real controller; the virtual one is silent while it is in front");
            if (launchers.Count == 0) return true;
            var pids = launchers.Select(u => u.Pid).ToList();
            var paths = DriverPad.RealPaths();
            var taken = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                taken = taken.Union(Handles.At(paths, pids, close: true)).ToList();
                Thread.Sleep(150);
                if (Handles.At(paths, pids, close: false).Count > 0) continue;
                Log.Info($"[controller] the real controller is taken from {(taken.Count > 0 ? string.Join(", ", taken) : "nobody")} (looked at {string.Join(", ", launchers.Select(u => u.Name).Distinct())})");
                return true;
            }
            Log.Info($"[controller] {string.Join(", ", taken)} would not let go of the real controller");
        }
        catch (Exception ex) { Log.Error("[controller] the real controller could not be taken from launchers", ex); }
        return false;
    }

    private volatile List<(uint Pid, DateTime Started, string Name)> _keepers = new();

    // A game that ran before the controller was hidden has the real one: the virtual one is silent while it is in front.
    private bool _gameHasReal;
    private long _askedGame;
    private bool GameHasReal()
    {
        var now = Environment.TickCount64;
        if (now - _askedGame < 200) return _gameHasReal;
        _askedGame = now;
        var front = Native.PidOf(Native.GetForegroundWindow());
        var has = front != 0 && (front == Game() && HoldsReal(front) || _keepers.Any(k => k.Pid == front && PadUsers.Runs(k.Pid, k.Started)));
        if (has != _gameHasReal) Log.Info(has ? "[controller] the game in front has the real controller: the virtual one is silent" : "[controller] the virtual controller works again");
        return _gameHasReal = has;
    }

    /// <summary>A program that was running before the controller was hidden keeps the one it had open.</summary>
    public bool VisibleToProgramFrom(DateTime startedUtc) =>
        _leftAlone || _hidHide is null || !_running || startedUtc.Ticks < Interlocked.Read(ref _hiddenSince);

    /// <summary>This program has the real controller whatever Sidebar does.</summary>
    public bool HoldsReal(uint pid)
    {
        if (_leftAlone || _hidHide is null || _alone.Any(a => a)) return true;
        try { using var p = Process.GetProcessById((int)pid); return VisibleToProgramFrom(p.StartTime.ToUniversalTime()); }
        catch { return false; }
    }

    /// <summary>A real controller is there, and this program gets its input while the panel is out (in Xbox mode PadFocus keeps it away).</summary>
    public bool Reaches(uint pid)
    {
        if (RealPad.InXboxMode) return false;
        var connected = false;
        for (uint place = 0; place < 4 && !connected; place++) connected = RealPad.Read(place, out _) == 0;
        return connected && HoldsReal(pid);
    }

    private static readonly string[] Surfaces = ["explorer", "ShellHost", "GameBar", "XboxGameBarWidgets", "GameBarFTServer"];

    /// <summary>
    /// Windows' own surfaces (the Game Bar, the task view) get the virtual controller like every program. Seeing the real one
    /// too, they count every press twice: the Xbox button opens the Game Bar and closes it at once. Whichever had opened the
    /// real one before it was hidden is parted from it.
    /// </summary>
    private void TakeFromSurfaces()
    {
        try
        {
            var pids = new List<uint>();
            foreach (var name in Surfaces) foreach (var p in Process.GetProcessesByName(name)) using (p) pids.Add((uint)p.Id);
            var paths = DriverPad.RealPaths();
            var had = Handles.At(paths, pids, close: true);
            if (had.Count == 0) return;
            Thread.Sleep(150);
            var keeps = Handles.At(paths, pids, close: false);
            Log.Info($"[controller] the real controller is taken from Windows' own surfaces: {string.Join(", ", had)}{(keeps.Count == 0 ? "" : "; still has it: " + string.Join(", ", keeps))}");
        }
        catch (Exception ex) { Log.Error("[controller] the real controller could not be taken from Windows' own surfaces", ex); }
    }

    /// <summary>The device entries of all real controllers: as Handheld Companion does it, the device and its parent (the USB or Bluetooth node).</summary>
    private static List<string> RealIds()
    {
        var ids = new List<string>();
        for (var i = 0; Devcon.FindByInterfaceGuid(XusbInterface, out PnPDevice device, i); i++) if (DriverPad.IsReal(device)) Take(device);
        for (var i = 0; Devcon.FindByInterfaceGuid(HidInterface, out PnPDevice device, i); i++)
        {
            if (SonyPad.Kind(device.InstanceId) > 0) { if (DriverPad.IsReal(device)) ids.Add(device.InstanceId); }
            else if (device.InstanceId.Contains("IG_", StringComparison.OrdinalIgnoreCase) && DriverPad.IsReal(device)) Take(device);
        }
        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        void Take(PnPDevice device)
        {
            ids.Add(device.InstanceId);
            if (device.GetProperty<string>(DevicePropertyKey.Device_Parent) is { Length: > 0 } parent) ids.Add(parent);
        }
    }

    // PlayStation controllers that were here once: hidden from the start, before they connect, so that no launcher gets them first.
    private static string KnownFile => Path.Combine(AppPaths.DataDir, "playstation-controllers.txt");
    private void HideKnown()
    {
        try
        {
            if (!File.Exists(KnownFile)) return;
            var blocked = _hidHide!.BlockedInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var there = RealIds().ToHashSet(StringComparer.OrdinalIgnoreCase); // connected already: Add sees to it that nobody keeps them
            foreach (var id in File.ReadAllLines(KnownFile).Where(l => SonyPad.Kind(l) > 0 && !blocked.Contains(l) && !there.Contains(l)))
            {
                _hidHide.AddBlockedInstanceId(id);
                _hidden.Add(id);
            }
            _hidHide.IsActive = true;
            SaveState();
        }
        catch (Exception ex) { Log.Error("[controller] known controllers", ex); }
    }

    private static void Remember(string id)
    {
        try
        {
            var known = File.Exists(KnownFile) ? File.ReadAllLines(KnownFile).ToList() : new();
            if (known.Contains(id, StringComparer.OrdinalIgnoreCase)) return;
            known.Add(id);
            File.WriteAllLines(KnownFile, known.TakeLast(20));
        }
        catch (Exception ex) { Log.Error("[controller] known controllers", ex); }
    }

    /// <summary>Hides every real controller that is there; true if there was one that had not been hidden.</summary>
    private bool HideRealControllers(bool sonyOnly = false)
    {
        var added = false;
        var blocked = _hidHide!.BlockedInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in RealIds())
        {
            if (sonyOnly && SonyPad.Kind(id) == 0) continue;
            if (blocked.Contains(id)) continue; // hidden already, or the user's own entry
            _hidHide.AddBlockedInstanceId(id);
            _hidden.Add(id);
            if (SonyPad.Kind(id) > 0) Remember(id);
            added = true;
        }
        if (added) SaveState();
        return added;
    }

    // What Sidebar added to HidHide, so a later start (after a crash) or the uninstall takes it out again.
    private void SaveState() =>
        File.WriteAllLines(StateFile, _hidden.Concat(_allowed.Select(a => "app:" + a)).Append(_wasActive ? "" : "deactivate"));

    private void Loop()
    {
        timeBeginPeriod(1);
        try
        {
            var wasOpen = false;
            while (_running)
            {
                if (_suspended) { Thread.Sleep(100); continue; }
                // Which of the running programs are games is known a few seconds after Sidebar's start.
                if (_first && !RealPad.InXboxMode && DetectedGames.Read() is null && Environment.TickCount64 - _started < 25_000
                    && PadUsers.Find().Any(u => !u.Name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase))) { Thread.Sleep(250); continue; }
                if (_first || _xbox != RealPad.InXboxMode)
                    try { HideUnlessUsed(); _first = false; } catch (Exception ex) { Log.Error("[controller] change of mode failed", ex); Thread.Sleep(1000); }
                if (_leftAlone && !_xbox && Environment.TickCount64 - _askedUsers >= 2000)
                {
                    _askedUsers = Environment.TickCount64;
                    // All who had it are gone: whoever came meanwhile has it now, too.
                    try { if (!_users.Any(u => PadUsers.Runs(u.Pid, u.Started))) HideUnlessUsed(); }
                    catch (Exception ex) { Log.Once("hide", "[controller] could not be hidden: " + ex.Message); }
                }
                var open = (PanelOpen || CursorOn) && !GameBarWatch.TakesController || !_leftAlone && GameHasReal();
                var any = !_leftAlone;
                for (var place = 0; place < 4; place++)
                    try
                    {
                        // Left alone are only the Xbox controllers; a PlayStation one may also just be away for a moment.
                        if (_leftAlone && !DriverPad.IsSony((uint)place) && _virtual[place] is null) continue;
                        any = true;
                        Pass(place, open, wasOpen);
                    }
                    catch (Exception ex) { Log.Once("pass", "[controller] passing on failed: " + ex); }
                wasOpen = open;
                if (Environment.TickCount64 - _keptPlaces >= 250) KeepPlaces();
                Thread.Sleep(any ? 1 : 50);
            }
        }
        catch (Exception ex) { Log.Error("[controller] bridge stopped", ex); }
        finally { timeEndPeriod(1); }
    }

    private const int SettleMs = 2500;
    private List<int> VirtualSlots => Enumerable.Range(0, 4).Where(p => _plugged[p] is not null).Select(p => _slot[p]).ToList();
    private long _keptPlaces;

    /// <summary>The virtual controllers stay in their slots: other programs may move them (see DriverPad.KeepSlot).</summary>
    private void KeepPlaces()
    {
        _keptPlaces = Environment.TickCount64;
        if (_xbox && DriverPad.JustCame) DriverPad.FirstPlaces(VirtualSlots);
        for (var place = 0; place < 4; place++)
            if (_plugged[place]?.Path is { } path && DriverPad.KeepSlot(path, _slot[place], place))
                Log.Once("kept-place", $"[controller] another program had moved the virtual controller out of slot {_slot[place] + 1}: put back");
    }

    private void Pass(int place, bool open, bool wasOpen)
    {
        var now = Environment.TickCount64;
        if (DriverPad.Read((uint)place, out var state) != 0)
        {
            if (_virtual[place] is null) { _alone[place] = false; _absent[place] = true; _arrived[place] = 0; return; }
            // Away for a moment (Windows sets it up anew): the virtual one stays, with nothing pressed, or a game would lose it.
            if (_missingSince[place] == 0) { _missingSince[place] = now; Neutral(_virtual[place]!); _virtual[place]!.SubmitReport(); _packet[place] = 0; }
            else if (now - _missingSince[place] > 5000) Remove(place);
            return;
        }
        _missingSince[place] = 0;
        if (_leftAlone && !DriverPad.IsSony((uint)place)) { Remove(place); return; } // an Xbox controller has the place now
        if (_alone[place]) return;
        if (_virtual[place] is not { } pad)
        {
            if (now < _notBefore[place]) return;
            // Just plugged in: Windows and Steam are still busy with it. A virtual one at the same moment is only half set up,
            // and Steam keeps a controller that comes and goes meanwhile as a ghost, in the first place, until Steam is closed.
            if (_absent[place])
            {
                if (_arrived[place] == 0) _arrived[place] = now;
                if (now - _arrived[place] < SettleMs) return;
                _absent[place] = false;
            }
            _notBefore[place] = now + 5000;
            Add(place);
            return;
        }
        var seen = PadChord.Buttons(state.Gamepad.wButtons, state.Gamepad.bLeftTrigger, state.Gamepad.bRightTrigger);
        var kept = seen & ~_shortcut[place].ForGame(seen, ControllerService.Shortcut, open);
        state.Gamepad.wButtons &= (ushort)~kept;
        if ((kept & PadChord.LeftTrigger) != 0) state.Gamepad.bLeftTrigger = 0;
        if ((kept & PadChord.RightTrigger) != 0) state.Gamepad.bRightTrigger = 0;
        var xbox = (state.Gamepad.wButtons & 0x0400) != 0;
        if (xbox && !_xboxDown[place]) GameBarWatch.Pressed();
        var changed = xbox != _xboxDown[place];
        _xboxDown[place] = xbox;
        if (open)
        {
            // The game sees nothing pressed. Only the Xbox button goes on: it is Windows' own, and opens the Game Bar at any time.
            if (!wasOpen || changed) { Neutral(pad); pad.SetButtonState(Xbox360Button.Guide, xbox); pad.SubmitReport(); }
            return;
        }
        if (state.dwPacketNumber == _packet[place] && !wasOpen) return;
        _packet[place] = state.dwPacketNumber;
        Copy(state.Gamepad, pad);
        pad.SubmitReport();
    }

    private void Add(int place)
    {
        try
        {
            // Plugged in while Sidebar runs, and there was a program that takes every new controller at once.
            if (HideRealControllers(_leftAlone) && PadUsers.Find().Count > 0 && !LetGo(place))
            {
                _alone[place] = true;
                Log.Info($"[controller] place {place + 1}: a program does not let go of this new controller; it stays as it is");
                return;
            }
            TakeFromSurfaces();
            var plugged = VirtualPad.PlugIn(pad =>
            {
                pad.AutoSubmitReport = false;
                pad.FeedbackReceived += (_, e) =>
                {
                    Interlocked.Increment(ref _rumbleCommands);
                    if (DriverPad.Rumble((uint)place, e.LargeMotor, e.SmallMotor)) Log.Once("rumble", "[controller] rumble from the game reaches the real controller");
                    else Interlocked.Increment(ref _rumbleFailed);
                };
            });
            _slot[place] = DriverPad.FreeSlot(VirtualSlots);
            _plugged[place] = plugged;
            _virtual[place] = plugged.Pad;
            _packet[place] = 0;
            Neutral(plugged.Pad);
            var path = plugged.Path;
            var first = path is not null && DriverPad.GiveSlot(path, _slot[place], place);
            Log.Info($"[controller] virtual controller for place {place + 1}, games find it in slot {_slot[place] + 1}{(first ? "" : path is null ? " (its device was not found)" : " (its slot could not be set)")}");
        }
        catch (Exception ex) { Log.Error("[controller] virtual controller could not be added", ex); }
    }

    /// <summary>
    /// Takes a controller away from the programs that have opened it already: switched off and on, or plugged out and in by
    /// Windows, it is hidden when it comes back. Never done to a handheld's built-in one.
    /// </summary>
    private bool LetGo(int place)
    {
        if (DriverPad.IdOf(place) is not { } id) return false;
        var sony = DriverPad.IsSony((uint)place);
        if (TakeFromLaunchers()) return true;
        if (Handheld.Is && DriverPad.Count < 2 && !sony) return false; // the built-in one: never switched off
        foreach (var (name, take) in new (string, Func<string, bool>)[] { ("switched off and on", SwitchedOffAndOn), ("plugged out and in", PluggedOutAndIn) })
        {
            DriverPad.LetGo(place);
            try { if (!take(id)) continue; }
            catch (Exception ex) { Log.Info($"[controller] {id} could not be {name} ({ex.Message})"); continue; }
            Thread.Sleep(300);
            if (sony && !SonyPad.Free(id)) { Log.Info($"[controller] {name}, but a program still has it"); continue; }
            Log.Info($"[controller] place {place + 1}: {name}, taken away from the programs that had opened it");
            for (var i = 0; i < 100; i++) { if (DriverPad.Read((uint)place, out _) == 0) return true; Thread.Sleep(50); }
            return true;
        }
        return false;
    }

    private static bool SwitchedOffAndOn(string id)
    {
        if (CM_Locate_DevNodeW(out var node, id, 0) != 0) return false;
        var result = CM_Disable_DevNode(node, 0x1 | 0x4 /* without asking the programs, nor the user */);
        if (result != 0) { Log.Info($"[controller] {id} could not be switched off ({result})"); return false; }
        Thread.Sleep(200);
        for (var i = 0; i < 10 && CM_Enable_DevNode(node, 0) != 0; i++) Thread.Sleep(300);
        return true;
    }

    private static bool PluggedOutAndIn(string id)
    {
        PnPDevice? device = PnPDevice.GetDeviceByInstanceId(id);
        for (var i = 0; i < 5 && device is not null; i++)
        {
            // The device at the port itself, not one part of it.
            if (device.InstanceId.StartsWith("USB\\VID", StringComparison.OrdinalIgnoreCase) && !device.InstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase)
                && !device.InstanceId.Contains("&IG_", StringComparison.OrdinalIgnoreCase))
            {
                device.ToUsbPnPDevice().CyclePort();
                Thread.Sleep(1000);
                return true;
            }
            device = device.GetProperty<string>(DevicePropertyKey.Device_Parent) is { Length: > 0 } parent ? PnPDevice.GetDeviceByInstanceId(parent) : null;
        }
        return false; // Bluetooth has no port
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Disable_DevNode(uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Enable_DevNode(uint node, uint flags);

    private void Remove(int place)
    {
        if (_virtual[place] is null) return;
        _virtual[place] = null;
        _missingSince[place] = _notBefore[place] = 0;
        _plugged[place]?.Dispose();
        _plugged[place] = null;
        Log.Info($"[controller] virtual controller for place {place + 1} removed");
    }

    private static void Neutral(IXbox360Controller pad)
    {
        foreach (Xbox360Button b in AllButtons) pad.SetButtonState(b, false);
        pad.SetAxisValue(Xbox360Axis.LeftThumbX, 0); pad.SetAxisValue(Xbox360Axis.LeftThumbY, 0);
        pad.SetAxisValue(Xbox360Axis.RightThumbX, 0); pad.SetAxisValue(Xbox360Axis.RightThumbY, 0);
        pad.SetSliderValue(Xbox360Slider.LeftTrigger, 0); pad.SetSliderValue(Xbox360Slider.RightTrigger, 0);
    }

    private static readonly (Xbox360Button Button, ushort Bit)[] Map =
    [
        (Xbox360Button.Up, 0x0001), (Xbox360Button.Down, 0x0002), (Xbox360Button.Left, 0x0004), (Xbox360Button.Right, 0x0008),
        (Xbox360Button.Start, 0x0010), (Xbox360Button.Back, 0x0020), (Xbox360Button.LeftThumb, 0x0040), (Xbox360Button.RightThumb, 0x0080),
        (Xbox360Button.LeftShoulder, 0x0100), (Xbox360Button.RightShoulder, 0x0200), (Xbox360Button.Guide, 0x0400),
        (Xbox360Button.A, 0x1000), (Xbox360Button.B, 0x2000), (Xbox360Button.X, 0x4000), (Xbox360Button.Y, 0x8000),
    ];
    private static IEnumerable<Xbox360Button> AllButtons => Map.Select(m => m.Button);

    private static void Copy(Native.XINPUT_GAMEPAD g, IXbox360Controller pad)
    {
        foreach (var (button, bit) in Map) pad.SetButtonState(button, (g.wButtons & bit) != 0);
        pad.SetAxisValue(Xbox360Axis.LeftThumbX, g.sThumbLX); pad.SetAxisValue(Xbox360Axis.LeftThumbY, g.sThumbLY);
        pad.SetAxisValue(Xbox360Axis.RightThumbX, g.sThumbRX); pad.SetAxisValue(Xbox360Axis.RightThumbY, g.sThumbRY);
        pad.SetSliderValue(Xbox360Slider.LeftTrigger, g.bLeftTrigger); pad.SetSliderValue(Xbox360Slider.RightTrigger, g.bRightTrigger);
    }

    // ViGEmBus can crash Windows when the PC sleeps with a virtual controller plugged in (known from Handheld
    // Companion): the virtual controllers are unplugged before sleep and come back after.
    private void OnPower(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _suspended = true;
            Thread.Sleep(50);
            for (var place = 0; place < 4; place++) Remove(place);
            Log.Info("[controller] sleep: virtual controllers unplugged");
        }
        else if (e.Mode == PowerModes.Resume) { DriverPad.LookNow(); _suspended = false; }
    }

    /// <summary>Takes Sidebar's entries out of HidHide's list again (the user's own entries stay).</summary>
    private void ShowAgain()
    {
        try
        {
            if (_hidHide is not null)
            {
                foreach (var id in _hidden) Try(() => _hidHide.RemoveBlockedInstanceId(id));
                foreach (var app in _allowed) Try(() => _hidHide.RemoveApplicationPath(app));
                if (!_wasActive) _hidHide.IsActive = false;
            }
            _hidden.Clear();
            _allowed.Clear();
            if (File.Exists(StateFile)) File.Delete(StateFile);
            DriverPad.FirstPlaces();
        }
        catch (Exception ex) { Log.Error("[controller] controller could not be shown again", ex); }
    }

    /// <summary>Sidebar ended without cleaning up: the controllers it had hidden are shown again first.</summary>
    private static void ShowAgainAfterCrash()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            var lines = File.ReadAllLines(StateFile).Where(l => l.Length > 0).ToList();
            if (lines.Count > 0 && HidHideInstalled())
            {
                var hh = new HidHideControlService();
                foreach (var line in lines)
                {
                    if (line == "deactivate") Try(() => hh.IsActive = false);
                    else if (line.StartsWith("app:")) Try(() => hh.RemoveApplicationPath(line[4..]));
                    else Try(() => hh.RemoveBlockedInstanceId(line));
                }
                DriverPad.FirstPlaces();
                Log.Info("[controller] the controllers that an earlier Sidebar had hidden are shown again");
            }
            File.Delete(StateFile);
            File.Delete(KeptMarker);
        }
        catch (Exception ex) { Log.Error("[controller] earlier entries could not be removed", ex); }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(500);
        SystemEvents.PowerModeChanged -= OnPower;
        for (var place = 0; place < 4; place++) Remove(place);
        for (var place = 0; place < 4; place++) { _plugged[place]?.Dispose(); _plugged[place] = null; }
        if (_hidHide is not null && _hidden.Count > 0 && Fresh(UpdateMarker, 1))
        {
            try { File.WriteAllText(KeptMarker, ""); File.Delete(UpdateMarker); } catch { }
            Log.Info("[controller] update: real controllers stay hidden until the new Sidebar runs");
            return;
        }
        ShowAgain();
        if (_hidHide is not null) Log.Info("[controller] real controllers shown again");
    }

    private static void Try(Action a) { try { a(); } catch (Exception ex) { Log.Error("[controller] HidHide entry", ex); } }

    private static bool AppListed(string name)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var apps = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (apps is null) continue;
            foreach (var sub in apps.GetSubKeyNames())
            {
                using var k = apps.OpenSubKey(sub);
                if (k?.GetValue("DisplayName") is string d && d.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
}
