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
    private bool _panelOpen;

    // What runs.
    private string? _written;  // the profile as last written
    private bool _ours;        // Sidebar started the running Lossless Scaling with its profile
    private DateTime _startedAt;

    public bool Active => _ours;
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
    public void Want(string? lsExe, IntPtr gameWindow, Dictionary<string, string>? profile)
    {
        lock (_gate) { _lsExe = lsExe; _gameWindow = gameWindow; _profile = profile; }
        _wake.Set();
    }

    public void PanelChanged(bool open)
    {
        lock (_gate) _panelOpen = open;
        _wake.Set();
    }

    private void Work()
    {
        while (!_stopping)
        {
            _wake.WaitOne(2000);
            if (_stopping) break;
            string? exe; Dictionary<string, string>? profile; IntPtr window; bool panel;
            lock (_gate) { exe = _lsExe; profile = _profile; window = _gameWindow; panel = _panelOpen; }
            try { Sync(exe, profile, window, panel); }
            catch (Exception ex) { Log.Error("[lossless] failed", ex); }
        }
    }

    private void Sync(string? exe, Dictionary<string, string>? profile, IntPtr window, bool panelOpen)
    {
        var wanted = profile is not null && exe is not null && !panelOpen;
        var running = Process.GetProcessesByName(ProcessName).Length > 0;
        if (!wanted)
        {
            if (_ours)
            {
                Log.Info(panelOpen && profile is not null ? "[lossless] closed while Sidebar's panel is out" : "[lossless] off: closed");
                CloseAll();
                _ours = false;
            }
            return;
        }
        var text = string.Join(";", profile!.Select(kv => kv.Key + "=" + kv.Value));
        if (_ours && text == _written && (running || DateTime.UtcNow < _startedAt.AddSeconds(20))) return; // still starting (Steam)

        // Settings change, panel gone, or Lossless Scaling ended: close, write, start again.
        CloseAll();
        _ours = false;
        if (!WriteProfile(profile!)) return;
        _written = text;
        try
        {
            // Always LosslessScaling.exe itself, never through Steam. Sidebar gives it 20 seconds to come up before it
            // checks again (1.4.3/1.4.4 checked every 2 seconds and started it again while it was still starting).
            Process.Start(new ProcessStartInfo(exe!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe!)! });
            _startedAt = DateTime.UtcNow;
            _ours = true;
            SetStatus("");
            Log.Info($"[lossless] started with the profile \"{ProfileTitle}\": {text}");
            var generation = ++_generation;
            new Thread(() => EnsureScaled(window, generation)) { IsBackground = true, Name = "Lossless Scaling scale" }.Start();
            new Thread(() => WatchCountdown(window, generation)) { IsBackground = true, Name = "Lossless Scaling countdown" }.Start();
            GiveFocusBack(window);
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
            SetStatus("Start Lossless Scaling once, then switch it on here again");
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
        lock (_countdownGate) { _generation++; Countdown?.Invoke(null); }
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            try
            {
                foreach (var hwnd in WindowsOf((uint)p.Id)) PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                if (!p.WaitForExit(4000)) { p.Kill(); p.WaitForExit(2000); Log.Info("[lossless] did not close; ended it"); }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    /// <summary>Lossless Scaling takes the focus when it starts; the game gets it back (auto scale waits for the game
    /// to be in front).</summary>
    private volatile int _generation; // a new start or a close ends the watch of the one before

    /// <summary>
    /// Watches whether Lossless Scaling's picture comes. After its countdown it has tried: no picture a few seconds
    /// later means it could not scale the game. If it never counted (see LsCountdown, which presses its Scale button),
    /// Sidebar presses its scale hotkey (as set in Lossless Scaling) with the game in front - once, and never after a
    /// countdown, as the hotkey switches scaling off as well as on.
    /// </summary>
    private void EnsureScaled(IntPtr game, int generation)
    {
        var deadline = DateTime.UtcNow.AddSeconds(AutoScaleWait);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(250);
            if (generation != _generation || !_ours || _stopping) return;
            if (PictureShown()) { Log.Info("[lossless] scaling"); return; }
            if (_countedFor == generation) deadline = new DateTime(Interlocked.Read(ref _countedAt), DateTimeKind.Utc).AddSeconds(6);
        }
        if (_countedFor == generation)
        {
            Log.Info("[lossless] no picture after its countdown");
            if (generation == _generation && _ours) SetStatus("Could not scale. Try to change settings");
            return;
        }
        if (generation != _generation || !_ours || _stopping || game == IntPtr.Zero || !IsWindow(game)) return;
        if (!ReadHotkey(out var key, out var modifiers)) { Log.Info("[lossless] no picture and no scale hotkey found in its settings"); return; }
        // Never while the panel is out: bringing the game to the front would push the panel away.
        if (PanelIsOpen) return;
        SetForegroundWindow(game);
        Thread.Sleep(150);
        PressHotkey(key, modifiers);
        Log.Info("[lossless] no countdown: scale hotkey pressed");
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(250);
            if (generation != _generation || !_ours) return;
            if (PictureShown()) { Log.Info("[lossless] scaling (hotkey)"); return; }
        }
        Log.Info("[lossless] still no picture after the hotkey");
        // Shown on the Lossless Scaling page: the game could not be scaled with these settings.
        if (generation == _generation && _ours) SetStatus("Could not scale. Try to change settings");
    }

    private readonly object _countdownGate = new(); // no number of a Lossless Scaling that is closed already

    private volatile int _countedFor; // the start whose countdown was seen
    private long _countedAt;          // when its last number came (UTC ticks)

    private void WatchCountdown(IntPtr game, int generation)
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
        try { LsCountdown.Watch(ProcessName, game, () => generation == _generation && !_stopping, n => Report(n)); }
        catch (Exception ex) { Log.Error("[lossless] countdown", ex); }
        finally { Report(null); }
    }

    /// <summary>Seconds after the start before Sidebar presses the hotkey: the auto scale delay plus a margin.</summary>
    public static int AutoScaleWait { get; set; } = 8;

    /// <summary>Lossless Scaling's picture window is on screen (on top of everything, not to be activated or clicked).</summary>
    private static bool PictureShown()
    {
        foreach (var p in Process.GetProcessesByName(ProcessName))
            using (p)
                foreach (var hwnd in WindowsOf((uint)p.Id))
                    if (IsWindowVisible(hwnd) && !IsUiWindow(hwnd)) return true;
        return false;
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
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);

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

    private bool PanelIsOpen { get { lock (_gate) return _panelOpen; } }

    private void GiveFocusBack(IntPtr game)
    {
        if (game == IntPtr.Zero) return;
        var until = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(100);
            if (PanelIsOpen) return; // the panel has the focus now: leave it there
            var front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out var pid);
            string? name = null;
            try { name = Process.GetProcessById((int)pid).ProcessName; } catch { }
            if (string.Equals(name, ProcessName, StringComparison.OrdinalIgnoreCase)) SetForegroundWindow(game);
        }
    }

    /// <summary>While Sidebar runs, Lossless Scaling is never seen: every window it shows is hidden at once.</summary>
    private void HideWindows()
    {
        while (!_stopping)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(ProcessName))
                {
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
