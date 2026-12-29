using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// "UIAccess": windows of such a program live in a band above all normal windows (as the on-screen keyboard), so the
/// panel also shows over games in full screen. Windows grants it only to a signed program in Program Files that is
/// started through the shell, never directly (Task Scheduler, CreateProcess). Sidebar.exe asks for it;
/// SidebarStart.exe is the same program without it and starts Sidebar.exe through the shell (and runs Sidebar itself
/// when that is not possible, so Sidebar always starts).
/// </summary>
internal static class UiAccess
{
    public static string MainExe => Path.Combine(AppContext.BaseDirectory, "Sidebar.exe");

    /// <summary>SidebarStart.exe if the build has it, else Sidebar.exe (a build without the starter).</summary>
    public static string StarterExe
    {
        get
        {
            var starter = Path.Combine(AppContext.BaseDirectory, "SidebarStart.exe");
            return File.Exists(starter) ? starter : MainExe;
        }
    }

    public static bool IsStarter =>
        Path.GetFileName(Environment.ProcessPath ?? "").Equals("SidebarStart.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts Sidebar.exe with the same arguments through the shell. False if Windows refused it.</summary>
    public static bool StartMain(string[] args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(MainExe, string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)))
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
            });
            return p is not null;
        }
        catch (Exception ex)
        {
            // Not signed or trusted, or not in Program Files: Sidebar runs without uiAccess (as before).
            Log.Error("Sidebar could not start with uiAccess; it runs without it (the panel stays below full screen games)", ex);
            return false;
        }
    }

    /// <summary>Whether this process has uiAccess (for the log).</summary>
    public static bool Active()
    {
        try
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0008 /* TOKEN_QUERY */, out var token)) return false;
            try { return GetTokenInformation(token, 26 /* TokenUIAccess */, out var value, 4, out _) && value != 0; }
            finally { CloseHandle(token); }
        }
        catch { return false; }
    }

    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int length, out int returned);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
