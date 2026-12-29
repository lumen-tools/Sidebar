using System.Diagnostics;
using System.IO;

namespace Sidebar;

public sealed record GameInfo(string Exe, string Name, string Path, IntPtr Window);

/// <summary>
/// Follows the foreground window and remembers the last one that could be a game. The panel's own window,
/// the desktop and the taskbar never count, so opening the panel keeps the game it was opened over.
/// What a game is, Sidebar's LT MangoHud decides by RTSS's rules (game_detect.h there, see DetectedGames), and nothing here
/// adds to them. The list below is for two other things: a launcher or browser that comes up over a running game does not
/// take scaling and frame generation away from it, and it stands in while the frames cannot be counted.
/// </summary>
public sealed class GameTracker : IDisposable
{
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SearchHost.exe",
        "SearchApp.exe", "TextInputHost.exe", "LockApp.exe", "GameBar.exe", "GameBarFTServer.exe",
        "XboxGameBarWidgets.exe", "ApplicationFrameHost.exe", "Sidebar.exe", "SidebarStart.exe", "msedgewebview2.exe",
        // Sidebar's own engines
        "WinGlass.exe", "LTMangoHudWindows.exe", "RTSS.exe", "EncoderServer.exe", "EncoderServer64.exe",
        "RTSSHooksLoader.exe", "RTSSHooksLoader64.exe",
        // Browsers, launchers and tools: a window of theirs in front keeps the game (like Lossless Scaling,
        // frame generation and scaling stay on the game instead of jumping to them)
        "firefox.exe", "chrome.exe", "msedge.exe", "opera.exe", "brave.exe", "vivaldi.exe", "librewolf.exe", "waterfox.exe",
        "steam.exe", "steamwebhelper.exe", "EpicGamesLauncher.exe", "EpicWebHelper.exe", "GalaxyClient.exe",
        "GalaxyClient Helper.exe", "Battle.net.exe", "EADesktop.exe", "EABackgroundService.exe", "UbisoftConnect.exe",
        "upc.exe", "Playnite.DesktopApp.exe", "heroic.exe", "LosslessScaling.exe",
        "Discord.exe", "Spotify.exe", "Teams.exe", "ms-teams.exe", "WhatsApp.exe", "Telegram.exe", "Signal.exe",
        "HWiNFO64.exe", "HWiNFO32.exe", "MSIAfterburner.exe", "SnippingTool.exe", "ScreenClippingHost.exe",
        "ScreenSketch.exe", "Taskmgr.exe", "obs64.exe", "obs32.exe", "Code.exe", "notepad.exe", "Notepad++.exe",
        "mmc.exe", "SystemSettings.exe", "control.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "WindowsTerminal.exe",
        "OpenConsole.exe", "conhost.exe", "regedit.exe", "dllhost.exe", "rundll32.exe", "consent.exe",
        "CHXSmartScreen.exe", "smartscreen.exe", // Windows asking before an unknown program starts
        "Nextcloud.exe", "OneDrive.exe", "AppCloser.exe", "Live.Meter.exe", "Live Meter.exe", "LiveMeter.exe", "LiveMeterUIAccess.exe", "VirtualSurroundHost.exe", "Skylight Horizon 360.exe", "VBCABLE_AsioBridge.exe",
        // Launchers' overlays and helpers that come to the front over a running game (Rockstar's Social Club over RDR2)
        "SocialClubHelper.exe", "RockstarService.exe", "Launcher.exe", "LauncherPatcher.exe", "GameOverlayUI.exe",
        "EOSOverlayRenderer-Win64-Shipping.exe", "EpicOnlineServicesUIHelper.exe", "EALauncher.exe", "Origin.exe",
        "UplayWebCore.exe", "Battle.net Helper.exe", "XboxPcApp.exe", "XboxPcAppFT.exe", "GamingServicesUI.exe",
        // Store apps
        "CalculatorApp.exe", "Calculator.exe", "Time.exe", "WindowsCamera.exe", "WinStore.App.exe", "Microsoft.Photos.exe",
        "Video.UI.exe", "Microsoft.Media.Player.exe", "WWAHost.exe",
    };

    /// <summary>Names of launchers, helpers and crash reporters: no game, whatever the store.</summary>
    private static bool LooksLikeHelper(string exe) =>
        exe.Contains("Launcher", StringComparison.OrdinalIgnoreCase) || exe.Contains("Helper", StringComparison.OrdinalIgnoreCase)
        || exe.Contains("CrashReport", StringComparison.OrdinalIgnoreCase) || exe.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase)
        || exe.Contains("Overlay", StringComparison.OrdinalIgnoreCase) || exe.Contains("Updater", StringComparison.OrdinalIgnoreCase);

    // Smaller windows (tooltips, dialogs) of a game are not the one to scale.
    private const int MinGameWidth = 640, MinGameHeight = 360;

    private readonly Native.WinEventDelegate _callback; // kept in a field so the GC never collects it
    private readonly IntPtr _hook;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    public GameInfo? Current { get; private set; }
    public event Action<GameInfo?>? Changed;

    public GameTracker()
    {
        _callback = OnForegroundChanged;
        _hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _callback, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        Update(Native.GetForegroundWindow());
        // A window in front that draws no frames yet: a game as soon as it does.
        _wait = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _wait.Tick += (_, _) =>
        {
            if (_waiting == IntPtr.Zero) return;
            var front = Native.GetForegroundWindow();
            if (front == _waiting && IsGame(Native.PidOf(front))) Update(front);
        };
        _wait.Start();
        // Games often make a new window (switching between window and full screen, after a launcher or a loading
        // screen). Checked every second, so Frame Gen, scaling and the shader follow the game to its new window.
        _watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _watch.Tick += (_, _) => { FollowOrForget(); try { FindStarted(); BringToFront(); } catch (Exception ex) { Log.Once("game-start", "[game] a starting game could not be checked: " + ex.Message); } };
        _watch.Start();
    }

    private readonly System.Windows.Threading.DispatcherTimer _watch, _wait;
    private IntPtr _waiting; // the window in front that is no game so far

    // The counting takes a moment to start, and pauses while Windows' frame events are started again: for that long no
    // new game is taken. Without it for longer, every larger window that is not on the list counts, as before.
    private static readonly TimeSpan CountingPause = TimeSpan.FromSeconds(30) /* a PC that is just starting takes its time */;
    private DateTime _countedAt = DateTime.UtcNow;

    private bool IsGame(uint pid)
    {
        if (DetectedGames.Read() is { } games) { _countedAt = DateTime.UtcNow; return games.Contains(pid); }
        if (DateTime.UtcNow - _countedAt < CountingPause) return false;
        Log.Once("game-detect", "[game] frames are not counted: games are recognized by their window only");
        return true;
    }

    private void OnForegroundChanged(IntPtr hook, uint type, IntPtr hwnd, int obj, int child, uint thread, uint time) => Update(hwnd);

    private void Update(IntPtr hwnd)
    {
        var game = Identify(hwnd);
        _waiting = IntPtr.Zero;
        if (game is null)
        {
            if (Native.IsAppFrame(hwnd)) _waiting = hwnd; // a Store app may only just come into its frame
            return; // desktop, shell or our own window: keep the last game
        }
        if (Current is not null && string.Equals(Current.Path, game.Path, StringComparison.OrdinalIgnoreCase))
        {
            // Another window of the present game needs no frames first; a small one leaves the game's own in place.
            if (Current.Window != hwnd && Native.IsWindow(Current.Window) && !IsLargeWindow(hwnd)) return;
        }
        else
        {
            if (!IsGame(Native.PidOf(hwnd)) || (DetectedGames.Read() is null && (OnDesktopList(game.Exe) || !IsLargeWindow(hwnd))))
            {
                _waiting = hwnd;
                return;
            }
            // A launcher, browser or tool over a running game: scaling and frame generation stay on the game.
            if (Current is not null && Native.IsWindow(Current.Window) && !OnDesktopList(Current.Exe) && OnDesktopList(game.Exe)) return;
        }
        if (Current is not null && string.Equals(Current.Exe, game.Exe, StringComparison.OrdinalIgnoreCase) && Current.Window == game.Window) return;
        Current = game;
        Started(game);
        Changed?.Invoke(game);
    }

    // ---------- a game that starts ----------
    // Windows does not always put a game in front when it starts: its launcher can leave the focus on the desktop or on
    // the program that was used before (Red Dead Redemption 2 in a window). Nothing of Sidebar came up then until the
    // user clicked into the game. So new windows are looked at too, and the game gets the focus while it starts.

    private static readonly TimeSpan StartTime = TimeSpan.FromMinutes(3);
    private static readonly int[] UserKeys = [0x01, 0x02, 0x04 /* mouse */, 0x09, 0x0D, 0x1B, 0x20, 0x12 /* Alt */, 0x5B, 0x5C /* Windows */];
    private readonly Dictionary<uint, DateTime> _started = []; // when a process was started, as far as looked up
    private uint _startingPid;       // the game that starts at the moment (0: none, or left alone)
    private uint _startedPid;        // the last one, looked after once only
    private DateTime _startingSince, _frontSince;
    private int _broughtToFront;

    private DateTime StartOf(uint pid)
    {
        if (_started.TryGetValue(pid, out var at)) return at;
        try { using var p = Process.GetProcessById((int)pid); at = p.StartTime; } catch { at = DateTime.MinValue; }
        if (_started.Count > 2000) _started.Clear();
        return _started[pid] = at;
    }

    /// <summary>
    /// A game's window that has come up without being in front: of a program started in the last minutes.
    /// </summary>
    private void FindStarted()
    {
        if (_panelOpen || (Current is not null && Native.IsWindow(Current.Window))) return;
        List<(IntPtr Window, uint Pid)> fresh = [];
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return true;
            var pid = Native.PidOf(hwnd);
            if (pid != 0 && pid != _ownPid && DateTime.Now - StartOf(pid) < StartTime) fresh.Add((hwnd, pid));
            return true;
        }, IntPtr.Zero);
        if (fresh.Count == 0) return;
        foreach (var (window, pid) in fresh)
        {
            if (!IsGame(pid) || (DetectedGames.Read() is null && !CoversScreen(window))) continue;
            if (Identify(window) is not { } game || OnDesktopList(game.Exe) || !IsLargeWindow(window)) continue; // gets no focus unasked
            Log.Info($"[game] {game.Exe} has started without coming to the front");
            Update(window);
            return;
        }
    }

    private static bool CoversScreen(IntPtr window)
    {
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        return Native.GetWindowRect(window, out var r) && Native.GetMonitorInfo(Native.MonitorOf(window), ref info)
            && r.Left <= info.rcMonitor.Left && r.Top <= info.rcMonitor.Top && r.Right >= info.rcMonitor.Right && r.Bottom >= info.rcMonitor.Bottom;
    }

    private void Started(GameInfo game)
    {
        var pid = Native.PidOf(game.Window);
        if (pid == 0 || pid == _startedPid) return;
        _startedPid = pid;
        _startingPid = DateTime.Now - StartOf(pid) < StartTime ? pid : 0; // not one that ran before Sidebar
        _startingSince = DateTime.UtcNow;
        _frontSince = DateTime.MinValue;
        _broughtToFront = 0;
        foreach (var key in UserKeys) GetAsyncKeyState(key); // forgets the click that started the game
    }

    /// <summary>
    /// Gives the starting game the focus, at most three times in its first half minute, and never once the user has
    /// clicked or pressed a key: who goes somewhere else meanwhile is left alone.
    /// </summary>
    private void BringToFront()
    {
        if (_startingPid == 0) return;
        var now = DateTime.UtcNow;
        if (now - _startingSince > TimeSpan.FromSeconds(30) || _broughtToFront >= 3 || Current is null || UserKeys.Any(key => GetAsyncKeyState(key) != 0))
        { _startingPid = 0; return; }
        if (_panelOpen || Native.PidOf(Current.Window) != _startingPid) return;
        var front = Native.GetForegroundWindow();
        if (Native.PidOf(front) == _startingPid)
        {
            // In front for good. (It can lose the focus once more right after it came.)
            if (_frontSince == DateTime.MinValue) _frontSince = now;
            else if (now - _frontSince > TimeSpan.FromSeconds(8)) _startingPid = 0;
            return;
        }
        _frontSince = DateTime.MinValue;
        // Without counted frames it may be any program. And Windows' own full screen surfaces (task view, Game Bar) were
        // opened by the user, with a controller too.
        if (DetectedGames.Read() is null) return;
        if (IsWindowsSurface(front) || Native.IsTaskView(front, RealPad.InXboxMode) || GameBarWatch.IsOpenNow) { _startingPid = 0; return; }
        if (Native.ClassOf(front) == "ForegroundStaging") return; // Explorer, for a moment, while the task view opens
        if (now - _startingSince < TimeSpan.FromSeconds(1) || Native.IsIconic(Current.Window) || !IsWindowVisible(Current.Window)) return;
        _broughtToFront++;
        var name = System.IO.Path.GetFileName(Native.GetProcessPath(Native.PidOf(front)) ?? "") is { Length: > 0 } n ? n : "no program";
        Log.Info($"[game] {Current.Exe} has just started, but {name} is in front: the game gets the focus");
        Native.SetForegroundWindow(Current.Window);
    }

    private static bool IsWindowsSurface(IntPtr window) =>
        System.IO.Path.GetFileName(Native.GetProcessPath(Native.PidOf(window)) ?? "").ToLowerInvariant()
            is "shellhost.exe" or "shellexperiencehost.exe" or "startmenuexperiencehost.exe" or "searchhost.exe" or "gamebar.exe" or "xboxpcapp.exe" or "xboxpcappce.exe";

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    /// <summary>Checks the remembered game window (also when the panel opens).</summary>
    public void ForgetIfClosed() => FollowOrForget();

    /// <summary>
    /// The remembered game window is gone: another window of the same game takes its place (the one in front if it is
    /// the game's, else its largest), and only when the game has no window left is it forgotten.
    /// </summary>
    private void FollowOrForget()
    {
        if (Current is null || Native.IsWindow(Current.Window)) { _goneSince = null; return; }
        var old = Current;
        var next = Identify(Native.GetForegroundWindow()) is { } front && string.Equals(front.Path, old.Path, StringComparison.OrdinalIgnoreCase)
            && IsLargeWindow(front.Window) ? front
            : LargestWindowOf(old.Path);
        if (next is null)
        {
            // No new window yet: while the game is still running (it is between two windows, e.g. switching display
            // mode or loading), it is kept, so its per-game settings stay on; forgotten only once it has ended or
            // has shown no window for 15 seconds.
            // An exclusive full screen game can close its window when the panel takes the focus: then it is kept until it
            // ends, however long the panel is out (or the desktop is looked at after it).
            if (_goneSince is null) _goneForPanel = PanelOpen || DateTime.UtcNow - _panelClosedAt < TimeSpan.FromSeconds(3);
            _goneSince ??= DateTime.UtcNow;
            if (ProcessRunning(old.Path) && (_goneForPanel || DateTime.UtcNow - _goneSince < TimeSpan.FromSeconds(15))) return;
        }
        else Log.Info($"[game] {old.Exe} has a new window");
        _goneSince = null;
        Current = next;
        if (next is not null) Started(next);
        Changed?.Invoke(next);
    }

    private DateTime? _goneSince;
    private bool _goneForPanel; // the window went away because of the panel
    private bool _panelOpen;
    private DateTime _panelClosedAt;

    /// <summary>Set by the app as the panel comes and goes.</summary>
    public bool PanelOpen
    {
        get => _panelOpen;
        set
        {
            if (_panelOpen && !value) _panelClosedAt = DateTime.UtcNow;
            _panelOpen = value;
        }
    }

    private static bool ProcessRunning(string path)
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(path)))
                using (p)
                    if (!p.HasExited) return true;
        }
        catch { }
        return false;
    }

    private GameInfo? LargestWindowOf(string path)
    {
        GameInfo? best = null;
        long bestArea = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (!IsLargeWindow(hwnd)) return true;
            var info = Identify(hwnd);
            if (info is null || !string.Equals(info.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            if (!Native.GetClientRect(hwnd, out var r)) return true;
            var area = Math.Max(1, (long)(r.Right - r.Left) * (r.Bottom - r.Top)); // minimized: none, but still the game's
            if (area > bestArea) { bestArea = area; best = info; }
            return true;
        }, IntPtr.Zero);
        return best;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);

    private GameInfo? Identify(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == Native.GetShellWindow()) return null;
        var pid = Native.PidOf(hwnd);
        if (pid == 0 || pid == _ownPid) return null;

        var path = Native.GetProcessPath(pid);
        if (path is null) return null;
        var exe = System.IO.Path.GetFileName(path);
        return new GameInfo(exe, FriendlyName(path, exe), path, hwnd);
    }

    internal static bool OnDesktopList(string exe) =>
        NotGames.Contains(exe) || LooksLikeHelper(exe) || exe.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private static bool IsLargeWindow(IntPtr hwnd)
    {
        if ((Native.GetWindowLongPtr(hwnd, -20 /* GWL_EXSTYLE */).ToInt64() & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return false;
        // A minimized window has no size of its own.
        return Native.IsIconic(hwnd) || !Native.GetClientRect(hwnd, out var client)
            || (client.Right - client.Left >= MinGameWidth && client.Bottom - client.Top >= MinGameHeight);
    }

    private static string FriendlyName(string path, string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var name = !string.IsNullOrWhiteSpace(info.ProductName) ? info.ProductName : info.FileDescription;
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        }
        catch { }
        return System.IO.Path.GetFileNameWithoutExtension(exe);
    }

    public void Dispose()
    {
        _watch.Stop();
        _wait.Stop();
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
    }
}
