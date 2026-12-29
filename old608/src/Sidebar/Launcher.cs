using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// Starting Sidebar from the Start menu (or a second time): Sidebar itself runs elevated, the shortcut does not.
/// The launcher opens the panel of the running Sidebar, or starts Sidebar through its scheduled task
/// (highest privileges, no UAC prompt), and asks Windows for elevation only when there is no task.
/// </summary>
internal static class Launcher
{
    public const string OpenEventName = @"Local\Sidebar.Open";
    public const string QuitEventName = @"Local\Sidebar.Quit";

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Runs in place of the app when Sidebar was started without elevation.</summary>
    public static int Run(string[] args)
    {
        if (args.Contains("--autostart")) return StartTask() ? 0 : 1; // Windows start: never opens the panel
        if (Signal(OpenEventName)) return 0; // already running: open its panel

        if (StartTask())
        {
            // Started without a prompt: open the panel once it is up.
            for (var i = 0; i < 100; i++)
            {
                Thread.Sleep(100);
                if (Signal(OpenEventName)) return 0;
            }
            return 0;
        }

        // No scheduled task ("Start with Windows" is off): ask for elevation once.
        try
        {
            Process.Start(new ProcessStartInfo(UiAccess.MainExe, "--open") { UseShellExecute = true, Verb = "runas" });
            return 0;
        }
        catch { return 1; } // UAC prompt declined
    }

    private static bool StartTask()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { "/Run", "/TN", "Sidebar" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>Sets a named event of the running Sidebar; false if there is none.</summary>
    public static bool Signal(string name)
    {
        var h = OpenEventW(EVENT_MODIFY_STATE, false, name);
        if (h == IntPtr.Zero) return false;
        try { return SetEvent(h); }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// Creates a named event that Sidebar's own non-elevated launcher may set: the elevated Sidebar's default
    /// security would shut it out (other user groups and integrity level). Only this user's session can see it.
    /// </summary>
    public static EventWaitHandle CreateSharedEvent(string name, bool autoReset)
    {
        // Full access for the interactive user, and a low mandatory label so a medium-integrity launcher can set it.
        const string sddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;IU)S:(ML;;NW;;;LW)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var sd, IntPtr.Zero))
            return new EventWaitHandle(false, autoReset ? EventResetMode.AutoReset : EventResetMode.ManualReset, name);
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
            var h = CreateEventW(ref sa, !autoReset, false, name);
            if (h == IntPtr.Zero)
                return new EventWaitHandle(false, autoReset ? EventResetMode.AutoReset : EventResetMode.ManualReset, name);
            return new EventWaitHandle(false, EventResetMode.AutoReset) { SafeWaitHandle = new SafeWaitHandle(h, true) };
        }
        finally { LocalFree(sd); }
    }

    private const uint EVENT_MODIFY_STATE = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateEventW(ref SECURITY_ATTRIBUTES sa, bool manualReset, bool initialState, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenEventW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr h);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr sd, IntPtr size);
}
