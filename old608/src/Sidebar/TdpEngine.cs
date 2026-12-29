using System.IO;
using System.Management;
using System.Text.Json;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// The TDP plugin: the power limit of the chip, per game. Windows has no interface for it, every maker has its own.
/// Supported so far: Lenovo handhelds, through the interface their firmware offers Windows (WMI, no driver). The device
/// itself is asked whether it has the interface and which limits it takes; there is no list of models.
/// What was set before (Legion Space's mode and limits) comes back when the plugin is off, and when Sidebar ends.
/// </summary>
internal sealed class TdpEngine : IEngine, IDisposable
{
    public string Name => "tdp";

    /// <summary>What the panel shows: null while the device is still being asked. Own: the limit set on the device itself (Legion Space).</summary>
    public sealed record Support(bool Ok, int Min, int Max, int Own, string Reason);
    public Support? Supported { get; private set; }
    /// <summary>A note for the panel, "" if there is nothing to say.</summary>
    public string Status { get; private set; } = "";
    public event Action? StatusChanged;

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly string _file = Path.Combine(AppPaths.DataDir, "tdp-before.json");
    private bool _on, _changed, _stop;
    private int _watts;
    private long _powerEvent = long.MinValue / 2; // when Windows last woke up or changed between battery and mains

    /// <summary>How the device was before Sidebar changed it, and what Sidebar set. Also in a file, for after a crash.</summary>
    private sealed record Before(int Mode, int Sustained, int Slow, int Fast, int Set);
    private Before? _before;
    private bool _left;    // another power mode was chosen on the device meanwhile: left alone
    private bool _refused; // the device did not take a limit: not tried again until Sidebar starts anew
    private int _corrected, _looks;
    private (int Sustained, int Slow, int Fast)? _taken; // what the device reported right after it took Sidebar's limit
    private long _handled = long.MinValue / 2;           // the change of the power supply that is written to the log
    private byte _line = 255;                            // plugged in (1) or not (0), as last seen
    private long _seen = long.MinValue / 2;              // the change of the power supply after which it was tried anew

    /// <summary>
    /// Plugged in or unplugged (or awake again) a moment ago: Lenovo's firmware and Legion Space then put their own limits
    /// back, more than once and not always so that the device reports it. So Sidebar's is set again for a while in any case.
    /// </summary>
    private bool PowerChanged => Environment.TickCount64 - Interlocked.Read(ref _powerEvent) < 30_000;

    public TdpEngine()
    {
        _thread = new Thread(Work) { IsBackground = true, Name = "Sidebar.Tdp" };
    }

    /// <summary>
    /// Not in the constructor: a second start of Sidebar (Start menu) gets that far too before it hands over to the
    /// running one, and it took the running one's limit for one left behind by a crash.
    /// </summary>
    private void Start()
    {
        if (_started) return;
        _started = true;
        _thread.Start();
        SystemEvents.PowerModeChanged += OnPower;
    }
    private bool _started;

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var watts = int.TryParse(settings.TdpWatts, out var n) ? n : 0;
        lock (_gate)
        {
            if (_on != settings.TdpOn || _watts != watts) (_on, _watts, _changed) = (settings.TdpOn, watts, true);
            else if (_started) return;
        }
        Start();
        _wake.Set();
    }

    /// <summary>The panel opened: the device's own limit is looked at again.</summary>
    public void Look() => _wake.Set();

    private void OnPower(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) return;
        // Windows also reports each percent of the battery this way.
        if (e.Mode == PowerModes.StatusChange && !LineChanged()) return;
        Interlocked.Exchange(ref _powerEvent, Environment.TickCount64);
        _wake.Set();
    }

    private bool LineChanged()
    {
        if (!GetSystemPowerStatus(out var now) || now.Line > 1) return false;
        if (Fake is not null) now.Line = Fake.Line;
        lock (_gate)
        {
            if (now.Line == _line) return false;
            var known = _line <= 1;
            _line = now.Line;
            return known;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct PowerStatus { public byte Line, Battery, Percent, Saver; public int Left, Full; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);

    private void Work()
    {
        LineChanged(); // how it is now
        try { Supported = Find(); }
        catch (Exception ex) { Supported = No("Only supported on Lenovo handhelds"); Log.Info("[tdp] the device could not be asked: " + ex.Message); }
        Log.Info(Supported.Ok ? $"[tdp] Lenovo's interface: {Supported.Min} to {Supported.Max} W" : "[tdp] not available: " + Supported.Reason);
        StatusChanged?.Invoke();
        if (!Supported.Ok) return;
        try { if (File.Exists(_file)) _before = JsonSerializer.Deserialize<Before>(File.ReadAllText(_file)); } catch { }

        while (true)
        {
            bool on, changed, stop; int watts;
            lock (_gate) { (on, watts, changed, stop) = (_on, _watts, _changed, _stop); _changed = false; }
            var (status, before) = (Status, Supported);
            try
            {
                // The device takes less on battery than plugged in, and says so with the same limits it was asked for at the start.
                // It can take a moment until it does, so they are asked for again and again after a change.
                if (Interlocked.Read(ref _powerEvent) is var power && power != _seen) (_seen, _refused) = (power, false);
                ReadLimits();
                // Its own limit can be changed in Legion Space at any time.
                if ((_before?.Sustained ?? Get(Sustained)) is { } now) Supported = Supported with { Own = Math.Clamp(now, Supported.Min, Supported.Max) };
                if (stop || !on) { if (_before is not null) Restore(); _left = false; Status = _refused ? Refused : ""; }
                else if (!_refused) Hold(Math.Clamp(watts > 0 ? watts : Supported.Own, Supported.Min, Supported.Max), changed);
            }
            catch (Exception ex) { Log.Once("tdp", "[tdp] " + ex.Message); }
            if (stop) return;
            if (Status != status || Supported != before) StatusChanged?.Invoke();
            // Legion Space can set its own limits again at any time (its slider, its start, after sleep), so it is looked at.
            _woken = _wake.WaitOne((!on || _refused) && !PowerChanged ? Timeout.Infinite : 1000); // each second: a limit put back by Lenovo is felt in the game
            if (on && LineChanged()) Interlocked.Exchange(ref _powerEvent, Environment.TickCount64); // Windows' message can be late
        }
    }

    private const string Refused = "This device did not take the limit";
    private const int Custom = 255; // the only mode with limits of one's own; 1 to 3 are Lenovo's (quiet, balanced, performance)

    private void Hold(int watts, bool changed)
    {
        if (Mode() is not { } mode) return;
        if (changed) _left = false;
        if (mode != Custom && _before is not null && !changed && !PowerChanged)
        {
            // Chosen on the device (Legion L + Y, Legion Space): that is the user's word, until the mode is custom again.
            if (!_left) { _left = true; Log.Info($"[tdp] mode {mode} was chosen on the device: left alone"); }
            Status = "Off for now: another power mode was chosen on the device";
            return;
        }
        _left = false;
        Status = "";
        var forced = PowerChanged;
        var nudge = false;
        if (mode == Custom && _before is not null && !changed && !forced && _taken is { } taken && taken.Sustained == watts
            && Get(Sustained) == watts && (++_looks % 5 != 0 || Now() == taken)) return; // the two short limits every fifth time
        if (_before is null)
        {
            if (Get(Sustained) is not { } a || Get(Slow) is not { } b || Get(Fast) is not { } c) { Refuse("its limits cannot be read"); return; }
            Remember(new Before(mode, a, b, c, watts));
        }
        else if (forced)
        {
            var since = Interlocked.Read(ref _powerEvent);
            if (_handled != since || mode != Custom || Get(Sustained) != watts)
                Log.Info($"[tdp] {(_line == 0 ? "on battery" : "plugged in")}: device has mode {mode}, {Text(Now())} W, Sidebar's {watts} W set again");
            // The device can still report Sidebar's limit and no longer keep to it; the same value again may then do nothing.
            nudge = _handled != since;
            _handled = since;
        }
        else if (!changed && _corrected++ < 50) Log.Info($"[tdp] limits were {Text(Now())} W (mode {mode}): {watts} W set again");

        if (mode != Custom)
        {
            Call("LENOVO_GAMEZONE_DATA", "SetSmartFanMode", null, ("Data", Custom));
            for (var i = 0; i < 20 && Mode() != Custom; i++) Thread.Sleep(50);
        }
        Remember(_before! with { Set = watts });
        if (nudge) { var other = watts > Supported!.Min ? watts - 1 : watts + 1; Set(other, other, other); Thread.Sleep(200); }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Set(watts, watts, watts);
            Thread.Sleep(200);
            if (Get(Sustained) == watts)
            {
                _taken = Now();
                if (changed) Log.Info($"[tdp] {watts} W");
                return;
            }
        }
        _taken = null;
        if (forced) return; // Lenovo's software sets its own at the same moment: once more in a moment
        Refuse($"asked for {watts} W, it says {Get(Sustained)?.ToString() ?? "nothing"}");
    }

    private static (int Sustained, int Slow, int Fast) Now() => (Get(Sustained) ?? 0, Get(Slow) ?? 0, Get(Fast) ?? 0);
    private static string Text((int Sustained, int Slow, int Fast) w) => $"{w.Sustained}/{w.Slow}/{w.Fast}";

    private void Refuse(string why)
    {
        _refused = true;
        Log.Info("[tdp] " + why + ": as before, not tried again");
        if (_before is not null) Restore();
        Status = Refused;
    }

    private void Restore()
    {
        var before = _before!;
        _before = null;
        _taken = null;
        try
        {
            // Changed by somebody else meanwhile (another mode, Legion Space's own limits): that stays.
            if (Mode() == Custom && (_refused || Get(Sustained) == before.Set))
            {
                Set(before.Sustained, before.Slow, before.Fast);
                if (before.Mode != Custom) Call("LENOVO_GAMEZONE_DATA", "SetSmartFanMode", null, ("Data", before.Mode));
                Log.Info($"[tdp] as before: mode {before.Mode}, {before.Sustained}/{before.Slow}/{before.Fast} W");
            }
        }
        finally { try { File.Delete(_file); } catch { } }
    }

    private void Remember(Before before)
    {
        if (before == _before) return;
        _before = before;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(before)); } catch (Exception ex) { Log.Once("tdp-file", "[tdp] " + ex.Message); }
    }

    // ---------- Lenovo ----------

    // CPU power limits of the custom mode: sustained (SPL), for minutes (SPPT) and for a moment (FPPT).
    private const int Slow = 0x0101FF00, Sustained = 0x0102FF00, Fast = 0x0103FF00;
    private Dictionary<int, (int Min, int Max)> _ranges = new();

    private static Support No(string reason) => new(false, 0, 0, 0, reason);

    private Support Find()
    {
        const string elsewhere = "Only supported on Lenovo handhelds";
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string Bios(string name) => bios?.GetValue(name) as string ?? "";
        if (Fake is null && !Bios("SystemManufacturer").Contains("LENOVO", StringComparison.OrdinalIgnoreCase)) return No(elsewhere);
        // Lenovo's gaming laptops have the same interface. With an external screen a handheld is told by its case or name.
        var named = Bios("SystemVersion") + "|" + Bios("SystemFamily") + "|" + Bios("SystemProductName");
        if (Fake is null && !Handheld.Is && !named.Contains("Legion Go", StringComparison.OrdinalIgnoreCase) && !HandheldCase()) return No(elsewhere);

        const string nothing = "Lenovo's TDP interface was not found on this device";
        try
        {
            _ranges = Ranges();
            if (_ranges.Count != 3 || Mode() is null || Get(Sustained) is null)
            {
                Log.Info($"[tdp] {named}: {_ranges.Count} of 3 limits, mode {Mode()?.ToString() ?? "?"}, limit {Get(Sustained)?.ToString() ?? "?"}");
                return No(nothing);
            }
        }
        catch (Exception ex) { Log.Info($"[tdp] {named}: {ex.Message}"); return No(nothing); }
        var (min, max) = _ranges[Sustained];
        if (!Plausible(_ranges)) { Log.Info($"[tdp] implausible limits: {min} to {max} W"); return No(nothing); }
        return new Support(true, min, max, Math.Clamp(Get(Sustained) ?? min, min, max), "");
    }

    private static Dictionary<int, (int Min, int Max)> Ranges()
    {
        if (Fake is not null) return Fake.Ranges();
        var ranges = new Dictionary<int, (int Min, int Max)>();
        foreach (var o in Query("SELECT * FROM LENOVO_CAPABILITY_DATA_01"))
            using (o)
            {
                var id = Convert.ToInt32(o["IDs"]);
                if (id is Slow or Sustained or Fast)
                    ranges[id] = (Convert.ToInt32(o["MinValue"]), Convert.ToInt32(o["MaxValue"]));
            }
        return ranges;
    }

    private static bool Plausible(Dictionary<int, (int Min, int Max)> ranges) => ranges.Count == 3 && ranges[Sustained] is var (min, max) && min >= 1 && max > min && max <= 100;

    /// <summary>
    /// The limits the device takes now, on battery or plugged in. The watts the user has chosen stay saved: they are only cut to
    /// what it takes meanwhile, and are back as soon as it takes them again.
    /// </summary>
    private void ReadLimits()
    {
        // After a change of the power supply, and when the panel opens; not all the time.
        if (!PowerChanged && (!_woken || Environment.TickCount64 - _limitsRead < 2000)) return;
        _limitsRead = Environment.TickCount64;
        Dictionary<int, (int Min, int Max)> ranges;
        try { ranges = Ranges(); }
        catch (Exception ex) { Log.Once("tdp-limits", "[tdp] the limits could not be read again: " + ex.Message); return; }
        if (!Plausible(ranges)) return; // nothing, or nothing that makes sense, at this moment: as before
        var (min, max) = ranges[Sustained];
        if (ranges.All(r => _ranges.TryGetValue(r.Key, out var old) && old == r.Value)) return;
        Log.Info($"[tdp] {(_line == 0 ? "on battery" : "plugged in")}: the device now takes {min} to {max} W ({Supported!.Min} to {Supported.Max} W before)");
        _ranges = ranges;
        Supported = Supported with { Min = min, Max = max, Own = Math.Clamp(Supported.Own, min, max) };
    }
    private long _limitsRead = long.MinValue / 2;
    private bool _woken;

    /// <summary>Stands in for the device in tests.</summary>
    internal interface IDevice { byte Line { get; } Dictionary<int, (int Min, int Max)> Ranges(); int? Call(string method, params (string Name, int Value)[] values); }
    internal static IDevice? Fake;

    private static bool HandheldCase()
    {
        try
        {
            foreach (var o in Query("SELECT ChassisTypes FROM Win32_SystemEnclosure", @"root\CIMV2"))
                using (o)
                    if (o["ChassisTypes"] is ushort[] types && types.Contains((ushort)11 /* hand held */)) return true;
        }
        catch { }
        return false;
    }

    private void Set(int sustained, int slow, int fast)
    {
        void One(int id, int watts) => Call("LENOVO_OTHER_METHOD", "SetFeatureValue", null, ("IDs", id), ("value", Math.Clamp(watts, _ranges[id].Min, _ranges[id].Max)));
        // The sustained limit never stands above the short ones, not even for a moment.
        if (sustained >= (Get(Sustained) ?? 0)) { One(Fast, fast); One(Slow, slow); One(Sustained, sustained); }
        else { One(Sustained, sustained); One(Slow, slow); One(Fast, fast); }
    }

    private static int? Mode() => Call("LENOVO_GAMEZONE_DATA", "GetSmartFanMode", "Data");
    private static int? Get(int id) => Call("LENOVO_OTHER_METHOD", "GetFeatureValue", "Value", ("IDs", id));

    private static int? Call(string type, string method, string? result, params (string Name, int Value)[] values)
    {
        if (Fake is not null) return Fake.Call(method, values);
        foreach (var o in Query("SELECT * FROM " + type))
            using (o)
            {
                using var input = values.Length > 0 ? o.GetMethodParameters(method) : null;
                foreach (var (name, value) in values) input![name] = value;
                using var output = o.InvokeMethod(method, input!, null!);
                return result is not null && output?[result] is { } v ? Convert.ToInt32(v) : null;
            }
        return null;
    }

    private static IEnumerable<ManagementObject> Query(string query, string scope = @"root\WMI")
    {
        using var searcher = new ManagementObjectSearcher(scope, query, new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(5), ReturnImmediately = true });
        using var found = searcher.Get();
        foreach (var o in found) yield return (ManagementObject)o;
    }

    public void Dispose()
    {
        if (!_started) return;
        SystemEvents.PowerModeChanged -= OnPower;
        lock (_gate) _stop = true;
        _wake.Set();
        _thread.Join(4000);
    }
}
