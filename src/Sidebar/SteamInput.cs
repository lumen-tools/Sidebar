using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// Steam reads the controller past Windows and follows it even when another program is in front. While the panel is out,
/// Steam is told (steam://forceinputappid, made by Valve) to use the controller layout of an app that has none, as
/// Special K does for its own menu: its interface and a game played with Steam Input get nothing. Closed, it goes back.
/// </summary>
internal sealed class SteamInput : IDisposable
{
    private const uint Nothing = 1157970;       // Special K's own entry in Steam, with an empty layout
    private const uint SteamInterface = 769;    // the layout of Steam's own interface

    private static string Marker => Path.Combine(AppPaths.DataDir, "steam-input-held");
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private volatile bool _running = true, _panel, _late;
    private bool _wanted => _panel || _late;
    private bool _held;

    /// <summary>True if a Steam started at this time can see the real controller. Set by App from ControllerBridge.</summary>
    public Func<DateTime, bool> SeesController = _ => false;

    public SteamInput()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.SteamInput" };
        _thread.Start();
        new Thread(WatchLate) { IsBackground = true, Name = "Sidebar.SteamLate" }.Start();
    }

    // ---------- Steam that has not noticed that it is no longer in front ----------
    //
    // Steam finds out by itself what is in front, and now and then only seconds later: until then it goes on being steered
    // behind the task view or Windows' question before Xbox mode. Which layout it uses at the moment is in its own log. Only if
    // that is still its interface's although one of these is in front, it is told to use none, until something else is in front.

    private const int LateMs = 200;

    private void WatchLate()
    {
        var since = 0L;
        while (_running)
        {
            Thread.Sleep(50);
            try
            {
                if (!OnSurface(Native.GetForegroundWindow())) { since = 0; if (_late) { _late = false; _signal.Set(); } continue; }
                if (since == 0) since = Environment.TickCount64;
                if (_late || _panel || Environment.TickCount64 - since < LateMs || !ThinksItIsInFront()) continue;
                Log.Info($"[steam] still takes itself for the program in front {Environment.TickCount64 - since} ms after {Native.ClassOf(Native.GetForegroundWindow())} came: it is given no controller until something else is in front");
                _late = true;
                _signal.Set();
            }
            catch (Exception ex) { Log.Once("steam-late", "[steam] could not be asked what it takes for the program in front: " + ex.Message); Thread.Sleep(1000); }
        }
    }

    /// <summary>The task view, or a window of the Game Bar that is really in front (Windows' question before Xbox mode).</summary>
    private static bool OnSurface(IntPtr front) => front != IntPtr.Zero && (Native.IsTaskView(front, RealPad.InXboxMode)
        || Path.GetFileName(Native.GetProcessPath(Native.PidOf(front)) ?? "").Equals("GameBar.exe", StringComparison.OrdinalIgnoreCase));

    private string? _log;
    private long _logLength = -1;
    private bool _logSays;

    private bool ThinksItIsInFront()
    {
        if (_log is null)
        {
            using var steam = Steam();
            if (Path.GetDirectoryName(steam?.MainModule?.FileName) is not { } folder) return false;
            _log = Path.Combine(folder, "logs", "controller_ui.txt");
        }
        if (!File.Exists(_log)) return false;
        using var file = new FileStream(_log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length == _logLength) return _logSays;
        _logLength = file.Length;
        file.Seek(-Math.Min(file.Length, 16384), SeekOrigin.End);
        using var reader = new StreamReader(file);
        return _logSays = IsItsInterface(reader.ReadToEnd().Split('\n'));
    }

    /// <summary>From the end of Steam's log: the layout in use is that of its own interface.</summary>
    internal static bool IsItsInterface(IEnumerable<string> lines)
    {
        var its = false;
        foreach (var line in lines)
            if (line.Contains("Reverting to default", StringComparison.Ordinal) || line.Contains("Controller 0 disconnected", StringComparison.Ordinal)) its = false;
            else if (line.Contains("] Loaded Config for ", StringComparison.Ordinal) && line.IndexOf("App ID ", StringComparison.Ordinal) is > 0 and var at)
                its = line.AsSpan(at + 7).StartsWith("769,", StringComparison.Ordinal);
        return its;
    }

    public void PanelChanged(bool open)
    {
        // Told again although nothing changed (the button that closed the panel is let go): that must not cut GiveBack's pause short.
        if (!open && !_panel) return;
        _panel = open;
        _signal.Set();
    }

    /// <summary>Waits, but not when the panel opens again or Sidebar ends.</summary>
    private void Pause(int ms)
    {
        for (var until = Environment.TickCount64 + ms; !_wanted && Environment.TickCount64 < until; ) Thread.Sleep(20);
    }

    /// <summary>Nothing is in front yet, or still the panel that is just closing.</summary>
    private static bool Changing() => Native.GetForegroundWindow() is var front && (front == IntPtr.Zero || Native.PidOf(front) == Environment.ProcessId);

    private void Loop()
    {
        try { if (File.Exists(Marker)) { _held = true; GiveBack(); } } // Sidebar ended without giving it back
        catch (Exception ex) { Log.Error("[steam] controller could not be given back", ex); }
        while (_running)
        {
            _signal.WaitOne();
            try
            {
                if (!_running) break;
                if (_wanted && !_held) Hold();
                else if (!_wanted && _held)
                {
                    // The focus is back at the game or Steam first, and the button that closed the panel is let go.
                    Pause(200);
                    for (var until = Environment.TickCount64 + 1500; !_wanted && Changing() && Environment.TickCount64 < until; ) Thread.Sleep(20);
                    if (!_wanted) GiveBack();
                }
            }
            catch (Exception ex) { Log.Error("[steam] controller layout could not be changed", ex); }
        }
    }

    private void Hold()
    {
        using var steam = Steam();
        if (steam is null || !_late && !SeesController(steam.StartTime.ToUniversalTime())) return;
        File.WriteAllText(Marker, "");
        _held = true;
        if (Tell(steam, Nothing)) Log.Once("steam-held", "[steam] panel open or Steam too late: it does not follow the controller");
    }

    private void GiveBack()
    {
        using var steam = Steam();
        if (steam is not null)
        {
            // Steam does not always choose anew on 0 ("whatever is in front"), so it is told once what is in front.
            var app = SteamInFront() ? SteamInterface : RunningApp();
            if (app != 0) { Tell(steam, app); Pause(500); if (_wanted && _running) { Tell(steam, Nothing); return; } }
            Tell(steam, 0);
        }
        _held = false;
        File.Delete(Marker);
        if (_wanted) _signal.Set(); // opened again meanwhile
    }

    /// <summary>
    /// The running Steam: the oldest one. Every steam:// link starts a second steam.exe that only passes it on and ends;
    /// taken for Steam itself, its end looked like Steam's.
    /// </summary>
    internal static Process? Steam()
    {
        using var me = Process.GetCurrentProcess();
        Process? found = null;
        var since = DateTime.MaxValue;
        foreach (var p in Process.GetProcessesByName("steam"))
        {
            try
            {
                if (p.SessionId == me.SessionId && !p.HasExited && p.StartTime is var started && started < since)
                {
                    found?.Dispose();
                    (found, since) = (p, started);
                    continue;
                }
            }
            catch { } // ended just now
            p.Dispose();
        }
        return found;
    }

    private static bool SteamInFront()
    {
        try
        {
            using var p = Process.GetProcessById((int)Native.PidOf(Native.GetForegroundWindow()));
            return p.ProcessName.ToLowerInvariant() is "steam" or "steamwebhelper";
        }
        catch { return false; }
    }

    private static uint RunningApp()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        return k?.GetValue("RunningAppID") is int id ? unchecked((uint)id) : 0;
    }

    /// <summary>
    /// Hands the running Steam a command, the way its own links do: a second steam.exe passes it on and ends. Started with
    /// Steam's own rights, not with Sidebar's administrator rights.
    /// </summary>
    private static bool Tell(Process steam, uint app)
    {
        var exe = steam.MainModule?.FileName;
        if (exe is null) return false;
        if (!OpenProcessToken(steam.Handle, 0x000B /* DUPLICATE | ASSIGN_PRIMARY | QUERY */, out var token)) throw new System.ComponentModel.Win32Exception();
        try
        {
            if (!DuplicateTokenEx(token, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2 /* impersonation */, 1 /* primary */, out var own)) throw new System.ComponentModel.Win32Exception();
            try
            {
                var info = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = 1 /* USESHOWWINDOW */ }; // hidden
                if (!CreateProcessWithTokenW(own, 0, exe, new StringBuilder($"\"{exe}\" -- steam://forceinputappid/{app}"), 0, IntPtr.Zero, Path.GetDirectoryName(exe), ref info, out var process))
                    throw new System.ComponentModel.Win32Exception();
                // One after the other: two of them on their way at once can arrive in the wrong order, and Steam then kept
                // ignoring the controller until another window came to the front.
                WaitForSingleObject(process.hProcess, 1000);
                Native.CloseHandle(process.hThread);
                Native.CloseHandle(process.hProcess);
                return true;
            }
            finally { Native.CloseHandle(own); }
        }
        finally { Native.CloseHandle(token); }
    }

    public void Dispose()
    {
        _running = false;
        _panel = _late = false;
        _signal.Set();
        if (!_thread.Join(1500)) return; // the next start gives it back (Marker)
        try { if (_held) GiveBack(); } catch (Exception ex) { Log.Error("[steam] controller could not be given back", ex); }
    }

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
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, uint logon, string application, StringBuilder commandLine, uint flags, IntPtr environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION process);
}
