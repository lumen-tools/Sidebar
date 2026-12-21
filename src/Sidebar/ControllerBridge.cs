using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Nefarius.Drivers.HidHide;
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
    public static void Restore() => ShowAgainAfterCrash();

    // Installed = in Windows' app list (a driver's service key stays after an uninstall until the next restart).
    public static bool HidHideInstalled() => AppListed("HidHide");
    public static bool ViGEmBusInstalled() => AppListed("ViGEm Bus Driver");

    public ControllerBridge()
    {
        ShowAgainAfterCrash();
        if (!HidHideInstalled() || !ViGEmBusInstalled())
        {
            Status = "Needs HidHide and ViGEmBus (Components)";
            Log.Info("[controller] HidHide or ViGEmBus not installed: the game still sees the controller while the panel is out");
            return;
        }
        if (System.Diagnostics.Process.GetProcessesByName("HandheldCompanion").Length > 0)
        {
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
            // Sidebar may look through the cloak (both of its exe names).
            foreach (var exe in new[] { Environment.ProcessPath, UiAccess.MainExe, UiAccess.StarterExe }.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe) && !_hidHide.ApplicationPaths.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    _hidHide.AddApplicationPath(exe);
                    _allowed.Add(exe);
                }
            _wasActive = _hidHide.IsActive;
            HideRealControllers();
            _hidHide.IsActive = true;
            _client = new ViGEmClient();
            SystemEvents.PowerModeChanged += OnPower;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.ControllerBridge", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            Log.Info($"[controller] real controllers hidden from games ({_hidden.Count} devices), passed on through a virtual Xbox controller");
        }
        catch (Exception ex)
        {
            Status = "Controller bridge could not start";
            Log.Error("[controller] bridge could not start", ex);
            ShowAgain();
        }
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
                var open = PanelOpen;
                for (var slot = 0; slot < 4; slot++)
                {
                    if (IsVirtual(slot)) continue;
                    if (Native.XInputGetState((uint)slot, out var state) != 0)
                    {
                        if (_virtual[slot] is { } gone) Remove(slot, gone);
                        _knownReal.Remove(slot);
                        continue;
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
        try
        {
            HideRealControllers(); // a controller plugged in after Sidebar started
            _knownReal.Add(realSlot);
            var pad = _client!.CreateXbox360Controller();
            pad.AutoSubmitReport = false;
            var rumbleTo = new[] { realSlot }; // the real controller's slot (it can change, see FirstSlot)
            pad.FeedbackReceived += (_, e) =>
            {
                // Rumble from the game goes to the real controller.
                var v = new Native.XINPUT_VIBRATION { wLeftMotorSpeed = (ushort)(e.LargeMotor * 257), wRightMotorSpeed = (ushort)(e.SmallMotor * 257) };
                Native.XInputSetState((uint)rumbleTo[0], ref v);
            };
            _lastPlug = DateTime.UtcNow;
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
                _lastPlug = DateTime.UtcNow;
                throw;
            }
            _lastPlug = DateTime.UtcNow;
            var known = false;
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
            if (!known && falseError)
            {
                // Cannot be unplugged after a false error (ViGEm takes it for not plugged in): it stays and counts as
                // the virtual controller, so no second one is plugged in.
                Log.Info("[controller] virtual controller plugged in, its slot unknown: kept (no second one)");
                return pad;
            }
            if (!known)
            {
                // Without its slot the virtual controller would be taken for a real one (and copied again).
                pad.Disconnect();
                Log.Info("[controller] virtual controller got no XInput slot: removed");
                return null;
            }
            var virtualSlot = -1;
            try { virtualSlot = pad.UserIndex; } catch { lock (VirtualSlots) virtualSlot = VirtualSlots.Count > 0 ? VirtualSlots.Max() : -1; }
            Log.Info($"[controller] virtual controller (slot {virtualSlot + 1}) for the real one in slot {realSlot + 1}");
            if (virtualSlot > realSlot && !falseError)
            {
                var moved = FirstSlot(pad, realSlot);
                if (moved is int newReal) { rumbleTo[0] = newReal; _movedTo = newReal; }
            }
            return pad;
        }
        catch (Exception ex) { Log.Error("[controller] virtual controller could not be added", ex); return null; }
    }

    private int? _movedTo; // set by Add when the real controller came back in another slot

    /// <summary>
    /// Many games only read the first controller slot. Windows gives slots in the order controllers arrive, so the
    /// virtual controller lands behind the real one, which the games no longer see: they get no input at all. As in
    /// Handheld Companion, the real controller is switched off for a moment, the virtual one plugged in again (it
    /// takes the first free slot) and the real one switched on again (it takes the next one). Returns the real
    /// controller's new slot, or null if that did not work (then everything stays as it was).
    /// </summary>
    private int? FirstSlot(IXbox360Controller pad, int realSlot)
    {
        var real = new List<PnPDevice>();
        for (var i = 0; Devcon.FindByInterfaceGuid(XusbInterface, out PnPDevice device, i); i++)
            if (!device.IsVirtual()) real.Add(device);
        if (real.Count == 0) return null;
        var disabled = new List<PnPDevice>();
        try
        {
            lock (VirtualSlots) VirtualSlots.Clear();
            pad.Disconnect();
            foreach (var d in real)
            {
                try { d.Disable(); disabled.Add(d); }
                catch (Exception ex) { Log.Error($"[controller] {d.InstanceId} could not be switched off", ex); }
            }
            // Wait until the real controller's slot is free.
            for (var i = 0; i < 40 && (ConnectedSlots() & (1 << realSlot)) != 0; i++) Thread.Sleep(50);
            pad.Connect();
            var vslot = -1;
            for (var i = 0; i < 40 && vslot < 0; i++)
            {
                try { vslot = pad.UserIndex; } catch { Thread.Sleep(50); }
            }
            if (vslot >= 0) lock (VirtualSlots) VirtualSlots.Add(vslot);
            var before = ConnectedSlots();
            foreach (var d in disabled)
                try { d.Enable(); } catch (Exception ex) { Log.Error($"[controller] {d.InstanceId} could not be switched on again", ex); }
            disabled.Clear();
            // The real controller's new slot: the one that appears now.
            for (var i = 0; i < 60; i++)
            {
                var added = ConnectedSlots() & ~before;
                if (vslot >= 0) added &= ~(1 << vslot);
                if (added != 0)
                {
                    var slot = System.Numerics.BitOperations.TrailingZeroCount(added);
                    Log.Info($"[controller] virtual controller now in slot {vslot + 1} (games read it first), real one in slot {slot + 1}");
                    return slot;
                }
                Thread.Sleep(50);
            }
            Log.Info($"[controller] virtual controller now in slot {vslot + 1}; the real one did not come back in time");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("[controller] virtual controller could not be moved to the first slot", ex);
            foreach (var d in disabled) try { d.Enable(); } catch { }
            try { lock (VirtualSlots) VirtualSlots.Add(pad.UserIndex); } catch { }
            return null;
        }
    }

    private static int ConnectedSlots()
    {
        var mask = 0;
        for (var i = 0; i < 4; i++) if (Native.XInputGetState((uint)i, out _) == 0) mask |= 1 << i;
        return mask;
    }

    private void Remove(int slot, IXbox360Controller pad)
    {
        try { lock (VirtualSlots) VirtualSlots.Remove(pad.UserIndex); } catch { }
        try { pad.Disconnect(); } catch { }
        _virtual[slot] = null;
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
