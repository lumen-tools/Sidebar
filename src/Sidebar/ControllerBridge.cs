using System.Collections.Concurrent;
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
/// one is silent while it is in front. Not started while Handheld Companion runs (both would handle the
/// same controller).
///
/// Windows itself (its window manager, dwm) steers the task view, Start, its apps and the Game Bar with every controller it can
/// open, and its shell (explorer) opens the Game Bar with the Xbox button. Both must have each controller once: it keeps the real one, to which HidHide lets it through, and the window manager is refused
/// at the virtual one (PadRights), which does not tell the Xbox button. So it goes on as if Sidebar were not there, also while the Game Bar is open and Windows gives the input to
/// nobody else. The same for every controller and every device.
///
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

    private readonly IHidHideControlService? _hidHide;
    private readonly List<string> _hidden = new(); // within _list
    private readonly object _list = new();
    private PadArrivals? _arrivals;
    private readonly List<string> _allowed = new();
    private bool _wasActive, _cloaked; // HidHide was on before Sidebar: for good, and just now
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
    private readonly bool[] _xboxDown = new bool[4], _xboxGiven = new bool[4], _xboxAlone = new bool[4]; // the Xbox button on the real one, on the virtual one, and: this press is for Windows, which has it already
    private readonly PadShortcut[] _shortcut = [new(), new(), new(), new()];

    private volatile bool _leftAlone; // a program had the real controller first: nothing hidden, no virtual one
    private List<(uint Pid, DateTime Started, string Name)> _users = new();
    private long _askedUsers;
    private long _hiddenSince = DateTime.MaxValue.Ticks; // UTC

    /// <summary>Windows shuts down or signs out: the controllers connect anew by themselves.</summary>
    public static volatile bool SessionEnds;

    /// <summary>Uninstall: shows the controllers again that a Sidebar left hidden.</summary>
    public static void Restore() { ShowAgainAfterCrash(); XboxCursor.Restore(); }

    /// <summary>For tests.</summary>
    internal static Func<IHidHideControlService>? Service { get; set; }
    private static IHidHideControlService HidHide() => Service?.Invoke() ?? new HidHideControlService();

    // Installed = in Windows' app list (a driver's service key stays after an uninstall until the next restart).
    public static bool HidHideInstalled() => Service is not null || AppListed("HidHide");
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
    /// the controllers again if Sidebar could not do it itself. So a crash never leaves anyone without a controller. Then it
    /// tells the user, unless Sidebar was closed or is being updated.
    /// </summary>
    public static int Watch(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out var pid)) return 1;
        try { using var sidebar = Process.GetProcessById(pid); sidebar.WaitForExit(); } catch { }
        if (Fresh(KeptMarker, 10) || CrashNote.SidebarRuns()) return 0; // the next Sidebar sees to it itself
        var givenBack = GiveBackAfterCrash();
        if (CrashLog.Left() && !Fresh(UpdateMarker, 10)) CrashNote.Tell(givenBack);
        return 0;
    }

    /// <summary>
    /// Shows the controllers again and looks whether they are. If not, what was hidden stays written down: the next Sidebar
    /// takes it over (TakeOver) and gives it back when it ends.
    /// </summary>
    private static bool GiveBackAfterCrash()
    {
        string[] lines = [];
        try { if (File.Exists(StateFile)) lines = File.ReadAllLines(StateFile); } catch { }
        ShowAgainAfterCrash();
        if (!lines.Any(l => l.Contains('\\') && !l.StartsWith("app:")) || !HidHideInstalled()) return true; // none was hidden
        var active = true;
        try
        {
            var hh = HidHide();
            if (!hh.BlockedInstanceIds.Intersect(lines, StringComparer.OrdinalIgnoreCase).Any()) return true;
            active = hh.IsActive; // switched off, HidHide hides nothing; the entry is left all the same
        }
        catch (Exception ex) { Log.Error("[controller] HidHide does not say what is hidden", ex); }
        if (CrashNote.SidebarRuns()) return true; // started meanwhile: what is hidden now is its own
        try { File.WriteAllLines(StateFile, lines); } catch (Exception ex) { Log.Error("[controller] hidden controllers", ex); }
        Log.Info("[controller] a controller is still in HidHide's list after the crash: the next Sidebar takes it over");
        return !active;
    }

    /// <summary>Windows itself: its window manager steers its surfaces with the controller, its shell opens the Game Bar with the Xbox button.</summary>
    private static readonly string[] Windows = [Path.Combine(Environment.SystemDirectory, "dwm.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")];

    private static bool _watched;
    public static void StartWatcher()
    {
        if (_watched) return;
        try { File.Delete(UpdateMarker); } catch { } // of the update before this start: it would keep the note back
        try { using var p = Process.Start(new ProcessStartInfo(UiAccess.StarterExe, $"--watch {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory }); _watched = true; }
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
                // Up to 2.5.0 (Build 579) Windows' own other surfaces were let through.
                if (new[] { "ShellHost", "XboxGameBarWidgets", "GameBarFTServer", "GameBar" }.Contains(Path.GetFileNameWithoutExtension(app), StringComparer.OrdinalIgnoreCase)) Try(() => _hidHide.RemoveApplicationPath(app));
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
            _hidHide = HidHide();
            if (!_hidHide.IsInstalled)
            {
                Status = "HidHide is not working (restart Windows)";
                Log.Info("[controller] HidHide is installed but its driver does not answer (a restart is pending)");
                _hidHide = null;
                return;
            }
            _cloaked = _hidHide.IsActive;
            var tookOver = TakeOver();
            if (!tookOver) _wasActive = _hidHide.IsActive;
            // Sidebar may look through the cloak (both of its exe names), and Windows itself.
            foreach (var exe in new[] { Environment.ProcessPath, UiAccess.MainExe, UiAccess.StarterExe }.Concat(Windows).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe) && !_hidHide.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    _allowed.Add(exe);
                    SaveState(); // first: should Sidebar crash in between, it is taken out again
                    _hidHide.AddApplicationPath(exe);
                }
            SaveState();
            StartWatcher(); // before anything is hidden
            ListenFirst();
            HideKnown();
            var connected = tookOver ? RealIds().Where(id => SonyPad.Kind(id) == 0).ToList() : new();
            var stillHidden = connected.Count > 0 && !connected.Except(_hidHide.BlockedInstanceIds, StringComparer.OrdinalIgnoreCase).Any();
            if (stillHidden && !RealPad.InXboxMode) { _hidHide.IsActive = true; HideRealControllers(); _hiddenSince = 0; if (_cloaked) _seenUntil.Clear(); HideKnown(xbox: true); Log.Info(HiddenText); } // nobody has had them
            else _first = true; // on the thread below: it can take a second
            using (new ViGEmClient()) { } // answers, or it cannot start
            SystemEvents.PowerModeChanged += OnPower;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.ControllerBridge", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            _arrivals = new PadArrivals((came, id) => { if (came) { PartCame(id); Came(id); } else Went(id); });
            ShowAbsent();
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
        _gameKnown = false; // looked at anew
        if (_xbox)
        {
            var shown = ShowXbox();
            // After it: programs look for controllers again when one goes, and find the real one.
            for (var place = 0; place < 4; place++) if (!DriverPad.IsSony((uint)place)) Remove(place);
            _hidHide!.IsActive = true;
            SaveState();
            PadLink.GiveBack(shown, wait: true);
            DriverPad.LookNow();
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
        if (_first && !_cloaked) foreach (var id in RealIds()) WasSeen(id); // also one that was in the list already, while HidHide was off
        _leftAlone = _users.Count > 0 && !TakeFromLaunchers();
        if (_leftAlone)
        {
            ShowXbox();
            var text = "[controller] left as they are: " + string.Join(", ", _users.Select(u => u.Name).Distinct()) + " had the controller before Sidebar and keeps it; nothing counts twice this way";
            if (!before || text != _usersText) Log.Info(_usersText = text);
            return;
        }
        Interlocked.Exchange(ref _hiddenSince, DateTime.UtcNow.Ticks);
        HideKnown(xbox: true);
        Log.Info(HiddenText);
    }
    private string _usersText = "";

    // ---------- a controller that is switched on while Sidebar runs ----------
    //
    // Windows opens a controller for its raw input once, when it connects. Hidden at that moment, it is never heard again until
    // it connects anew, also not after it is shown; hidden only afterwards, it goes on. In Xbox mode raw input is all that
    // comes from an Xbox One or Series controller while a game is in front: without it the controller's shortcut is dead there.
    // So such a controller is not hidden while it is away, and hidden again the moment Windows knows it. Nothing is ever
    // switched off on it.

    /// <summary>For tests.</summary>
    internal static Func<string, bool>? CountsAsOwn { get; set; }

    /// <summary>
    /// The controllers this is about (Xbox One and later): Windows' Xbox interface is on their own device. Older ones and those
    /// built into handhelds have it on the USB device; they can be read in Xbox mode without raw input and stay hidden.
    /// </summary>
    internal static bool IsOwn(string id) => CountsAsOwn?.Invoke(id) ??
        (id.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase) && id.Contains("IG_", StringComparison.OrdinalIgnoreCase) && DriverPad.HasXboxInterface(id));

    /// <summary>
    /// Sidebar listens before anything is hidden. A controller the Sidebar before (an update) left hidden is shown for the
    /// moment this takes: with the old Sidebar gone Windows may have closed it.
    /// </summary>
    private void ListenFirst()
    {
        List<string> own;
        lock (_list) own = _hidden.Where(IsOwn).ToList();
        if (own.Count == 0) { RawPad.Listen(); return; }
        if (!RealPad.InXboxMode && GameRuns())
        {
            RawPad.Listen();
            Log.Info("[controller] a game runs: the controller stays hidden (its shortcut may not work in Xbox mode until it is switched on again without a game)");
            return;
        }
        var shown = own.Concat(own.Select(DriverPad.ParentOf).OfType<string>()).Where(id => _hidden.Contains(id, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var began = Environment.TickCount64;
        foreach (var id in shown) Try(() => _hidHide!.RemoveBlockedInstanceId(id));
        RawPad.Listen();
        if (RealPad.InXboxMode) { lock (_list) { _hidden.RemoveAll(id => shown.Contains(id)); SaveState(); } return; }
        foreach (var id in shown) _hidHide!.AddBlockedInstanceId(id);
        Log.Info($"[controller] shown for {Environment.TickCount64 - began} ms, Sidebar listens to it");
        Thread.Sleep(300);
        if (PadUsers.Find().Count > 0) TakeFromLaunchers(); // Steam was quick enough to open it
    }

    private readonly ConcurrentDictionary<string, string> _parents = new(StringComparer.OrdinalIgnoreCase); // of such a controller that is hidden

    /// <summary>A game (or what may be one) is running: it could take the real controller in the moment it is to be seen, and is never parted from it.</summary>
    private bool GameRuns()
    {
        if (Game() != 0) return true;
        var games = DetectedGames.Read();
        return PadUsers.Find().Any(u => !u.Name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase) && games?.Contains(u.Pid) != false);
    }

    private void Went(string id)
    {
        if (!_running || _xbox || !IsOwn(id)) return;
        lock (_list) if (!_hidden.Contains(id, StringComparer.OrdinalIgnoreCase)) return;
        if (GameRuns()) { Log.Info($"[controller] {id} is off while a game runs: it stays hidden (after that its shortcut may not work in Xbox mode until it is switched on without a game)"); return; }
        var with = new List<string> { id };
        if (_parents.TryGetValue(id, out var parent) || (parent = DriverPad.ParentOf(id)) is not null) with.Add(parent);
        lock (_list)
        {
            foreach (var entry in _hidden.Where(h => with.Contains(h, StringComparer.OrdinalIgnoreCase)).ToList()) { Try(() => _hidHide!.RemoveBlockedInstanceId(entry)); _hidden.Remove(entry); }
            SaveState();
        }
    }

    /// <summary>Those an earlier Sidebar left hidden and that are not there now.</summary>
    private void ShowAbsent()
    {
        try
        {
            if (RealPad.InXboxMode) return;
            var there = RealIds().ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<string> away;
            lock (_list) away = _hidden.Where(id => !there.Contains(id) && IsOwn(id)).ToList();
            foreach (var id in away) Went(id);
        }
        catch (Exception ex) { Log.Error("[controller] controllers that are not there", ex); }
    }

    /// <summary>A part of a controller that is hidden, under a name it did not have before: Windows can give it another one each time it connects.</summary>
    private void PartCame(string id)
    {
        if (!_running || _suspended || _first || _xbox || _leftAlone || RealPad.InXboxMode) return;
        // The part itself and what it hangs on, up to the device at the port.
        var chain = new List<string> { id };
        while (chain.Count < 4 && DriverPad.ParentOf(chain[^1]) is { } up && up.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase)) chain.Add(up);
        var own = IsOwn(id) && !GameRuns(); // those are Came's, but not while a game runs
        lock (_list)
        {
            if (!_running || _xbox || _leftAlone) return;
            var hidden = chain.FindIndex(1, c => _hidden.Contains(c, StringComparer.OrdinalIgnoreCase));
            if (hidden < 1 || own && hidden > 1) return;
            var blocked = _hidHide!.BlockedInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = chain.Take(hidden).Where(c => !blocked.Contains(c)).ToList();
            if (missing.Count == 0) return;
            _hidden.AddRange(missing);
            SaveState();
            foreach (var part in missing) _hidHide.AddBlockedInstanceId(part);
        }
        Remember(chain.ToArray());
        Log.Info($"[controller] {id} is a new name of a controller that is hidden: hidden, too");
    }
    private void Came(string id)
    {
        // _first: Sidebar has just started, and hides everything itself in a moment.
        if (!_running || _suspended || _first || _xbox || _leftAlone || RealPad.InXboxMode || !IsOwn(id)) return;
        bool hidden;
        lock (_list) hidden = _hidden.Contains(id, StringComparer.OrdinalIgnoreCase);
        if (hidden) // before it came: a game runs
        {
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(1500); Log.Info($"[controller] {id} is on, hidden before that: Windows {(RawPad.Knows(id) ? "listens to it" : "does not listen to it, its shortcut may not work in Xbox mode until it is switched on without a game")}"); });
            return;
        }
        var began = Environment.TickCount64;
        if (GameRuns()) return; // hidden as always, once it has settled (Add): the game may have it by then, and Add sees to that
        while (!RawPad.Knows(id) && Environment.TickCount64 - began < 1500) Thread.Sleep(1);
        var known = RawPad.Knows(id);
        var parent = DriverPad.ParentOf(id);
        lock (_list)
        {
            if (!_running || _xbox) return;
            foreach (var entry in new[] { id, parent }.OfType<string>())
            {
                if (_hidHide!.BlockedInstanceIds.Contains(entry, StringComparer.OrdinalIgnoreCase)) continue;
                _hidHide.AddBlockedInstanceId(entry);
                _hidden.Add(entry);
            }
            SaveState();
        }
        if (parent is not null) _parents[id] = parent;
        Remember(id, parent);
        Log.Info($"[controller] {id} is on, hidden after {Environment.TickCount64 - began} ms, {(known ? "Windows listens to it" : "Windows does not listen to it: its shortcut may not work in Xbox mode")}");
        // Whoever was quick enough to open it meanwhile (Steam) is parted from it.
        Thread.Sleep(300);
        lock (_taking) { if (_running && !_xbox && !_leftAlone && !_suspended && PadUsers.Find().Count > 0 && !TakeFromLaunchers()) _unparted[id] = true; }
    }

    private readonly object _taking = new();
    private readonly ConcurrentDictionary<string, bool> _unparted = new(StringComparer.OrdinalIgnoreCase); // a program has kept it

    /// <summary>Shows this one again: a program keeps it, so all have it.</summary>
    private void Show(string id)
    {
        var with = new[] { id, DriverPad.ParentOf(id) };
        lock (_list)
        {
            foreach (var entry in _hidden.Where(h => with.Contains(h, StringComparer.OrdinalIgnoreCase)).ToList()) { Try(() => _hidHide!.RemoveBlockedInstanceId(entry)); _hidden.Remove(entry); }
            SaveState();
        }
    }

    private List<string> ShowXbox()
    {
        lock (_list)
        {
            var shown = _hidden.Where(id => SonyPad.Kind(id) == 0).ToList();
            foreach (var id in shown) { Try(() => _hidHide!.RemoveBlockedInstanceId(id)); _hidden.Remove(id); }
            SaveState();
            return shown;
        }
    }

    // ---------- Windows itself has the real controller ----------

    private readonly bool[] _windowsLacks = new bool[4];
    private long _askedWindows;

    /// <summary>
    /// Windows opens a controller when it connects. One that connected while Windows was not let through to it (an earlier
    /// Sidebar had hidden it) is connected anew, once. Not while a game runs, which could have it: then after the game.
    /// False: it is not there at the moment.
    /// </summary>
    private bool GiveToWindows(int place)
    {
        _windowsLacks[place] = false;
        if (DriverPad.IdOf(place) is not { } id || DriverPad.IsSony((uint)place) || IsOwn(id) || PadLink.Port(id) is not { } port) return true;
        if (PadLink.WindowsHas(port) != false || PadLink.Refused(port)) return true;
        if (GameRuns()) { _windowsLacks[place] = true; return true; }
        DriverPad.LetGo(place);
        if (!PadLink.Renew(port)) return true;
        DriverPad.LookAgain();
        for (var ms = 0; ms < 3000 && DriverPad.Read((uint)place, out _) != 0; ms += 50) { DriverPad.LookNow(); Thread.Sleep(50); }
        Thread.Sleep(300);
        HideRealControllers(); // Windows can give its parts other names than before
        if (PadUsers.Find().Count > 0) TakeFromLaunchers();
        Log.Info($"[controller] {port}: Windows {(PadLink.WindowsHas(port) == false ? "still does not have it" : "has it again")}");
        return string.Equals(DriverPad.IdOf(place), id, StringComparison.OrdinalIgnoreCase); // another place: passed on from there
    }

    /// <summary>For the log: without the real one Windows' own surfaces would have none.</summary>
    private static void TellWindowsHas(int place) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            Thread.Sleep(1500); // it opens it a moment after it came
            if (DriverPad.IdOf(place) is { } id && !DriverPad.IsSony((uint)place))
                Log.Info($"[controller] place {place + 1}: Windows {PadLink.WindowsHas(id) switch { true => "has the real controller", false => "DOES NOT HAVE the real controller", _ => "may have the real controller, it cannot be told" }}");
        }
        catch (Exception ex) { Log.Error("[controller] does Windows have it", ex); }
    });

    private void GiveToWindowsLater()
    {
        if (PanelOpen || Environment.TickCount64 - _askedWindows < 5000) return;
        _askedWindows = Environment.TickCount64;
        for (var place = 0; place < 4; place++)
            if (_virtual[place] is { } pad && _windowsLacks[place] && !GameRuns())
            {
                Neutral(pad);
                pad.SubmitReport();
                _packet[place] = 0;
                GiveToWindows(place);
            }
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

    // A game can have a real controller if both were there before that one was hidden: its virtual one is silent while the game is
    // in front. Only that one, and only until it connects anew (switched off and on, sleep): what a game had open is dead then.
    private readonly ConcurrentDictionary<string, (DateTime Until, DateTime? Connected)> _seenUntil = new(StringComparer.OrdinalIgnoreCase); // when it was hidden, and since when it was connected then (UTC)
    private void WasSeen(string id) => _seenUntil[id] = (DateTime.UtcNow, DriverPad.ConnectedAt(id));
    private readonly bool[] _gameHasReal = new bool[4];
    private long _askedGame;
    private void AskWhatGameHas()
    {
        var now = Environment.TickCount64;
        if (now - _askedGame < 200) return;
        _askedGame = now;
        var front = Native.PidOf(Native.GetForegroundWindow());
        DateTime? started = null;
        if (front != 0 && !_leftAlone && (front == Game() || _keepers.Any(k => k.Pid == front)))
            try { using var p = Process.GetProcessById((int)front); started = p.StartTime.ToUniversalTime(); } catch { } // ended just now
        for (var place = 0; place < 4; place++)
        {
            var has = false;
            if (started is { } since)
            {
                if (DriverPad.IdOf(place) is not { } id) continue; // away for a moment: told when it is back
                has = StillHas(id, since);
            }
            if (has == _gameHasReal[place]) continue;
            _gameHasReal[place] = has;
            Log.Info($"[controller] place {place + 1}: {(has ? "the game in front can have the real controller: the virtual one is silent" : "the virtual controller works again")}");
        }
    }

    /// <summary>A game started then can still have this real controller.</summary>
    private bool StillHas(string id, DateTime startedUtc) => _seenUntil.TryGetValue(id, out var seen) && startedUtc < seen.Until
        && !(seen.Connected is { } then && DriverPad.ConnectedAt(id) is { } last && last != then);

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
        if (RealPad.InXboxMode || !HoldsReal(pid)) return false;
        var all = _leftAlone || _hidHide is null || !_running || _alone.Any(a => a);
        DateTime started;
        try { using var p = Process.GetProcessById((int)pid); started = p.StartTime.ToUniversalTime(); }
        catch { return false; } // ended just now
        // Connected anew since it was hidden (sleep, off and on): the game has only the virtual one, and can keep the focus.
        for (var place = 0; place < 4; place++)
            if (RealPad.Read((uint)place, out _) == 0 && (all || DriverPad.IdOf(place) is not { } id || StillHas(id, started))) return true;
        return false;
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
            if (device.GetProperty<string>(DevicePropertyKey.Device_Parent) is { Length: > 0 } parent && !DriverPad.IsHub(parent)) ids.Add(parent);
        }
    }

    // Controllers that were here once are hidden before they connect: afterwards a game that runs is quicker, and keeps the real one.
    // Not in Xbox mode, and Xbox One and later ones only while a game runs (see above: Windows has to hear them when they connect).
    private static string KnownFile => Path.Combine(AppPaths.DataDir, "known-controllers.txt");
    private static readonly object _knownLock = new();
    private void HideKnown(bool xbox = false, bool game = false)
    {
        try
        {
            string[] known;
            lock (_knownLock)
            {
                var before = Path.Combine(AppPaths.DataDir, "playstation-controllers.txt"); // its name up to 2.5.1
                if (File.Exists(before) && !File.Exists(KnownFile)) File.Move(before, KnownFile);
                known = File.Exists(KnownFile) ? File.ReadAllLines(KnownFile) : [];
            }
            if (known.Length == 0) return;
            var own = known.Where(IsOwn).ToList();
            var later = game ? new() : own.Concat(own.Select(DriverPad.ParentOf).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var there = RealIds().ToHashSet(StringComparer.OrdinalIgnoreCase); // connected already: Add sees to it that nobody keeps them
            lock (_list)
            {
                if (xbox && (!_running || _xbox || _leftAlone || RealPad.InXboxMode)) return;
                var blocked = _hidHide!.BlockedInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var id in known.Where(l => (SonyPad.Kind(l) > 0 || xbox && !later.Contains(l)) && !blocked.Contains(l) && !there.Contains(l)))
                {
                    _hidHide.AddBlockedInstanceId(id);
                    _hidden.Add(id);
                }
                _hidHide.IsActive = true;
                SaveState();
            }
        }
        catch (Exception ex) { Log.Error("[controller] known controllers", ex); }
    }

    private static void Remember(params string?[] ids)
    {
        try
        {
            lock (_knownLock)
            {
                var known = File.Exists(KnownFile) ? File.ReadAllLines(KnownFile).ToList() : new();
                var more = ids.OfType<string>().Except(known, StringComparer.OrdinalIgnoreCase).ToList();
                if (more.Count > 0) File.WriteAllLines(KnownFile, known.Concat(more).TakeLast(60));
            }
        }
        catch (Exception ex) { Log.Error("[controller] known controllers", ex); }
    }

    private bool _gameKnown;
    private long _askedKnown;
    private int _hidingKnown;
    /// <summary>A game started or ended: known controllers that are away are hidden for as long as it runs. Not on the thread that passes on.</summary>
    private void KnownForGame()
    {
        if (Environment.TickCount64 - _askedKnown < 1000) return;
        _askedKnown = Environment.TickCount64;
        var game = !_leftAlone && !_xbox && !_first && Game() != 0;
        if (game == _gameKnown || Interlocked.Exchange(ref _hidingKnown, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (game) HideKnown(xbox: true, game: true);
                else if (!_xbox && !_leftAlone && GameRuns()) { _askedKnown = Environment.TickCount64 + 4000; return; } // not quite ended
                else ShowAbsent();
                _gameKnown = game && !_xbox;
            }
            catch (Exception ex) { Log.Error("[controller] known controllers", ex); }
            finally { Interlocked.Exchange(ref _hidingKnown, 0); }
        });
    }

    /// <summary>Hides every real controller that is there; true if there was one that had not been hidden.</summary>
    private bool HideRealControllers(bool sonyOnly = false)
    {
        var added = false;
        var ids = RealIds(); // asking Windows takes a moment: not within the lock
        lock (_list)
        {
            var blocked = _hidHide!.BlockedInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (sonyOnly && SonyPad.Kind(id) == 0) continue;
                if (blocked.Contains(id)) continue; // hidden already, or the user's own entry
                _hidHide.AddBlockedInstanceId(id);
                WasSeen(id);
                _hidden.Add(id);
                Remember(id);
                added = true;
            }
            if (added) SaveState();
        }
        return added;
    }

    // What Sidebar added to HidHide, so a later start (after a crash) or the uninstall takes it out again.
    private void SaveState()
    {
        lock (_list) File.WriteAllLines(StateFile, _hidden.Concat(_allowed.Select(a => "app:" + a)).Append(_wasActive ? "" : "deactivate"));
    }

    private void Loop()
    {
        timeBeginPeriod(1);
        try
        {
            var wasOpen = new bool[4];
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
                var mine = PanelOpen && !GameBarWatch.Open || CursorOn && !GameBarWatch.TakesController;
                PadKeys.Quiet = mine && !_leftAlone;
                AskWhatGameHas();
                KnownForGame();
                var any = !_leftAlone;
                for (var place = 0; place < 4; place++)
                    try
                    {
                        // Left alone are only the Xbox controllers; a PlayStation one may also just be away for a moment.
                        if (_leftAlone && !DriverPad.IsSony((uint)place) && _virtual[place] is null) continue;
                        any = true;
                        var open = mine || _gameHasReal[place];
                        Pass(place, open, wasOpen[place]);
                        wasOpen[place] = open;
                    }
                    catch (Exception ex) { Log.Once("pass", "[controller] passing on failed: " + ex); }
                if (Environment.TickCount64 - _keptPlaces >= 250) { KeepPlaces(); if (!_leftAlone) GiveToWindowsLater(); }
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
            // While a game runs it stays for longer, too: plugged in anew, another program may give it another number first, and the game keeps that.
            else if (now - _missingSince[place] > 5000 && !_gameKnown) Remove(place);
            return;
        }
        if (_missingSince[place] != 0 && _virtual[place] is not null) TellWindowsHas(place);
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
        // The Xbox button opens and shuts the Game Bar. Windows has it from the real controller: told by the virtual one as well,
        // it would open and shut again at once. Not one of a PlayStation controller, which only comes through the virtual one.
        var pressed = (state.Gamepad.wButtons & 0x0400) != 0;
        if (pressed && !_xboxDown[place]) { GameBarWatch.Pressed(); _xboxAlone[place] = !DriverPad.IsSony((uint)place) && XboxButton.IsForGameBar(); }
        _xboxDown[place] = pressed;
        if (XboxButton.WithOthers(state.Gamepad)) _xboxAlone[place] = false; // for Steam, which has shortcuts with it
        var xbox = pressed && !_xboxAlone[place];
        var changed = xbox != _xboxGiven[place];
        _xboxGiven[place] = xbox;
        if (!xbox) state.Gamepad.wButtons &= unchecked((ushort)~0x0400);
        if (open)
        {
            // The game sees nothing pressed. Only the Xbox button goes on: it is Windows' own, and opens the Game Bar at any time.
            if (!wasOpen || changed) { Neutral(pad); pad.SetButtonState(Xbox360Button.Guide, xbox); pad.SubmitReport(); }
            return;
        }
        if (state.dwPacketNumber == _packet[place] && !wasOpen && !changed) return;
        _packet[place] = state.dwPacketNumber;
        Copy(state.Gamepad, pad);
        pad.SubmitReport();
    }

    private void Add(int place)
    {
        try
        {
            // Plugged in while Sidebar runs, and there was a program that takes every new controller at once.
            bool kept;
            var own = DriverPad.IdOf(place) is { } its && IsOwn(its) ? its : null;
            lock (_taking) kept = (HideRealControllers(_leftAlone) | (own is not null && _unparted.TryRemove(own, out _))) && PadUsers.Find().Count > 0 && !LetGo(place);
            if (kept)
            {
                if (own is not null) Show(own);
                _alone[place] = true;
                Log.Info($"[controller] place {place + 1}: a program does not let go of this new controller; it stays as it is");
                return;
            }
            if (!GiveToWindows(place)) return; // comes back in a moment
            var plugged = VirtualPad.PlugIn(pad =>
            {
                pad.AutoSubmitReport = false;
                pad.FeedbackReceived += (_, e) =>
                {
                    Interlocked.Increment(ref _rumbleCommands);
                    _rumbles[place] = (e.LargeMotor | e.SmallMotor) != 0;
                    if (DriverPad.Rumble((uint)place, e.LargeMotor, e.SmallMotor)) Log.Once("rumble", "[controller] rumble from the game reaches the real controller");
                    else Interlocked.Increment(ref _rumbleFailed);
                };
            }, keepFromWindows: !DriverPad.IsSony((uint)place));
            _slot[place] = DriverPad.FreeSlot(VirtualSlots);
            _plugged[place] = plugged;
            _askedGame = 0;
            AskWhatGameHas();
            _virtual[place] = plugged.Pad;
            _packet[place] = 0;
            Neutral(plugged.Pad);
            var path = plugged.Path;
            var first = path is not null && DriverPad.GiveSlot(path, _slot[place], place);
            Log.Info($"[controller] virtual controller for place {place + 1}, games find it in slot {_slot[place] + 1}{(first ? "" : path is null ? " (its device was not found)" : " (its slot could not be set)")}");
            TellWindowsHas(place);
        }
        catch (Exception ex) { Log.Error("[controller] virtual controller could not be added", ex); }
    }

    /// <summary>
    /// Takes a controller away from the programs that have opened it already: plugged out and in by Windows at its USB port, it
    /// is hidden when it comes back. The built-in one of a handheld is only connected anew by PadLink. It is never switched off (CM_Disable_DevNode):
    /// Windows can refuse that halfway, and the controller is gone for everyone afterwards.
    /// </summary>
    private bool LetGo(int place)
    {
        if (DriverPad.IdOf(place) is not { } id) return false;
        var sony = DriverPad.IsSony((uint)place);
        if (TakeFromLaunchers()) return true;
        if (Handheld.Is && DriverPad.Count < 2 && !sony || IsOwn(id)) return false; // the built-in one, and Xbox One and later: nothing is ever done to these
        foreach (var (name, take) in new (string, Func<string, bool>)[] { ("plugged out and in", PluggedOutAndIn) })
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


    private readonly bool[] _rumbles = new bool[4];
    private void Remove(int place)
    {
        if (_virtual[place] is null) return;
        _virtual[place] = null;
        _missingSince[place] = _notBefore[place] = 0;
        _plugged[place]?.Dispose();
        _plugged[place] = null;
        if (_rumbles[place]) DriverPad.Rumble((uint)place, 0, 0); // the game cannot stop it any more
        _rumbles[place] = false;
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
            List<string> shown;
            lock (_list) shown = _hidden.ToList();
            if (_hidHide is not null)
            {
                lock (_list) foreach (var id in _hidden) Try(() => _hidHide.RemoveBlockedInstanceId(id));
                foreach (var app in _allowed) Try(() => _hidHide.RemoveApplicationPath(app));
                PadRights.Release();
                if (!_wasActive) _hidHide.IsActive = false;
            }
            lock (_list) _hidden.Clear();
            _allowed.Clear();
            if (File.Exists(StateFile)) File.Delete(StateFile);
            if (!SessionEnds) PadLink.GiveBack(shown, wait: false);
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
            PadRights.Release();
            if (lines.Count > 0 && HidHideInstalled())
            {
                var hh = HidHide();
                foreach (var line in lines)
                {
                    if (line == "deactivate") Try(() => hh.IsActive = false);
                    else if (line.StartsWith("app:")) Try(() => hh.RemoveApplicationPath(line[4..]));
                    else Try(() => hh.RemoveBlockedInstanceId(line));
                }
                PadLink.GiveBack(lines.Where(l => l != "deactivate" && !l.StartsWith("app:")), wait: false);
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
        _arrivals?.Dispose();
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
