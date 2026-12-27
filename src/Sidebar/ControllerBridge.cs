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
/// controller is hidden from every program but Sidebar (HidHide), and Sidebar passes its input on to a virtual Xbox
/// controller (ViGEmBus) that the games use. While the panel is out, the virtual controller reports nothing pressed
/// and the panel alone gets the input; the game keeps running.
///
/// Needs both drivers (HidHide and ViGEmBus, installed by the user from their official pages). The real controller is
/// hidden when Sidebar starts, before a game opens it (a controller a game has already opened stays open for it).
/// When Sidebar ends it is shown again; after a crash, the next start shows it again first. Not started while Handheld
/// Companion runs (both would handle the same controller).
/// </summary>
internal sealed class ControllerBridge : IDisposable
{
    // XInput (XUSB) devices and HID devices.
    private static readonly Guid XusbInterface = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");
    private static readonly Guid HidInterface = new("4D1E55B2-F16F-11CF-88CB-001111000030");
    private static string StateFile => Path.Combine(AppPaths.DataDir, "controller-hidden.txt");

    /// <summary>XInput slots of the virtual controllers (the panel and the bridge read only the real ones).</summary>
    private static readonly HashSet<int> VirtualSlots = new();
    public static bool IsVirtual(int slot) { lock (VirtualSlots) return VirtualSlots.Contains(slot); }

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

    /// <summary>A connected real (not virtual) controller's slot other than <paramref name="not"/>, or null.</summary>
    private static int? RealSlot(int not)
    {
        for (var i = 0; i < 4; i++)
            if (i != not && !IsVirtual(i) && Native.XInputGetState((uint)i, out _) == 0) return i;
        return null;
    }

    public string Status { get; private set; } = "";

    private readonly HidHideControlService? _hidHide;
    private readonly List<string> _hidden = new();
    private readonly List<string> _allowed = new();
    private DateTime _lastPlug = DateTime.MinValue;       // when the last virtual controller was plugged in
    private readonly HashSet<int> _knownReal = new();     // slots already known as real controllers
    private bool _wasActive;
    private ViGEmClient? _client;
    private readonly IXbox360Controller?[] _virtual = new IXbox360Controller?[4];
    private readonly uint[] _packet = new uint[4];
    private readonly Thread? _thread;
    private volatile bool _running = true;
    private volatile bool _suspended;

    /// <summary>Uninstall: shows the controllers again that a Sidebar left hidden.</summary>
    public static void Restore() { ShowAgainAfterCrash(); XboxCursor.Restore(); }

    // Installed = in Windows' app list (a driver's service key stays after an uninstall until the next restart).
    public static bool HidHideInstalled() => AppListed("HidHide");
    public static bool ViGEmBusInstalled() => AppListed("ViGEm Bus Driver");

    private static string UpdateMarker => Path.Combine(AppPaths.DataDir, "controllers-stay-hidden");

    /// <summary>The setup ends Sidebar for an update: a program that runs meanwhile (Steam) would take the controller if it were shown.</summary>
    public static void StayHiddenForUpdate()
    {
        try { File.WriteAllText(UpdateMarker, ""); } catch (Exception ex) { Log.Error("[controller] update", ex); }
    }

    private static bool Updating()
    {
        try
        {
            var marker = new FileInfo(UpdateMarker);
            if (!marker.Exists) return false;
            var fresh = DateTime.UtcNow - marker.LastWriteTimeUtc < TimeSpan.FromMinutes(1);
            marker.Delete();
            return fresh;
        }
        catch { return false; }
    }

    /// <summary>No Sidebar took over after an update: the controllers are shown again.</summary>
    public static void Release() => ShowAgainAfterCrash();

    /// <summary>What an earlier Sidebar left hidden (an update, or it did not end cleanly) becomes this one's, without showing it in between.</summary>
    private bool TakeOver()
    {
        if (!File.Exists(StateFile)) return false;
        var lines = File.ReadAllLines(StateFile).Where(l => l.Length > 0).ToList();
        var blocked = _hidHide!.BlockedInstanceIds.ToList();
        var apps = _hidHide.ApplicationPaths.ToList();
        foreach (var line in lines)
        {
            if (line == "deactivate") continue;
            if (line.StartsWith("app:")) { if (apps.Contains(line[4..], StringComparer.OrdinalIgnoreCase)) _allowed.Add(line[4..]); }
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
        if (System.Diagnostics.Process.GetProcessesByName("HandheldCompanion").Length > 0)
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
            // Sidebar may look through the cloak (both of its exe names).
            foreach (var exe in new[] { Environment.ProcessPath, UiAccess.MainExe, UiAccess.StarterExe }.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe) && !_hidHide.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    _hidHide.AddApplicationPath(exe);
                    _allowed.Add(exe);
                }
            if (!tookOver) _wasActive = _hidHide.IsActive;
            _xboxMode = RealPad.InXboxMode;
            if (!_xboxMode && _hidden.Count == 0) NoteSteam(); // not hidden until now
            _leftAlone = !_xboxMode && _steam is not null;
            _lastText = LeftAloneText;
            if (_leftAlone)
            {
                foreach (var id in _hidden) Try(() => _hidHide.RemoveBlockedInstanceId(id));
                _hidden.Clear();
            }
            if (_xboxMode) AllowForXboxMode();
            HideRealControllers();
            _hidHide.IsActive = true;
            Interlocked.Exchange(ref _hiddenSince, DateTime.UtcNow.Ticks);
            _client = new ViGEmClient();
            SystemEvents.PowerModeChanged += OnPower;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.ControllerBridge", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            Log.Info(_leftAlone || _xboxMode ? LeftAloneText : $"[controller] real controllers hidden from games ({_hidden.Count} devices), passed on through a virtual Xbox controller");
        }
        catch (Exception ex)
        {
            Status = "Controller bridge could not start";
            Log.Error("[controller] bridge could not start", ex);
            ShowAgain();
        }
    }

    private const string XboxModeText = "[controller] Xbox mode: games get the virtual controller, Steam and Windows' own surfaces keep the real one";
    private const string SteamText = "[controller] desktop: Steam has had the real controller since before; until it is started anew, everything keeps the real one and no virtual one is added";
    private string LeftAloneText => _xboxMode ? XboxModeText : SteamText;
    private volatile bool _xboxMode;
    private volatile bool _leftAlone; // nothing hidden, no virtual controller: Xbox mode, or a Steam that has the real one

    // A Steam that ran while the real controller could be seen keeps it. A virtual one beside it would be a second
    // controller for Steam: every press counted twice.
    private System.Diagnostics.Process? _steam;
    private string _lastText = "";

    private void NoteSteam()
    {
        _steam?.Dispose();
        _steam = null;
        var pads = 0;
        for (var i = 0; Devcon.FindByInterfaceGuid(XusbInterface, out PnPDevice device, i); i++) if (!device.IsVirtual()) pads++;
        if (pads == 0) return;
        _steam = SteamInput.Steam();
    }

    private long _hiddenSince = DateTime.MaxValue.Ticks; // UTC

    /// <summary>
    /// A program that was running before the controller was hidden keeps the one it had open; in Xbox mode and without HidHide nothing is hidden.
    /// </summary>
    public bool VisibleToProgramFrom(DateTime startedUtc) =>
        _leftAlone || RealPad.InXboxMode || _hidHide is null || startedUtc.Ticks < Interlocked.Read(ref _hiddenSince);

    /// <summary>A real controller is there, and this program gets its input whatever Sidebar does (in Xbox mode PadFocus keeps it away).</summary>
    public bool Reaches(uint pid)
    {
        if (RealPad.InXboxMode) return false;
        var connected = false;
        for (var slot = 0; slot < 4 && !connected; slot++) connected = !IsVirtual(slot) && RealPad.Read((uint)slot, out _) == 0;
        if (!connected) return false;
        var started = DateTime.MaxValue;
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); started = p.StartTime.ToUniversalTime(); } catch { }
        return VisibleToProgramFrom(started);
    }

    /// <summary>
    /// In Xbox mode Windows gives a controller's input only to the program in front, but Sidebar reads it through raw input
    /// (RawPad). So a game gets the virtual controller there, too. Steam (often the home app, running long before Sidebar)
    /// and Windows' own surfaces keep the real one, and while they are in front the virtual one reports nothing: no press
    /// counts twice. Only the Xbox part (XUSB) is hidden: Sidebar reads the HID part. Windows plugs the real one out and in
    /// again once, as Handheld Companion does it: a game that has it open loses it, and the virtual one gets the first place.
    /// </summary>
    private void CheckMode()
    {
        var xbox = RealPad.InXboxMode;
        var changed = xbox != _xboxMode;
        if (changed)
        {
            _xboxMode = xbox;
            if (!xbox) NoteSteam();
        }
        if (_steam is { HasExited: true }) { _steam.Dispose(); _steam = null; }
        var leave = !xbox && _steam is not null;
        if (leave == _leftAlone && !changed)
        {
            if (leave && _lastText != LeftAloneText) { _lastText = LeftAloneText; Log.Info(LeftAloneText); }
            return;
        }
        for (var slot = 0; slot < 4; slot++) if (_virtual[slot] is { } pad) Remove(slot, pad);
        _knownReal.Clear();
        _leftAlone = leave;
        _pluggedAgain = false;
        foreach (var id in _hidden) Try(() => _hidHide!.RemoveBlockedInstanceId(id));
        _hidden.Clear();
        if (xbox) AllowForXboxMode();
        HideRealControllers();
        Interlocked.Exchange(ref _hiddenSince, DateTime.UtcNow.Ticks);
        _lastText = LeftAloneText;
        Log.Info(leave || xbox ? LeftAloneText : $"[controller] desktop: real controllers hidden from games ({_hidden.Count} devices), passed on through a virtual Xbox controller");
    }

    /// <summary>Steam and the maker's own software (Legion Space) go on with the real controller in Xbox mode.</summary>
    private void AllowForXboxMode()
    {
        foreach (var name in new[] { "steam", "LegionSpace", "LegionGoQuickSettings", "LSDaemon" })
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                using (p)
                    try
                    {
                        if (p.MainModule?.FileName is not { } exe || _hidHide!.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase)) continue;
                        _hidHide.AddApplicationPath(exe);
                        _allowed.Add(exe);
                        Log.Info($"[controller] {Path.GetFileName(exe)} keeps the real controller");
                    }
                    catch { } // not ours to see
        try // a Steam that is started later
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamExe") is string s && Path.GetFullPath(s) is var exe && File.Exists(exe) && !_hidHide!.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase))
            {
                _hidHide.AddApplicationPath(exe);
                _allowed.Add(exe);
            }
        }
        catch (Exception ex) { Log.Info("[controller] Steam could not be allowed: " + ex.Message); }
        AllowWindowsSurfaces();
    }

    private uint _frontPid;
    private long _frontAsked;
    private bool _frontHasReal;

    /// <summary>The program in front uses the real controller itself: the virtual one reports nothing meanwhile.</summary>
    private bool FrontHasReal()
    {
        var pid = Native.PidOf(Native.GetForegroundWindow());
        var now = Environment.TickCount64;
        if (pid == _frontPid && now - _frontAsked < 1000) return _frontHasReal;
        (_frontPid, _frontAsked) = (pid, now);
        if (pid == 0) return _frontHasReal = true;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            _frontHasReal = p.ProcessName.ToLowerInvariant() is "steam" or "steamwebhelper" or "explorer" or "shellhost" or "gamebar" or "xboxgamebarwidgets"
                or "applicationframehost" or "legionspace" or "legiongoquicksettings" || HoldsReal(pid);
        }
        catch { _frontHasReal = false; }
        return _frontHasReal;
    }

    /// <summary>Xbox mode: this program ran before the real controller was hidden and still has it open.</summary>
    public bool HoldsReal(uint pid)
    {
        if (_hidHide is null || !_running || _hidden.Count == 0) return true;
        if (_pluggedAgain) return false; // whatever was open is closed since
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); return p.StartTime.ToUniversalTime().Ticks < Interlocked.Read(ref _hiddenSince); }
        catch { return false; }
    }

    private bool _surfacesAllowed;

    /// <summary>
    /// The Game Bar and Windows' task view take no input from a virtual controller of ViGEmBus (known from Handheld
    /// Companion too), so they may see the real one: they use it only while they are open themselves. Allowed after the
    /// first virtual controller is plugged in: a program that has the real one open keeps it from being switched off.
    /// </summary>
    private void AllowWindowsSurfaces()
    {
        if (_surfacesAllowed || _hidHide is null) return;
        _surfacesAllowed = true;
        try
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var programs = new List<string> { Path.Combine(windows, "explorer.exe"), Path.Combine(windows, "System32", "ShellHost.exe") };
            // The Game Bar is a Store app: its folder has the version in its name.
            using (var packages = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                foreach (var name in packages?.GetSubKeyNames().Where(n => n.StartsWith("Microsoft.XboxGamingOverlay_", StringComparison.OrdinalIgnoreCase)) ?? [])
                {
                    using var package = packages!.OpenSubKey(name);
                    if (package?.GetValue("PackageRootFolder") is not string folder) continue;
                    foreach (var exe in new[] { "GameBar.exe", "XboxGameBarWidgets.exe" }) programs.Add(Path.Combine(folder, exe));
                }
            var allowed = new List<string>();
            foreach (var exe in programs.Where(File.Exists))
            {
                if (_hidHide.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase)) continue;
                try { _hidHide.AddApplicationPath(exe); _allowed.Add(exe); allowed.Add(Path.GetFileName(exe)); }
                catch (Exception ex) { Log.Error($"[controller] {exe} could not be allowed", ex); }
            }
            SaveState();
            Log.Info($"[controller] Windows' own surfaces see the real controller: {string.Join(", ", allowed)}");
        }
        catch (Exception ex) { Log.Error("[controller] Windows' own surfaces could not be allowed", ex); }
    }

    /// <summary>Every real (not virtual) XInput or XInput-over-HID device is added to HidHide's list.</summary>
    private void HideRealControllers()
    {
        // The device and its parent (the USB/Bluetooth node), as Handheld Companion does: XInput reads the XUSB node.
        var ids = new List<string>();
        var pads = 0;
        void Take(PnPDevice device)
        {
            if (device.IsVirtual()) return;
            if (_leftAlone) return;
            if (_xboxMode && device.InstanceId.StartsWith("HID", StringComparison.OrdinalIgnoreCase)) return;
            ids.Add(device.InstanceId);
            if (device.GetProperty<string>(DevicePropertyKey.Device_Parent) is { Length: > 0 } parent) ids.Add(parent);
        }
        for (var i = 0; Devcon.FindByInterfaceGuid(XusbInterface, out PnPDevice device, i); i++)
            if (!device.IsVirtual()) { pads++; Take(device); }
        for (var i = 0; Devcon.FindByInterfaceGuid(HidInterface, out PnPDevice device, i); i++)
            if (device.InstanceId.Contains("IG_", StringComparison.OrdinalIgnoreCase)) Take(device);
        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_hidHide!.BlockedInstanceIds.Contains(id, StringComparer.OrdinalIgnoreCase)) continue; // the user's own entry
            _hidHide.AddBlockedInstanceId(id);
            _hidden.Add(id);
        }
        SaveState();
        if (pads != _realPads) Log.Info($"[controller] {pads} real controller(s) found, {_hidden.Count} device entries hidden");
        _realPads = pads;
    }

    // Real controllers (XInput devices that are not virtual): never more virtual controllers than these. A controller
    // Windows lists in a slot without a real one behind it (a virtual one whose slot was not known yet, one left over
    // by a failed plug-in) was copied again and again: a second, third, fourth controller.
    private volatile int _realPads;
    private DateTime _lastScan;
    private readonly PadShortcut[] _shortcut = [new(), new(), new(), new()];
    private int VirtualCount() { var n = 0; for (var i = 0; i < 4; i++) if (_virtual[i] is not null) n++; return n; }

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
                try { CheckMode(); } catch (Exception ex) { Log.Error("[controller] change of mode failed", ex); }
                if (_leftAlone) { Thread.Sleep(100); continue; }
                var open = PanelOpen || CursorOn || _xboxMode && FrontHasReal();
                for (var slot = 0; slot < 4; slot++)
                {
                    if (!_xboxMode && IsVirtual(slot)) continue; // in Xbox mode 0 is raw input, not a slot of Windows
                    if (RealPad.Read((uint)slot, out var state) != 0)
                    {
                        if (_virtual[slot] is { } gone) Remove(slot, gone);
                        _knownReal.Remove(slot);
                        continue;
                    }
                    // The real controller came back later than Add waited for it: its virtual controller is still kept
                    // under the slot that is the virtual one's own by now.
                    if (_virtual[slot] is null)
                        for (var k = 0; k < 4; k++)
                            if (k != slot && IsVirtual(k) && _virtual[k] is { } waiting)
                            {
                                _virtual[k] = null;
                                _virtual[slot] = waiting;
                                _knownReal.Remove(k);
                                _knownReal.Add(slot);
                                _packet[slot] = 0;
                                Log.Info($"[controller] the real controller is back in slot {slot + 1}");
                                break;
                            }
                    // A controller that showed up just after a virtual one was plugged in is most likely that
                    // virtual one, still without its reported slot: never copied (it would become a second, third ...
                    // virtual controller for the same real one).
                    if (_virtual[slot] is null && DateTime.UtcNow - _lastPlug < TimeSpan.FromSeconds(3) && !_knownReal.Contains(slot)) continue;
                    if (_virtual[slot] is null && VirtualCount() >= _realPads)
                    {
                        // Perhaps a real controller just turned on: the device list is checked again (every 2 s at most).
                        if (DateTime.UtcNow - _lastScan < TimeSpan.FromSeconds(2)) continue;
                        _lastScan = DateTime.UtcNow;
                        try { HideRealControllers(); } catch (Exception ex) { Log.Error("[controller] device check failed", ex); }
                        if (VirtualCount() >= _realPads) continue;
                    }
                    var pad = _virtual[slot] ??= Add(slot);
                    if (pad is null) continue;
                    if (_movedTo is int to)
                    {
                        // The real controller came back in another slot (the virtual one took the first): its
                        // virtual controller now belongs to that slot.
                        _movedTo = null;
                        if (to != slot)
                        {
                            _virtual[slot] = null;
                            _virtual[to] = pad;
                            _knownReal.Remove(slot);
                            _knownReal.Add(to);
                            _packet[to] = 0;
                            continue;
                        }
                    }
                    var seen = PadChord.Buttons(state.Gamepad.wButtons, state.Gamepad.bLeftTrigger, state.Gamepad.bRightTrigger);
                    var kept = seen & ~_shortcut[slot].ForGame(seen, ControllerService.Shortcut, open);
                    state.Gamepad.wButtons &= (ushort)~kept;
                    if ((kept & PadChord.LeftTrigger) != 0) state.Gamepad.bLeftTrigger = 0;
                    if ((kept & PadChord.RightTrigger) != 0) state.Gamepad.bRightTrigger = 0;
                    if (open)
                    {
                        if (!wasOpen) { Neutral(pad); pad.SubmitReport(); } // once: the game sees nothing pressed
                        continue;
                    }
                    if (state.dwPacketNumber == _packet[slot] && wasOpen == open) continue;
                    _packet[slot] = state.dwPacketNumber;
                    Copy(state.Gamepad, pad);
                    pad.SubmitReport();
                }
                wasOpen = open;
                Thread.Sleep(1);
            }
        }
        catch (Exception ex) { Log.Error("[controller] bridge stopped", ex); }
        finally { timeEndPeriod(1); }
    }

    private IXbox360Controller? Add(int realSlot)
    {
        var switchedOff = new List<PnPDevice>(); // real controllers switched off for a moment (always switched on again)
        try
        {
            HideRealControllers(); // a controller plugged in after Sidebar started
            _knownReal.Add(realSlot);
            var pad = _client!.CreateXbox360Controller();
            pad.AutoSubmitReport = false;
            var rumbleTo = new[] { realSlot }; // the real controller's slot (it can change, see SwitchRealOff)
            var ready = new[] { !_xboxMode }; // plugged in again: only once it is clear which slot is the virtual one's
            pad.FeedbackReceived += (_, e) =>
            {
                if (!Volatile.Read(ref ready[0])) return;
                // Rumble from the game goes to the real controller.
                Interlocked.Increment(ref _rumbleCommands);
                var v = new Native.XINPUT_VIBRATION { wLeftMotorSpeed = (ushort)(e.LargeMotor * 257), wRightMotorSpeed = (ushort)(e.SmallMotor * 257) };
                // Plugged in again, the real one has another slot and the virtual one may have its old one: sent there, it
                // would come back here again and again.
                if (rumbleTo[0] < 0 || IsVirtual(rumbleTo[0])) rumbleTo[0] = RealSlot(-1) ?? -1;
                if (rumbleTo[0] < 0) { Interlocked.Increment(ref _rumbleFailed); return; }
                var result = Native.XInputSetState((uint)rumbleTo[0], ref v);
                if (result != 0)
                {
                    // The real controller is not where it was (it reconnected in another slot): found again and sent there.
                    var other = RealSlot(rumbleTo[0]);
                    if (other is int to && Native.XInputSetState((uint)to, ref v) == 0)
                    {
                        Log.Info($"[controller] rumble: the real controller moved from slot {rumbleTo[0] + 1} to {to + 1}, sent there");
                        rumbleTo[0] = to;
                        result = 0;
                    }
                }
                if (result != 0) { Interlocked.Increment(ref _rumbleFailed); Log.Once("rumble-fail", $"[controller] rumble could not be sent to slot {rumbleTo[0] + 1} (0x{result:X}), logged once"); }
                else
                {
                    Log.Clear("rumble-fail");
                    Log.Once("rumble", $"[controller] rumble from the game reaches the real controller (slot {rumbleTo[0] + 1})");
                }
            };
            _lastPlug = DateTime.UtcNow;
            // Windows gives the first free slot. If the real controller holds an earlier one, the virtual controller
            // would land behind it, where games that read only the first slot never look: the real controller is
            // switched off while the virtual one is plugged in, and switched on again right after.
            var firstFree = System.Numerics.BitOperations.TrailingZeroCount(~ConnectedSlots());
            // Never on a handheld: its built-in controller gives no input after that until the maker's software sets it up
            // again (Legion Go S).
            if (_xboxMode) { if (!_pluggedAgain) PlugAgain(); }
            else if (firstFree > realSlot && !Handheld.Is) switchedOff = SwitchRealOff(realSlot);
            var before = ConnectedSlots();
            var falseError = false;
            try { pad.Connect(); }
            catch (System.ComponentModel.Win32Exception w) when (w.NativeErrorCode == 0)
            {
                // ViGEmBus reports success as an error ("Der Vorgang wurde erfolgreich beendet"): the controller IS
                // plugged in. Taken as plugged in; treated as a failure, a second one was plugged in right after.
                Log.Info("[controller] ViGEmBus reported success as an error: virtual controller kept");
                falseError = true;
            }
            catch
            {
                // ViGEmBus may have plugged it in all the same: unplugged, so no unknown virtual controller stays.
                try { pad.Disconnect(); } catch { }
                SwitchRealOn(switchedOff);
                _lastPlug = DateTime.UtcNow;
                throw;
            }
            _lastPlug = DateTime.UtcNow;
            var virtualSlot = FindSlotOf(pad);
            var known = virtualSlot >= 0;
            if (known) lock (VirtualSlots) VirtualSlots.Add(virtualSlot);
            for (var i = 0; i < 40 && !known; i++)
            {
                try { lock (VirtualSlots) VirtualSlots.Add(pad.UserIndex); known = true; }
                catch
                {
                    // The slot is reported a moment after connecting. After a "success as an error" ViGEm never
                    // reports it: then the slot that newly appeared is the virtual controller's.
                    var added = ConnectedSlots() & ~before;
                    if (falseError && added != 0)
                    {
                        var slot = System.Numerics.BitOperations.TrailingZeroCount(added);
                        lock (VirtualSlots) VirtualSlots.Add(slot);
                        known = true;
                        break;
                    }
                    Thread.Sleep(50);
                }
            }
            _slotOf[pad] = virtualSlot;
            if (known) Volatile.Write(ref ready[0], true);
            if (_xboxMode) SeeThatItIsBack();
            AllowWindowsSurfaces(); // before the real controller is switched on again: that is when they look for it
            if (!known && falseError)
            {
                // Cannot be unplugged after a false error (ViGEm takes it for not plugged in): it stays and counts as
                // the virtual controller, so no second one is plugged in.
                Log.Info("[controller] virtual controller plugged in, its slot unknown: kept (no second one)");
                SwitchRealOn(switchedOff);
                return pad;
            }
            if (!known)
            {
                // Without its slot the virtual controller would be taken for a real one (and copied again).
                pad.Disconnect();
                SwitchRealOn(switchedOff);
                Log.Info("[controller] virtual controller got no XInput slot: removed");
                return null;
            }
            if (virtualSlot < 0) try { virtualSlot = pad.UserIndex; } catch { lock (VirtualSlots) virtualSlot = VirtualSlots.Count > 0 ? VirtualSlots.Max() : -1; }
            _slotOf[pad] = virtualSlot;
            if (switchedOff.Count > 0)
            {
                var newReal = SwitchRealOn(switchedOff, virtualSlot);
                if (newReal is int moved) { rumbleTo[0] = moved; _movedTo = moved; }
                Log.Info($"[controller] virtual controller in slot {virtualSlot + 1} (games read it first), real one now in slot {(newReal is int n ? n + 1 : 0)}");
            }
            else Log.Info($"[controller] virtual controller (slot {virtualSlot + 1}) for the real one in slot {realSlot + 1}");
            _lastPlug = DateTime.UtcNow;
            return pad;
        }
        catch (Exception ex)
        {
            Log.Error("[controller] virtual controller could not be added", ex);
            SwitchRealOn(switchedOff);
            return null;
        }
    }

    private readonly Dictionary<IXbox360Controller, int> _slotOf = new(); // each virtual controller's slot (-1: not found)

    private int? _movedTo; // set by Add when the real controller came back in another slot

    private volatile bool _pluggedAgain;

    /// <summary>Windows plugs the real controllers out and in again. Returns when their place is free (or after 2 s).</summary>
    private void PlugAgain()
    {
        var before = ConnectedSlots();
        foreach (var pad in RealDevices())
        {
            // The Xbox part can be one function of a device: the port belongs to the device itself.
            PnPDevice? at = pad;
            var error = "no USB device";
            var done = false;
            for (var up = 0; up < 4 && at is not null && !done; up++)
            {
                if (at.InstanceId.StartsWith(@"USB\VID", StringComparison.OrdinalIgnoreCase) && !at.InstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                    try { at.ToUsbPnPDevice().CyclePort(); done = true; }
                    catch (Exception ex) { error = ex.Message; }
                if (done) break;
                try { at = at.GetProperty<string>(DevicePropertyKey.Device_Parent) is { Length: > 0 } parent ? PnPDevice.GetDeviceByInstanceId(parent) : null; }
                catch { at = null; }
            }
            _pluggedAgain |= done;
            Log.Info(done ? $"[controller] {pad.InstanceId}: plugged out and in again by Windows" : $"[controller] {pad.InstanceId} could not be plugged out and in ({error}): a program that has it open keeps it");
        }
        if (!_pluggedAgain) return;
        for (var i = 0; i < 80 && (ConnectedSlots() & before) == before && before != 0; i++) Thread.Sleep(25);
    }

    private void SeeThatItIsBack()
    {
        if (!_pluggedAgain) return;
        var since = Environment.TickCount64;
        while (Environment.TickCount64 - since < 8000 && RealDevices().Count == 0) Thread.Sleep(100);
        var back = RealDevices().Count > 0;
        Log.Info(back ? $"[controller] the real controller is back after {Environment.TickCount64 - since} ms" : "[controller] the real controller has not come back within 8 s");
        if (back) RawPad.Watch();
    }

    /// <summary>Switches the real controllers off (their XInput devices) and waits until the slot is free.</summary>
    private List<PnPDevice> SwitchRealOff(int realSlot)
    {
        var off = new List<PnPDevice>();
        try
        {
            foreach (var device in RealDevices())
            {
                // A program can have it open and refuse (error 23): then it stays on, and the virtual controller comes after
                // it. It must not be plugged in anew through its USB port: the controller built into the Legion Go S gives
                // no input after that until Legion Space sets it up again (Handheld Companion sends it those commands).
                try { device.Disable(); off.Add(device); }
                catch (Exception ex) { Log.Info($"[controller] {device.InstanceId} is in use and stays on ({ex.Message})"); }
            }
            if (off.Count > 0)
                for (var i = 0; i < 60 && (ConnectedSlots() & (1 << realSlot)) != 0; i++) Thread.Sleep(50);
        }
        catch (Exception ex) { Log.Error("[controller] real controllers could not be switched off", ex); }
        return off;
    }

    private static List<PnPDevice> RealDevices()
    {
        var found = new List<PnPDevice>();
        for (var i = 0; Devcon.FindByInterfaceGuid(XusbInterface, out PnPDevice device, i); i++)
            if (!device.IsVirtual()) found.Add(device);
        return found;
    }

    /// <summary>
    /// Finds the virtual controller's slot by what it reports: the sticks are moved a little (far inside every dead zone)
    /// and the slot that shows exactly that is the one. -1 if none does.
    /// </summary>
    private static int FindSlotOf(IXbox360Controller pad)
    {
        const short lx = 2311, ly = -1777, rx = 1933;
        var found = -1;
        try
        {
            pad.SetAxisValue(Xbox360Axis.LeftThumbX, lx); pad.SetAxisValue(Xbox360Axis.LeftThumbY, ly); pad.SetAxisValue(Xbox360Axis.RightThumbX, rx);
            for (var i = 0; i < 60 && found < 0; i++)
            {
                pad.SubmitReport();
                Thread.Sleep(25);
                for (var slot = 0; slot < 4 && found < 0; slot++)
                    if (Native.XInputGetState((uint)slot, out var s) == 0 && s.Gamepad.sThumbLX == lx && s.Gamepad.sThumbLY == ly && s.Gamepad.sThumbRX == rx) found = slot;
            }
        }
        catch (Exception ex) { Log.Error("[controller] the virtual controller takes no input", ex); }
        try { Neutral(pad); pad.SubmitReport(); } catch { }
        return found;
    }

    /// <summary>Switches the real controllers on again; returns the real controller's new slot (null if unknown).</summary>
    private static int? SwitchRealOn(List<PnPDevice> off, int virtualSlot = -1)
    {
        if (off.Count == 0) return null;
        var before = ConnectedSlots();
        foreach (var d in off)
            try { d.Enable(); } catch (Exception ex) { Log.Error($"[controller] {d.InstanceId} could not be switched on again", ex); }
        off.Clear(); // switched on: never twice
        for (var i = 0; i < 80; i++)
        {
            var added = ConnectedSlots() & ~before;
            if (virtualSlot >= 0) added &= ~(1 << virtualSlot);
            if (added != 0) return System.Numerics.BitOperations.TrailingZeroCount(added);
            Thread.Sleep(50);
        }
        return null;
    }

    private static int ConnectedSlots()
    {
        var mask = 0;
        for (var i = 0; i < 4; i++) if (Native.XInputGetState((uint)i, out _) == 0) mask |= 1 << i;
        return mask;
    }

    private void Remove(int slot, IXbox360Controller pad)
    {
        _virtual[slot] = null;
        var known = _slotOf.Remove(pad, out var its) && its >= 0;
        try
        {
            if (!known) { its = pad.UserIndex; known = true; }
        }
        catch { }
        var unplugged = false;
        try { pad.Disconnect(); unplugged = true; } catch { }
        if (!unplugged && VirtualCount() == 0)
        {
            // After a "success as an error" ViGEm does not know it as plugged in: closing the connection unplugs it.
            try { _client?.Dispose(); _client = new ViGEmClient(); unplugged = true; }
            catch (Exception ex) { Log.Error("[controller] ViGEmBus connection could not be renewed", ex); }
        }
        if (unplugged && known) lock (VirtualSlots) VirtualSlots.Remove(its);
        Log.Info($"[controller] real controller in slot {slot + 1} gone: virtual one removed");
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
            for (var slot = 0; slot < 4; slot++) if (_virtual[slot] is { } pad) Remove(slot, pad);
            Log.Info("[controller] sleep: virtual controllers unplugged");
        }
        else if (e.Mode == PowerModes.Resume) _suspended = false;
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
                Log.Info("[controller] HidHide entries of an earlier Sidebar taken out again");
            }
            File.Delete(StateFile);
        }
        catch (Exception ex) { Log.Error("[controller] earlier entries could not be removed", ex); }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(500);
        SystemEvents.PowerModeChanged -= OnPower;
        for (var slot = 0; slot < 4; slot++) if (_virtual[slot] is { } pad) Remove(slot, pad);
        try { _client?.Dispose(); } catch { }
        if (_hidHide is not null && Updating())
        {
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
