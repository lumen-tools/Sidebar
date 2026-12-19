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
    };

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
    }

    private void OnForegroundChanged(IntPtr hook, uint type, IntPtr hwnd, int obj, int child, uint thread, uint time) => Update(hwnd);

    private void Update(IntPtr hwnd)
    {
        var game = Identify(hwnd);
        if (game is null) return; // desktop, shell or our own window: keep the last game
        if (Current is not null && string.Equals(Current.Exe, game.Exe, StringComparison.OrdinalIgnoreCase) && Current.Window == game.Window) return;
        Current = game;
        Changed?.Invoke(game);
    }

    /// <summary>Called when the remembered game window no longer exists.</summary>
    public void ForgetIfClosed()
    {
        if (Current is not null && !Native.IsWindow(Current.Window))
        {
            Current = null;
            Changed?.Invoke(null);
        }
    }

    private GameInfo? Identify(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == Native.GetShellWindow()) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == _ownPid) return null;

        var path = Native.GetProcessPath(pid);
        if (path is null) return null;
        var exe = System.IO.Path.GetFileName(path);
        if (NotGames.Contains(exe)) return null;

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
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
    }
}
