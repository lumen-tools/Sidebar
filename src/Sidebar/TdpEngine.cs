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
    private int _corrected;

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
        Interlocked.Exchange(ref _powerEvent, Environment.TickCount64);
        _wake.Set();
    }

    private void Work()
    {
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
            var (status, own) = (Status, Supported.Own);
            try
            {
                // Its own limit can be changed in Legion Space at any time.
                if ((_before?.Sustained ?? Get(Sustained)) is { } now) Supported = Supported with { Own = Math.Clamp(now, Supported.Min, Supported.Max) };
                if (stop || !on) { if (_before is not null) Restore(); _left = false; Status = _refused ? Refused : ""; }
                else if (!_refused) Hold(Math.Clamp(watts > 0 ? watts : Supported.Own, Supported.Min, Supported.Max), changed);
            }
            catch (Exception ex) { Log.Once("tdp", "[tdp] " + ex.Message); }
            if (stop) return;
            if (Status != status || Supported.Own != own) StatusChanged?.Invoke();
            // Legion Space can set its own limits again at any time (its slider, its start, after sleep), so it is looked at.
            _wake.WaitOne(on && !_refused ? 5000 : Timeout.Infinite);
        }
    }

    private const string Refused = "This device did not take the limit";
    private const int Custom = 255; // the only mode with limits of one's own; 1 to 3 are Lenovo's (quiet, balanced, performance)

    private void Hold(int watts, bool changed)
    {
        if (Mode() is not { } mode) return;
        if (changed) _left = false;
        if (mode != Custom && _before is not null && !changed && Environment.TickCount64 - Interlocked.Read(ref _powerEvent) > 30_000)
        {
            // Chosen on the device (Legion L + Y, Legion Space): that is the user's word, until the mode is custom again.
            if (!_left) { _left = true; Log.Info($"[tdp] mode {mode} was chosen on the device: left alone"); }
            Status = "Off for now: another power mode was chosen on the device";
            return;
        }
        _left = false;
        Status = "";
        if (mode == Custom && Get(Sustained) == watts) { if (_before is not null) return; }
        if (_before is null)
        {
            if (Get(Sustained) is not { } a || Get(Slow) is not { } b || Get(Fast) is not { } c) { Refuse("its limits cannot be read"); return; }
            Remember(new Before(mode, a, b, c, watts));
        }
        else if (!changed && _corrected++ < 5) Log.Info($"[tdp] limit was {Get(Sustained)?.ToString() ?? "?"} W (mode {mode}): set again");

        if (mode != Custom)
        {
            Call("LENOVO_GAMEZONE_DATA", "SetSmartFanMode", null, ("Data", Custom));
            for (var i = 0; i < 20 && Mode() != Custom; i++) Thread.Sleep(50);
        }
        Remember(_before! with { Set = watts });
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Set(watts, watts, watts);
            Thread.Sleep(200);
            if (Get(Sustained) == watts)
            {
                if (changed) Log.Info($"[tdp] {watts} W");
                return;
            }
        }
        Refuse($"asked for {watts} W, it says {Get(Sustained)?.ToString() ?? "nothing"}");
    }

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
    private readonly Dictionary<int, (int Min, int Max)> _ranges = new();

    private static Support No(string reason) => new(false, 0, 0, 0, reason);

    private Support Find()
    {
        const string elsewhere = "Only supported on Lenovo handhelds";
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string Bios(string name) => bios?.GetValue(name) as string ?? "";
        if (!Bios("SystemManufacturer").Contains("LENOVO", StringComparison.OrdinalIgnoreCase)) return No(elsewhere);
        // Lenovo's gaming laptops have the same interface. With an external screen a handheld is told by its case or name.
        var named = Bios("SystemVersion") + "|" + Bios("SystemFamily") + "|" + Bios("SystemProductName");
        if (!Handheld.Is && !named.Contains("Legion Go", StringComparison.OrdinalIgnoreCase) && !HandheldCase()) return No(elsewhere);

        const string nothing = "Lenovo's TDP interface was not found on this device";
        try
        {
            foreach (var o in Query("SELECT * FROM LENOVO_CAPABILITY_DATA_01"))
                using (o)
                {
                    var id = Convert.ToInt32(o["IDs"]);
                    if (id is Slow or Sustained or Fast)
                        _ranges[id] = (Convert.ToInt32(o["MinValue"]), Convert.ToInt32(o["MaxValue"]));
                }
            if (_ranges.Count != 3 || Mode() is null || Get(Sustained) is null)
            {
                Log.Info($"[tdp] {named}: {_ranges.Count} of 3 limits, mode {Mode()?.ToString() ?? "?"}, limit {Get(Sustained)?.ToString() ?? "?"}");
                return No(nothing);
            }
        }
        catch (Exception ex) { Log.Info($"[tdp] {named}: {ex.Message}"); return No(nothing); }
        var (min, max) = _ranges[Sustained];
        if (min < 1 || max <= min || max > 100) { Log.Info($"[tdp] implausible limits: {min} to {max} W"); return No(nothing); }
        return new Support(true, min, max, Math.Clamp(Get(Sustained) ?? min, min, max), "");
    }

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
