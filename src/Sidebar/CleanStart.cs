using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Sidebar;

/// <summary>
/// Starts a program without Sidebar's uiAccess. Every program Sidebar starts inherits it, and its topmost windows then lie above
/// all of Windows: WinGlass's and Lossless Scaling's picture covered the on-screen keyboard, the task view, Start and the Game
/// Bar. With this they lie above the game only. The rights are Sidebar's own otherwise (elevated, the same user).
/// </summary>
internal static class CleanStart
{
    /// <summary>For tests.</summary>
    internal static bool Off { get; set; }

    /// <summary>Not activated: shown, but the window in front keeps the focus.</summary>
    public static Process Run(string exe, IEnumerable<string> arguments, bool noWindow = false, bool notActivated = false)
    {
        var line = new StringBuilder(Quote(exe));
        foreach (var argument in arguments) line.Append(' ').Append(Quote(argument));
        var info = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        if (notActivated) (info.dwFlags, info.wShowWindow) = (1 /* STARTF_USESHOWWINDOW */, 4 /* SW_SHOWNOACTIVATE */);
        var flags = noWindow ? 0x08000000u /* CREATE_NO_WINDOW */ : 0;
        var folder = Path.GetDirectoryName(exe);
        var token = Token();
        try
        {
            if (token == IntPtr.Zero || !CreateProcessAsUserW(token, exe, line, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, folder, ref info, out var made))
            {
                // Better above everything than not there at all.
                if (token != IntPtr.Zero) Log.Once("clean-start", $"[start] {Path.GetFileName(exe)} could not be started without uiAccess (Windows error {Marshal.GetLastWin32Error()}): with it");
                if (!CreateProcessW(exe, line, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, folder, ref info, out made))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            // Taken while the handle is still open, so that the id cannot be another program's.
            var process = Process.GetProcessById(made.dwProcessId);
            _ = process.SafeHandle; // for the exit code later
            Native.CloseHandle(made.hThread);
            Native.CloseHandle(made.hProcess);
            return process;
        }
        finally { if (token != IntPtr.Zero) Native.CloseHandle(token); }
    }

    /// <summary>A copy of Sidebar's own token without uiAccess. Zero: Sidebar has none itself, or Windows refused.</summary>
    private static IntPtr Token()
    {
        if (Off || !UiAccess.Active()) return IntPtr.Zero;
        if (!OpenProcessToken(GetCurrentProcess(), 0x000F01FF /* all */, out var own)) { Refused("opened"); return IntPtr.Zero; }
        try
        {
            if (!DuplicateTokenEx(own, 0x000F01FF, IntPtr.Zero, 0, 1 /* TokenPrimary */, out var copy)) { Refused("copied"); return IntPtr.Zero; }
            var none = 0;
            if (SetTokenInformation(copy, 26 /* TokenUIAccess */, ref none, 4)) return copy;
            Refused("changed");
            Native.CloseHandle(copy);
            return IntPtr.Zero;
        }
        finally { Native.CloseHandle(own); }

        static void Refused(string what) => Log.Once("clean-start", $"[start] Sidebar's token could not be {what} (Windows error {Marshal.GetLastWin32Error()}): programs start with uiAccess");
    }

    /// <summary>As the C runtime and .NET read it back.</summary>
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"')) return argument;
        var text = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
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

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetTokenInformation(IntPtr token, int cls, ref int value, int length);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION process);
}
