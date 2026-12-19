using System.Diagnostics;

namespace Sidebar;

/// <summary>
/// Start with Windows through a scheduled task that runs with highest privileges at logon,
/// so Sidebar starts elevated without a UAC prompt and without a Run key or tray entry.
/// </summary>
internal static class Autostart
{
    private const string TaskName = "Sidebar";

    public static bool IsEnabled() => Run("/Query", "/TN", TaskName) == 0;

    public static void Set(bool on)
    {
        if (on)
        {
            // The task starts SidebarStart.exe: Task Scheduler cannot start a uiAccess program itself.
            var exe = UiAccess.StarterExe;
            var code = Run("/Create", "/F", "/TN", TaskName, "/TR", $"\"{exe}\" --autostart", "/SC", "ONLOGON", "/RL", "HIGHEST", "/IT");
            Log.Info($"Autostart on (schtasks {code})");
        }
        else
        {
            var code = Run("/Delete", "/F", "/TN", TaskName);
            Log.Info($"Autostart off (schtasks {code})");
        }
    }

    private static int Run(params string[] args)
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
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Error("schtasks failed", ex);
            return -1;
        }
    }
}
