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
            var ours = profiles.Elements("Profile").FirstOrDefault(p => (string?)p.Element("Title") == ProfileTitle);
            if (ours is null)
            {
                var template = profiles.Elements("Profile").FirstOrDefault(p => p.Element("Path") is not null)
                               ?? profiles.Elements("Profile").FirstOrDefault()
                               ?? throw new InvalidDataException("no profile to copy the layout from");
                ours = new XElement(template);
                ours.Element("Title")!.Value = ProfileTitle;
                if (ours.Element("Path") is null) ours.Element("Title")!.AddAfterSelf(new XElement("Path"));
                var last = profiles.Elements("Profile").Last();
                last.AddAfterSelf(ours);
                // the same indentation as the other profiles
                if (last.PreviousNode is XText indent) last.AddAfterSelf(new XText(indent.Value));
                Log.Info($"[lossless] profile \"{ProfileTitle}\" added to Lossless Scaling");
            }
            foreach (var (name, value) in values)
            {
                var element = ours.Element(name);
                if (element is null) ours.Add(element = new XElement(name));
                element.Value = value;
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
    private static void CloseAll()
    {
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
    private static void GiveFocusBack(IntPtr game)
    {
        if (game == IntPtr.Zero) return;
        var until = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(100);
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
        if ((ex & (0x20 /* TRANSPARENT */ | 0x08000000 /* NOACTIVATE */ | 0x8 /* TOPMOST */)) != 0) return false;
        return GetWindowTextLengthW(hwnd) > 0;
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

    private static List<IntPtr> WindowsOf(uint pid)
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
