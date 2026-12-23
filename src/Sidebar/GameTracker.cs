using System.Diagnostics;
using System.IO;

namespace Sidebar;

public sealed record GameInfo(string Exe, string Name, string Path, IntPtr Window);

/// <summary>
/// Follows the foreground window and remembers the last one that could be a game. The panel's own window,
/// the desktop and the taskbar never count, so opening the panel keeps the game it was opened over.
/// </summary>
public sealed class GameTracker : IDisposable
{
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SearchHost.exe",
        "SearchApp.exe", "TextInputHost.exe", "LockApp.exe", "GameBar.exe", "GameBarFTServer.exe",
        "XboxGameBarWidgets.exe", "ApplicationFrameHost.exe", "Sidebar.exe", "msedgewebview2.exe",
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
        "Nextcloud.exe", "OneDrive.exe", "AppCloser.exe", "Live.Meter.exe", "VirtualSurroundHost.exe", "Skylight Horizon 360.exe", "VBCABLE_AsioBridge.exe",
        // Launchers' overlays and helpers that come to the front over a running game (Rockstar's Social Club over RDR2)
        "SocialClubHelper.exe", "RockstarService.exe", "Launcher.exe", "LauncherPatcher.exe", "GameOverlayUI.exe",
        "EOSOverlayRenderer-Win64-Shipping.exe", "EpicOnlineServicesUIHelper.exe", "EALauncher.exe", "Origin.exe",
        "UplayWebCore.exe", "Battle.net Helper.exe", "XboxPcApp.exe", "XboxPcAppFT.exe", "GamingServicesUI.exe",
    };

    /// <summary>Names of launchers, helpers and crash reporters: no game, whatever the store.</summary>
    private static bool LooksLikeHelper(string exe) =>
        exe.Contains("Launcher", StringComparison.OrdinalIgnoreCase) || exe.Contains("Helper", StringComparison.OrdinalIgnoreCase)
        || exe.Contains("CrashReport", StringComparison.OrdinalIgnoreCase) || exe.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase)
        || exe.Contains("Overlay", StringComparison.OrdinalIgnoreCase) || exe.Contains("Updater", StringComparison.OrdinalIgnoreCase);

    // Small windows (tooltips, sensor pop-ups, dialogs) are no game either.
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
        // Games often make a new window (switching between window and full screen, after a launcher or a loading
        // screen). Checked every second, so Frame Gen, scaling and the shader follow the game to its new window.
        _watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _watch.Tick += (_, _) => FollowOrForget();
        _watch.Start();
    }

    private readonly System.Windows.Threading.DispatcherTimer _watch;

    private void OnForegroundChanged(IntPtr hook, uint type, IntPtr hwnd, int obj, int child, uint thread, uint time) => Update(hwnd);

    private void Update(IntPtr hwnd)
    {
        var game = Identify(hwnd);
        if (game is null) return; // desktop, shell or our own window: keep the last game
        if (Current is not null && string.Equals(Current.Exe, game.Exe, StringComparison.OrdinalIgnoreCase) && Current.Window == game.Window) return;
        Current = game;
        Changed?.Invoke(game);
    }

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
            ? front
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
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == _ownPid) return null;

        var path = Native.GetProcessPath(pid);
        if (path is null) return null;
        var exe = System.IO.Path.GetFileName(path);
        if (NotGames.Contains(exe) || LooksLikeHelper(exe) || exe.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return null;
        // A minimized window has no size of its own.
        if (!Native.IsIconic(hwnd) && Native.GetClientRect(hwnd, out var client) && (client.Right - client.Left < MinGameWidth || client.Bottom - client.Top < MinGameHeight))
            return null;
        if ((Native.GetWindowLongPtr(hwnd, -20 /* GWL_EXSTYLE */).ToInt64() & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return null;

        return new GameInfo(exe, FriendlyName(path, exe), path, hwnd);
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
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
    }
}
