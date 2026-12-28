using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Sidebar;

/// <summary>
/// Frame Gen and scaling through the user's own Lossless Scaling (the real program, so the picture is exactly
/// Lossless Scaling's): Sidebar keeps one profile of its own, "Sidebar", in Lossless Scaling's Settings.xml and only
/// ever changes that one - the user's own profiles stay exactly as they are. The profile is tied to the game in front
/// (its exe as the profile's program) with "Auto scale" on, so Lossless Scaling picks it and scales by itself.
///
/// Lossless Scaling reads Settings.xml when it starts and writes it from memory, so a change is made with Lossless
/// Scaling closed: close it, write the profile, start it again - out of sight. While Sidebar runs, Lossless Scaling's
/// windows stay hidden (opening it by hand shows nothing); after Sidebar has ended it is the user's normal program.
/// While Sidebar's panel is out, Lossless Scaling is closed: no Frame Gen, no scaling, the game window its own size.
/// When Sidebar ends, the profile is removed again: Lossless Scaling without Sidebar is exactly as before.
/// </summary>
internal sealed class LsController : IDisposable
{
    public const string ProfileTitle = "Sidebar";
    private const string ProcessName = "LosslessScaling";

    private static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lossless Scaling", "Settings.xml");
    private static string BackupFile => Path.Combine(AppPaths.DataDir, "LosslessScaling-Settings.before-Sidebar.xml");

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private volatile bool _stopping;

    // Wanted state (set from outside), applied by the worker.
    private string? _lsExe;
    private Dictionary<string, string>? _profile; // null = Lossless Scaling not wanted
    private IntPtr _gameWindow;
    private uint _gamePid; // kept when the game makes a new window
    private bool _panelOpen;
    private bool _manual;   // only after the Scale button, not whenever the panel closes
    private bool _pressed;  // the Scale button, since the panel was opened
    /// <summary>Scaling mode Manual: the countdown runs over any window, the desktop too.</summary>
    public bool Manual { get { lock (_gate) return _manual; } }

    // What runs.
    private string? _written;  // the profile as last written
    private bool _ours;        // Sidebar started the running Lossless Scaling with its profile
    private DateTime _startedAt;

    public bool Active => _ours;
    /// <summary>Since when its picture is on the game (UTC); null: it does not scale (yet).</summary>
    public DateTime? ScalingSince { get { var t = Interlocked.Read(ref _scalingSince); return t == 0 ? null : new DateTime(t, DateTimeKind.Utc); } }
    private long _scalingSince;
    private volatile bool _leftToUser; // switched off or on with its own hotkey: Sidebar no longer follows it
    /// <summary>It scales the game, or will once its countdown is over.</summary>
    public bool Scales { get { lock (_gate) return _profile is not null && !_leftToUser && (_manual ? _pressed : _gamePid != 0 && _doneFor != _gamePid); } }
    public string Status { get; private set; } = "";
    public event Action? StatusChanged;
    /// <summary>Lossless Scaling's countdown before it scales: every number, then null once it is over or cut off.</summary>
    public event Action<int?>? Countdown;

    public LsController()
    {
        _worker = new Thread(Work) { IsBackground = true, Name = "Sidebar.LosslessScaling" };
        _worker.Start();
        new Thread(HideWindows) { IsBackground = true, Name = "Sidebar.LosslessScaling.hide" }.Start();
    }

    /// <summary>What Lossless Scaling should do: the profile's values (element name → value), or null for off.</summary>
    public void Want(string? lsExe, IntPtr gameWindow, Dictionary<string, string>? profile, bool manual = false)
    {
        var pid = Native.PidOf(gameWindow);
        lock (_gate)
        {
            if (_profile is null && profile is not null) _doneFor = 0; // switched on (again): a new try
            _lsExe = lsExe; _gameWindow = gameWindow; _profile = profile; _manual = manual;
            if (pid != 0 || gameWindow == IntPtr.Zero) _gamePid = pid;
        }
        _wake.Set();
    }

    public void PanelChanged(bool open)
    {
        lock (_gate)
        {
            _panelOpen = open;
            if (open) _pressed = false;
        }
        if (open)
        {
            _doneFor = 0; // opening the panel is a fresh start
            // What went wrong last time is shown for a few seconds, then the settings again.
            if (Failed is { Length: > 0 } shown)
                _forget = new Timer(_ => { if (Failed == shown) SetFailed(""); }, null, 8000, Timeout.Infinite);
        }
        _wake.Set();
    }

    /// <summary>
    /// The Game Bar or the task view is open, on the desktop as in Xbox mode: Lossless Scaling's picture lies over them, and while it starts it
    /// takes the front from them. So it is closed meanwhile, as for the panel, and starts again afterwards.
    /// </summary>
    public void GameBarChanged(bool open)
    {
        lock (_gate) _barOpen = open;
        _wake.Set();
    }
    private bool _barOpen;

    /// <summary>As PanelChanged(true), and done once Lossless Scaling is gone.</summary>
    public async Task CloseForPanel()
    {
        PanelChanged(true);
        for (var i = 0; i < 130 && _ours; i++) await Task.Delay(50);
    }

    /// <summary>
    /// The one try with this running game (pid) did not work. Whether that was exclusive full screen, or something else, nobody
    /// can tell for certain, so it is not guessed: Lossless Scaling is off for the game until the user says so.
    /// </summary>
    public event Action<uint>? CouldNotScale;
    /// <summary>It scales this running game (pid): its picture has stayed.</summary>
    public event Action<uint>? Scaled;
    private IntPtr _bringBack;   // minimized itself because of Lossless Scaling: up again once that is closed
    private bool _saysExclusive; // what the game took itself for right before the start: then the first minimizing is the end of the try

    /// <summary>The Scale button in the panel, which closes right after it.</summary>
    public void ScaleNow()
    {
        lock (_gate) _pressed = true;
        Log.Info("[lossless] Scale pressed in the panel");
    }

    private void Work()
    {
        while (!_stopping)
        {
            _wake.WaitOne(_waiting ? 200 : 2000);
            if (_stopping) break;
            string? exe; Dictionary<string, string>? profile; IntPtr window; uint pid; bool panel, manual, pressed;
            lock (_gate) { exe = _lsExe; profile = _profile; window = _gameWindow; pid = _gamePid; panel = _panelOpen || _barOpen;
                manual = _manual; pressed = _pressed; }
            try { if (manual) SyncManual(exe, pressed ? profile : null, panel); else Sync(exe, profile, window, pid, panel); }
            catch (Exception ex) { Log.Error("[lossless] failed", ex); }
        }
    }

    /// <summary>
    /// Scaling mode Manual: nothing until Scale is pressed in the panel. Then as in Lossless Scaling itself: one
    /// countdown, whatever is in front, and one try with the window in front at the end. Nothing is waited for or tried
    /// again; opening the panel ends it.
    /// </summary>
    private void SyncManual(string? exe, Dictionary<string, string>? profile, bool panelOpen)
    {
        _waiting = false; _frontSince = null; _restart = false;
        if (profile is null || exe is null || panelOpen)
        {
            if (!_ours) return;
            Log.Info(panelOpen ? ClosedFor : "[lossless] closed");
            CloseAll();
            _ours = false;
            return;
        }
        if (_ours) return; // started by this press; a changed game or its settings wait for the next one
        CloseAll();
        if (!WriteProfile(profile)) { lock (_gate) _pressed = false; return; }
        if (PanelIsOpen) return; // opened just now: not started under it
        _written = null; // Auto starts afresh after this
        try
        {
            StartWithoutFocus(exe);
            _startedAt = DateTime.UtcNow;
            _ours = true;
            SetStatus("");
            SetFailed("");
            Log.Info("[lossless] started (scaling mode Manual): " + string.Join(";", profile.Select(kv => kv.Key + "=" + kv.Value)));
            var generation = ++_generation;
            new Thread(() => ScaleOnce(generation)) { IsBackground = true, Name = "Lossless Scaling manual" }.Start();
        }
        catch (Exception ex)
        {
            lock (_gate) _pressed = false;
            SetStatus("Lossless Scaling could not be started");
            Log.Error("[lossless] could not be started", ex);
        }
    }

    private void ScaleOnce(int generation)
    {
        bool Go() => generation == _generation && !_stopping;
        void Report(int? number) { lock (_countdownGate) if (generation == _generation) Countdown?.Invoke(number); }
        // The window the user is in; Lossless Scaling's own never counts.
        var front = IntPtr.Zero;
        void Look() { var now = GetForegroundWindow(); if (now != front && now != IntPtr.Zero && Native.PidOf(now) != (uint)Environment.ProcessId && !IsLossless(now)) front = now; }
        void Keep(int seconds)
        {
            var (window, pid) = (front, Native.PidOf(front));
            new Thread(() => KeepGameUp(window, pid, generation, seconds, times: 1)) { IsBackground = true, Name = "Lossless Scaling focus" }.Start();
        }
        var counted = false;
        try
        {
            Look();
            // The press gives Lossless Scaling the focus, and it would count itself as the window to scale.
            counted = LsCountdown.Manual(ProcessName, () => { Look(); return Go(); }, n => Report(n), pressed: () => Keep(2));
        }
        catch (Exception ex) { Log.Error("[lossless] countdown", ex); }
        finally { Report(null); }
        if (!Go()) return;
        if (counted)
        {
            Log.Info($"[lossless] scales the window in front: {Native.GetProcessPath(Native.PidOf(front)) ?? "?"}");
            Keep(3);
            DateTime? shown = null;
            var until = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < until || shown is not null)
            {
                Thread.Sleep(200);
                if (!Go()) return;
                if (!PictureShown()) { shown = null; continue; }
                if (DateTime.UtcNow - (shown ??= DateTime.UtcNow) < TimeSpan.FromSeconds(2)) continue;
                Log.Info("[lossless] scaling");
                Interlocked.Exchange(ref _scalingSince, DateTime.UtcNow.Ticks);
                return;
            }
        }
        Log.Info($"[lossless] could not scale {LsCountdown.Message(ProcessName)}");
        SetFailed("Could not scale");
        lock (_gate) _pressed = false; // over: closed again
        _wake.Set();
    }

    internal static bool IsLossless(IntPtr window)
    {
        try { using var p = Process.GetProcessById((int)Native.PidOf(window)); return p.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private bool _waiting;         // for the game to be in front
    private DateTime? _frontSince; // since when it has been

    private volatile bool _restart; // the user left during the countdown: closed, started anew once the game is back
    // The running game (pid) that had its one try: it did not work, or scaling has stopped. Nothing more until the panel
    // is opened or the game is started again.
    private volatile uint _doneFor;
    private Timer? _forget;

    /// <summary>The last scaling did not work; shown in the panel for a few seconds.</summary>
    public string Failed { get; private set; } = "";
    private void SetFailed(string text)
    {
        if (Failed == text) return;
        Failed = text;
        StatusChanged?.Invoke();
    }

    private void Sync(string? exe, Dictionary<string, string>? profile, IntPtr window, uint gamePid, bool panelOpen)
    {
        var done = gamePid != 0 && _doneFor == gamePid;
        var wanted = profile is not null && exe is not null && !panelOpen && !done;
        var running = _ours && Process.GetProcessesByName(ProcessName).Length > 0;
        if (!wanted)
        {
            _waiting = false; _frontSince = null;
            if (_ours)
            {
                Log.Info(done && !panelOpen ? "[lossless] closed until the panel is opened" : panelOpen && profile is not null ? ClosedFor : "[lossless] off: closed");
                CloseAll();
                _ours = false;
            }
            if (_bringBack != IntPtr.Zero)
            {
                var game = _bringBack;
                _bringBack = IntPtr.Zero;
                // It can go down only now, with Lossless Scaling's picture gone, or be left with no window in front at all
                // (Windows throws an exclusive game out when a window comes up over it). Not if the user leaves it.
                var nobody = 0; // checks in a row without a window in front
                bool Lost() => Native.IsIconic(game) || (nobody = GetForegroundWindow() == IntPtr.Zero ? nobody + 1 : 0) >= 5;
                for (var i = 0; i < 40 && !PanelIsOpen && !_stopping && Native.IsWindow(game) && !Lost(); i++)
                {
                    if (new[] { 0x12 /* Alt */, 0x5B, 0x5C /* Windows */ }.Any(IsDown)) return;
                    Thread.Sleep(50);
                }
                for (var attempt = 0; attempt < 3 && !PanelIsOpen && !_stopping && Native.IsWindow(game) && (Native.IsIconic(game) || GetForegroundWindow() == IntPtr.Zero); attempt++)
                {
                    Log.Info("[lossless] the game is brought back, without Lossless Scaling");
                    if (Native.IsIconic(game)) Native.ShowWindowAsync(game, 9 /* SW_RESTORE */);
                    SetForegroundWindow(game);
                    for (var i = 0; i < 20 && !Native.InFront(Native.PidOf(game)); i++) Thread.Sleep(50);
                    Thread.Sleep(500);
                }
            }
            return;
        }
        var text = string.Join(";", profile!.Select(kv => kv.Key + "=" + kv.Value));
        if (_ours && _restart) { CloseAll(); _ours = false; }
        _restart = false;
        if (_ours && text == _written && (running || DateTime.UtcNow < _startedAt.AddSeconds(20))) return; // still starting (Steam)
        if (_ours && text == _written)
        {
            // Lossless Scaling has ended by itself: it crashes when the game changes to exclusive full screen under it.
            Log.Info("[lossless] has ended by itself");
            _bringBack = window;
            Finish(gamePid, _generation, "Scaling stopped", never: true);
            CloseAll(); // its picture and countdown are over as well
            _ours = false;
            return;
        }

        // Only with the game on screen: with the panel closed by a click on the desktop, or an exclusive full screen
        // game that has minimized itself, Lossless Scaling would count over the desktop and scale whatever is there. A
        // moment after the game has come, so that it (and the focus) has settled.
        if (!Native.InFront(gamePid))
        {
            if (!_waiting) Log.Info("[lossless] waits until the game is in front");
            _waiting = true; _frontSince = null;
            return;
        }
        if (DateTime.UtcNow - (_frontSince ??= DateTime.UtcNow) < TimeSpan.FromMilliseconds(700)) { _waiting = true; return; }
        _waiting = false; _frontSince = null;

        // Settings change, panel gone, or Lossless Scaling ended: close, write, start again.
        if (File.Exists(SettingsFile)) CloseAll(); // not one that the user is opening for the first time
        _ours = false;
        if (!WriteProfile(profile!)) return;
        if (PanelIsOpen) return; // opened just now (or the Game Bar, the task view): not started under it
        _written = text;
        try
        {
            // Always LosslessScaling.exe itself, never through Steam. Sidebar gives it 20 seconds to come up before it
            // checks again (1.4.3/1.4.4 checked every 2 seconds and started it again while it was still starting).
            _saysExclusive = FullScreen.SeemsExclusive();
            StartWithoutFocus(exe!);
            _startedAt = DateTime.UtcNow;
            _ours = true;
            SetStatus("");
            Log.Info($"[lossless] started with the profile \"{ProfileTitle}\": {text}");
            var generation = ++_generation;
            new Thread(() => Supervise(window, gamePid, generation)) { IsBackground = true, Name = "Lossless Scaling scale" }.Start();
            new Thread(() => WatchCountdown(window, gamePid, generation)) { IsBackground = true, Name = "Lossless Scaling countdown" }.Start();
            KeepGameUp(window, gamePid, generation, seconds: 4, times: 2);
        }
        catch (Exception ex)
        {
            SetStatus("Lossless Scaling could not be started");
            Log.Error("[lossless] could not be started", ex);
        }
    }

    /// <summary>
    /// Writes Sidebar's profile into Lossless Scaling's Settings.xml (Lossless Scaling closed). Only the profile
    /// titled "Sidebar" is touched; a new one is made from the layout of an existing profile and added at the end.
    /// The file as it was is kept in Sidebar's folder first, and a written file that does not read back is undone.
    /// </summary>
    /// <summary>
    /// Every value of a Lossless Scaling profile, in its order, with the default a new profile gets (read from
    /// LosslessScaling.dll: the Profile class and its constructor). Sidebar overwrites the ones it controls.
    /// </summary>
    private static readonly (string Name, string Value)[] Defaults =
    [
        ("Title", ""), ("Path", ""), ("AutoScale", "false"), ("AutoScaleDelay", "0"), ("ScalingMode", "Auto"),
        ("ScalingFitMode", "AspectRatio"), ("ScaleFactor", "1.5"), ("ResizeBeforeScaling", "false"), ("WindowedMode", "false"),
        ("ScalingType", "Off"), ("FSRType", "ORIGINAL"), ("LS1Type", "BALANCED"), ("LSFG2Mode", "X2"), ("LSFG3Mode1", "FIXED"),
        ("LSFG3Multiplier", "2"), ("LSFG3Target", "0"), ("LSFGFlowScale", "100"), ("LSFGSize", "BALANCED"), ("Anime4kType", "S"),
        ("Sharpness", "5"), ("LS1Sharpness", "1"), ("VRS", "false"), ("FrameGeneration", "Off"), ("ClipCursor", "true"),
        ("AdjustCursorSpeed", "false"), ("HideCursor", "false"), ("ScaleCursor", "false"), ("SyncMode", "DEFAULT"),
        ("MaxFrameLatency", "3"), ("GsyncSupport", "true"), ("HdrSupport", "false"), ("DrawFps", "true"), ("CaptureApi", "WGC"),
        ("QueueTarget", "0"), ("PreferredGpuId", "0"), ("OutputDisplayId", "0"), ("CropInput", "false"), ("CropInputLeft", "0"),
        ("CropInputTop", "0"), ("CropInputRight", "0"), ("CropInputBottom", "0"), ("MultiDisplayMode", "false"),
    ];

    private bool WriteProfile(Dictionary<string, string> values)
    {
        var file = SettingsFile;
        if (!File.Exists(file))
        {
            SetStatus("Open Lossless Scaling once from Steam and close it again");
            Log.Info($"[lossless] {file} not found: Lossless Scaling has not been set up yet");
            return false;
        }
        var original = File.ReadAllBytes(file);
        try
        {
            if (!File.Exists(BackupFile)) File.WriteAllBytes(BackupFile, original);
            var doc = XDocument.Load(file, LoadOptions.PreserveWhitespace);
            var profiles = doc.Root?.Element("GameProfiles") ?? throw new InvalidDataException("no GameProfiles");
            // Sidebar's profile is built from Lossless Scaling's own defaults, never copied from one of the user's
            // profiles: what Sidebar does not set is what a new, untouched profile has.
            var fresh = new XElement("Profile", Defaults.Select(d => new XElement(d.Name, values.TryGetValue(d.Name, out var v) ? v : d.Value)));
            // Values only newer versions have (LSFG 4's own ones, if any).
            foreach (var (name, value) in values)
                if (fresh.Element(name) is null) fresh.Add(new XElement(name, value));
            fresh.Element("Title")!.Value = ProfileTitle;
            var ours = profiles.Elements("Profile").FirstOrDefault(p => (string?)p.Element("Title") == ProfileTitle);
            if (ours is not null) ours.ReplaceWith(fresh);
            else
            {
                var last = profiles.Elements("Profile").LastOrDefault();
                if (last is null) profiles.Add(fresh);
                else
                {
                    last.AddAfterSelf(fresh);
                    // the same indentation as the other profiles
                    if (last.PreviousNode is XText indent) last.AddAfterSelf(new XText(indent.Value));
                }
                Log.Info($"[lossless] profile \"{ProfileTitle}\" added to Lossless Scaling");
            }
            var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(true), Indent = false };
            using (var stream = new MemoryStream())
            {
                using (var writer = XmlWriter.Create(stream, settings)) doc.Save(writer);
                XDocument.Load(new MemoryStream(stream.ToArray())); // reads back
                File.WriteAllBytes(file, stream.ToArray());
            }
            return true;
        }
        catch (Exception ex)
        {
            try { File.WriteAllBytes(file, original); } catch { }
            SetStatus("Lossless Scaling's settings could not be written");
            Log.Error("[lossless] Settings.xml could not be written (left as it was)", ex);
            return false;
        }
    }

    /// <summary>Asks every Lossless Scaling to close (like a click on X: it stops scaling and gives the game window
    /// its size back), and ends it after 4 seconds.</summary>
    private void CloseAll()
    {
        Interlocked.Exchange(ref _scalingSince, 0);
        _leftToUser = false;
        lock (_countdownGate) { _generation++; Countdown?.Invoke(null); }
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            try
            {
                // One that is only just starting has no window to be closed yet, and takes the front as soon as it has one:
                // ended at once, before it gets that far. With its window there it is asked, but not waited for so long; and
                // not asked at all under the task view or the Game Bar, which would close when it takes the front meanwhile.
                var starting = _ours && DateTime.UtcNow - _startedAt < TimeSpan.FromSeconds(4);
                bool bar; lock (_gate) bar = _barOpen;
                if (starting && (bar || !WindowsOf((uint)p.Id).Any(IsWindowVisible))) { p.Kill(); p.WaitForExit(2000); Log.Info("[lossless] was only just starting; ended at once"); continue; }
                foreach (var hwnd in WindowsOf((uint)p.Id)) PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                for (var i = 0; starting && i < 5 && !p.WaitForExit(200); i++)
                    foreach (var hwnd in WindowsOf((uint)p.Id)) PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                if (!p.WaitForExit(starting ? 1 : 4000)) { p.Kill(); p.WaitForExit(2000); Log.Info("[lossless] did not close; ended it"); }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private volatile int _generation; // a new start or a close ends the watch of the one before

    /// <summary>
    /// The game was changed to exclusive full screen after this start. Lossless Scaling cannot follow it there: closed at
    /// once, before the two fight for the screen, and the game is up afterwards in any case.
    /// </summary>
    private bool WentExclusive(IntPtr window, uint gamePid, int generation)
    {
        if (_saysExclusive || Manual || generation != _generation || !Native.InFront(gamePid) || !FullScreen.SeemsExclusive()) return false;
        Log.Info("[lossless] the game went to exclusive full screen: closed");
        _bringBack = window;
        Finish(gamePid, generation, "Could not scale", never: true);
        return true;
    }

    /// <summary>
    /// Watches over the scaling as long as this Lossless Scaling runs. Only the time with the game in front counts.
    /// - It scales once its picture has stayed for two seconds (in exclusive full screen it only flashes up).
    /// - No picture some seconds after its countdown, or the picture is gone although the game is in front (Lossless
    ///   Scaling gives up when the game's window changes), or the game has gone to exclusive full screen meanwhile: that
    ///   was it. It is off for this game until the user says so in the panel.
    /// A user who switches scaling off with Lossless Scaling's own hotkey is left alone.
    /// </summary>
    private void Supervise(IntPtr window, uint gamePid, int generation)
    {
        var hotkey = ReadHotkey(out var key, out var modifiers);
        var pressed = DateTime.MinValue; // Sidebar's own press of it
        DateTime? shown = null, gone = null, scaledAt = null;
        var back = false; // the game has just come back to the front: Lossless Scaling takes a moment to go on
        while (true)
        {
            var inFront = Native.InFront(gamePid);
            for (var i = 0; i < (inFront ? 5 : 20); i++)
            {
                Thread.Sleep(50);
                if (generation != _generation || !_ours || _stopping) return;
                if (i % 5 == 0 && WentExclusive(window, gamePid, generation)) return;
                if (hotkey && DateTime.UtcNow - pressed > TimeSpan.FromSeconds(1) && IsDown(key) && modifiers.All(m => IsDown(m)))
                {
                    Log.Info("[lossless] its own hotkey was pressed: left to the user");
                    _leftToUser = true;
                    return;
                }
            }
            var now = DateTime.UtcNow;
            if (!inFront) { shown = gone = null; back = true; continue; } // it takes its picture away meanwhile
            if (PictureShown())
            {
                gone = null;
                back = false;
                shown ??= now;
                if (scaledAt is null && now - shown > TimeSpan.FromSeconds(2))
                {
                    scaledAt = shown;
                    Interlocked.Exchange(ref _scalingSince, now.Ticks);
                    Log.Info("[lossless] scaling");
                    SetFailed("");
                    Scaled?.Invoke(gamePid);
                }
                continue;
            }
            shown = null;
            gone ??= now;
            if (scaledAt is not null)
            {
                if (now - gone < TimeSpan.FromSeconds(back ? 8 : 2)) continue;
                var lasted = gone.Value - scaledAt.Value;
                Log.Info($"[lossless] stopped scaling after {lasted.TotalSeconds:0} s {LsCountdown.Message(ProcessName)}");
                _bringBack = window;
                Finish(gamePid, generation, "Scaling stopped", never: true);
                return;
            }
            var counted = _countedFor == generation;
            var since = counted && new DateTime(Interlocked.Read(ref _countedAt), DateTimeKind.Utc) is var at && at > gone ? at : gone.Value;
            if (now - since < TimeSpan.FromSeconds(counted || pressed != DateTime.MinValue ? 5 : AutoScaleWait)) continue;
            // Never after a countdown: the hotkey switches scaling off as well as on.
            if (!counted && pressed == DateTime.MinValue && hotkey && !PanelIsOpen)
            {
                pressed = now;
                gone = now;
                PressHotkey(key, modifiers);
                Log.Info("[lossless] no countdown: scale hotkey pressed");
                continue;
            }
            Log.Info($"[lossless] could not scale the game {LsCountdown.Message(ProcessName)}");
            Finish(gamePid, generation, "Could not scale", never: true);
            return;
        }
    }

    private void Finish(uint gamePid, int generation, string text, bool never = false)
    {
        if (generation != _generation) return;
        SetFailed(text);
        _doneFor = gamePid;
        _wake.Set();
        if (never) CouldNotScale?.Invoke(gamePid);
    }

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private readonly object _countdownGate = new(); // no number of a Lossless Scaling that is closed already

    private volatile int _countedFor; // the start whose countdown was seen
    private long _countedAt;          // when its last number came (UTC ticks)

    private void WatchCountdown(IntPtr window, uint gamePid, int generation)
    {
        void Report(int? number)
        {
            lock (_countdownGate)
            {
                if (generation != _generation) return;
                if (number is not null) { Interlocked.Exchange(ref _countedAt, DateTime.UtcNow.Ticks); _countedFor = generation; }
                Countdown?.Invoke(number);
            }
        }
        var left = false;
        try { left = !LsCountdown.Watch(ProcessName, gamePid, () => generation == _generation && !_stopping, n => Report(n)); }
        catch (Exception ex) { Log.Error("[lossless] countdown", ex); }
        finally { Report(null); }
        if (left)
        {
            // Closed: it starts to count anew when the game is in front again.
            if (generation == _generation) { _restart = true; _wake.Set(); }
            return;
        }
        // Now it takes over the picture: once more, that must not leave the game minimized.
        if (_countedFor == generation) KeepGameUp(window, gamePid, generation, seconds: 3, times: 1);
    }

    /// <summary>Seconds after the start before Sidebar presses the hotkey: the auto scale delay plus a margin.</summary>
    public static int AutoScaleWait { get; set; } = 8;

    /// <summary>Lossless Scaling's picture window is on screen (on top of everything, not to be activated or clicked).</summary>
    private static bool PictureShown() => PictureWindow() != IntPtr.Zero;

    internal static IntPtr PictureWindow()
    {
        foreach (var p in Process.GetProcessesByName(ProcessName))
            using (p)
                foreach (var hwnd in WindowsOf((uint)p.Id))
                    if (IsWindowVisible(hwnd) && !IsUiWindow(hwnd)) return hwnd;
        return IntPtr.Zero;
    }

    private static bool ReadHotkey(out ushort key, out List<ushort> modifiers)
    {
        key = 0; modifiers = new();
        try
        {
            var doc = XDocument.Load(SettingsFile);
            var keyName = (string?)doc.Root?.Element("Hotkey");
            var mods = (string?)doc.Root?.Element("HotkeyModifierKeys") ?? "";
            if (string.IsNullOrEmpty(keyName) || !Enum.TryParse<System.Windows.Input.Key>(keyName, out var k)) return false;
            key = (ushort)System.Windows.Input.KeyInterop.VirtualKeyFromKey(k);
            foreach (var m in mods.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
                modifiers.Add(m switch { "Control" => (ushort)0x11, "Alt" => (ushort)0x12, "Shift" => (ushort)0x10, "Windows" => (ushort)0x5B, _ => (ushort)0 });
            modifiers.RemoveAll(m => m == 0);
            return key != 0;
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public KEYBDINPUT ki; public long pad1; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    private static void PressHotkey(ushort key, List<ushort> modifiers)
    {
        var list = new List<INPUT>();
        foreach (var m in modifiers) list.Add(Key(m, false));
        list.Add(Key(key, false));
        list.Add(Key(key, true));
        for (var i = modifiers.Count - 1; i >= 0; i--) list.Add(Key(modifiers[i], true));
        SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<INPUT>());

        static INPUT Key(ushort vk, bool up) => new() { type = 1 /* KEYBOARD */, ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? 2u /* KEYUP */ : 0 } };
    }

    /// <summary>The panel, the Game Bar or the task view is open: the focus stays where it is.</summary>
    private bool PanelIsOpen { get { lock (_gate) return _panelOpen || _barOpen; } }
    private string ClosedFor { get { lock (_gate) return _panelOpen || !_barOpen ? "[lossless] closed while Sidebar's panel is out" : "[lossless] closed while the Game Bar or the task view is open"; } }

    /// <summary>
    /// For a few seconds after Lossless Scaling has started or taken over the picture: if it takes the focus, the game
    /// gets it back, and a game that minimizes itself because of it is brought back (at most as often as given, so the
    /// two never fight). Lossless Scaling is asked not to take the focus in the first place, see StartWithoutFocus. A
    /// user who leaves the game is left alone.
    /// </summary>
    private void KeepGameUp(IntPtr game, uint gamePid, int generation, int seconds, int times)
    {
        foreach (var key in new[] { 0x12, 0x5B, 0x5C }) GetAsyncKeyState(key); // forgets presses from before
        if (game == IntPtr.Zero) return;
        var until = DateTime.UtcNow.AddSeconds(seconds);
        var taken = false;
        var restored = 0;
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(100);
            if (PanelIsOpen || _stopping || generation != _generation) return; // the panel has the focus now: leave it there
            var front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out var pid);
            string? name = null;
            try { name = Process.GetProcessById((int)pid).ProcessName; } catch { }
            var byLossless = string.Equals(name, ProcessName, StringComparison.OrdinalIgnoreCase);
            if (byLossless && !taken) { taken = true; Log.Info("[lossless] took the focus: given back to the game"); }
            // The user leaving the game (Alt+Tab, the Windows key) is not undone.
            foreach (var key in new[] { 0x12 /* Alt */, 0x5B, 0x5C /* Windows */ })
                if (GetAsyncKeyState(key) != 0) return;
            if (WentExclusive(game, gamePid, generation)) return;
            if (Native.IsIconic(game))
            {
                // It was in front a moment ago. In exclusive full screen it would go down again and again: that was the try.
                if (!Manual && (_saysExclusive || restored >= times))
                {
                    Log.Info($"[lossless] the game has minimized itself{(_saysExclusive ? " (exclusive full screen)" : "")}: Lossless Scaling is closed");
                    _bringBack = game;
                    Finish(gamePid, generation, "Could not scale", never: true);
                    return;
                }
                if (restored++ >= times) return;
                Log.Info("[lossless] the game had minimized itself: brought back");
                Native.ShowWindowAsync(game, 9 /* SW_RESTORE */);
                SetForegroundWindow(game);
                Thread.Sleep(400);
            }
            else if (byLossless) SetForegroundWindow(game);
        }
    }

    /// <summary>
    /// Starts it with its window shown but not activated, so the game keeps the focus, and with the rights it has when the
    /// user starts it. Started plainly it would get Sidebar's own (uiAccess, for the panel above full screen games): with
    /// them it may take the front from everything, the task view too, whenever it likes. So Explorer counts as its parent.
    /// </summary>
    private static void StartWithoutFocus(string exe)
    {
        if (StartAsUser(exe)) return;
        var info = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = 1 /* STARTF_USESHOWWINDOW */, wShowWindow = 4 /* SW_SHOWNOACTIVATE */ };
        if (!CreateProcessW(exe, new StringBuilder("\"" + exe + "\""), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, Path.GetDirectoryName(exe), ref info, out var process))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        Native.CloseHandle(process.hThread);
        Native.CloseHandle(process.hProcess);
    }

    private static bool StartAsUser(string exe)
    {
        IntPtr explorer = IntPtr.Zero, list = IntPtr.Zero, value = IntPtr.Zero;
        var ready = false;
        try
        {
            var pid = Native.PidOf(Native.GetShellWindow());
            if (pid == 0)
            {
                using var own = Process.GetCurrentProcess();
                foreach (var p in Process.GetProcessesByName("explorer")) using (p) if (pid == 0 && p.SessionId == own.SessionId) pid = (uint)p.Id;
            }
            if (pid == 0 || (explorer = OpenProcess(0x0080 /* PROCESS_CREATE_PROCESS */, false, pid)) == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            nint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            if (!(ready = InitializeProcThreadAttributeList(list, 1, 0, ref size))) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            value = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(value, explorer);
            if (!UpdateProcThreadAttribute(list, 0, 0x00020000 /* PROC_THREAD_ATTRIBUTE_PARENT_PROCESS */, value, IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var info = new STARTUPINFOEX { Info = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFOEX>(), dwFlags = 1 /* STARTF_USESHOWWINDOW */, wShowWindow = 4 /* SW_SHOWNOACTIVATE */ }, List = list };
            if (!CreateProcessExW(exe, new StringBuilder("\"" + exe + "\""), IntPtr.Zero, IntPtr.Zero, false, 0x00080000 /* EXTENDED_STARTUPINFO_PRESENT */, IntPtr.Zero, Path.GetDirectoryName(exe), ref info, out var process))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            Native.CloseHandle(process.hThread);
            Native.CloseHandle(process.hProcess);
            return true;
        }
        catch (Exception ex) { Log.Info("[lossless] started with Sidebar's rights, not the user's: " + ex.Message); return false; }
        finally
        {
            if (ready) DeleteProcThreadAttributeList(list);
            if (list != IntPtr.Zero) Marshal.FreeHGlobal(list);
            if (value != IntPtr.Zero) Marshal.FreeHGlobal(value);
            if (explorer != IntPtr.Zero) Native.CloseHandle(explorer);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct STARTUPINFOEX { public STARTUPINFO Info; public IntPtr List; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nint attribute, IntPtr value, nint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessExW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFOEX startupInfo, out PROCESS_INFORMATION process);

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION process);

    /// <summary>Lossless Scaling makes its settings file itself when the user runs it for the first time.</summary>
    public static bool NeverOpened => !File.Exists(SettingsFile);

    /// <summary>
    /// While Sidebar runs, Lossless Scaling is never seen: every window it shows is hidden at once. Except the one the
    /// user opens for the first time, which Sidebar asks for.
    /// </summary>
    private void HideWindows()
    {
        var firstRun = new HashSet<int>();
        while (!_stopping)
        {
            try
            {
                var neverOpened = NeverOpened; // before the look at the programs: its file may appear right then
                foreach (var p in Process.GetProcessesByName(ProcessName))
                {
                    if (neverOpened) firstRun.Add(p.Id);
                    if (firstRun.Contains(p.Id)) { p.Dispose(); continue; }
                    foreach (var hwnd in WindowsOf((uint)p.Id))
                        if (IsWindowVisible(hwnd) && IsUiWindow(hwnd)) ShowWindow(hwnd, 0 /* SW_HIDE */);
                    // Its tray icon goes too, as with Sidebar's RTSS and HWiNFO (one watcher per Lossless Scaling).
                    if (_trayWatched.Add(p.Id))
                    {
                        var watched = p;
                        new Thread(() => TrayHider.HideIconsOf(watched, TimeSpan.FromSeconds(5), "lossless")) { IsBackground = true, Name = "Lossless Scaling tray" }.Start();
                        continue; // the watcher keeps the process object
                    }
                    p.Dispose();
                }
            }
            catch { }
            Thread.Sleep(50);
        }
    }

    private readonly HashSet<int> _trayWatched = new();

    /// <summary>
    /// Lossless Scaling's own windows (main window, dialogs) - not the window it shows the scaled picture and the FPS
    /// counter in. 1.4.3/1.4.4 hid every window of Lossless Scaling, its picture too: it only flashed up now and then,
    /// the game was seen without it (cut off at the top, no counter). The picture window is see-through for the mouse,
    /// cannot be activated or lies on top of everything, and has no title; the program's windows have one.
    /// </summary>
    private static bool IsUiWindow(IntPtr hwnd)
    {
        var ex = GetWindowLongW(hwnd, -20 /* GWL_EXSTYLE */);
        // Hidden as soon as it appears, with or without a title yet (1.4.6 waited for the title: the window could be
        // seen for about a second at the start).
        return (ex & (0x20 /* TRANSPARENT */ | 0x08000000 /* NOACTIVATE */ | 0x8 /* TOPMOST */)) == 0;
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr hwnd);

    private void SetStatus(string text)
    {
        if (Status == text) return;
        Status = text;
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        // Sidebar ends: Lossless Scaling is closed (it keeps its settings in memory and would write the profile back)
        // and the profile "Sidebar" is taken out again, so the next Lossless Scaling start without Sidebar is exactly
        // as before. Only that profile is removed; everything else in the file stays as it is.
        if (Process.GetProcessesByName(ProcessName).Length > 0) { CloseAll(); Log.Info("[lossless] closed: Sidebar ended"); }
        _ours = false;
        RemoveProfile();
    }

    private static void RemoveProfile()
    {
        var file = SettingsFile;
        if (!File.Exists(file)) return;
        byte[] original;
        try { original = File.ReadAllBytes(file); } catch { return; }
        try
        {
            var doc = XDocument.Load(file, LoadOptions.PreserveWhitespace);
            var ours = doc.Root?.Element("GameProfiles")?.Elements("Profile").FirstOrDefault(p => (string?)p.Element("Title") == ProfileTitle);
            if (ours is null) return;
            if (ours.PreviousNode is XText indent) indent.Remove();
            ours.Remove();
            using var stream = new MemoryStream();
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(true), Indent = false })) doc.Save(writer);
            XDocument.Load(new MemoryStream(stream.ToArray()));
            File.WriteAllBytes(file, stream.ToArray());
            Log.Info($"[lossless] profile \"{ProfileTitle}\" removed from Lossless Scaling");
        }
        catch (Exception ex)
        {
            try { File.WriteAllBytes(file, original); } catch { }
            Log.Error("[lossless] profile could not be removed (file left as it was)", ex);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    internal static List<IntPtr> WindowsOf(uint pid)
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var p);
            if (p == pid) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
