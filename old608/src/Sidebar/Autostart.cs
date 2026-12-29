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
            var code = CreateFromXml(exe);
            if (code != 0) code = Run("/Create", "/F", "/TN", TaskName, "/TR", $"\"{exe}\" --autostart", "/SC", "ONLOGON", "/RL", "HIGHEST", "/IT");
            Log.Info($"Autostart on (schtasks {code})");
        }
        else
        {
            var code = Run("/Delete", "/F", "/TN", TaskName);
            Log.Info($"Autostart off (schtasks {code})");
        }
    }

    /// <summary>
    /// The task as XML, for what schtasks has no switches for: its own defaults do not start the task on battery (a
    /// handheld) and start it with low priority, after the other programs that start with Windows.
    /// </summary>
    private static int CreateFromXml(string exe)
    {
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sidebar-task-{Environment.ProcessId}.xml");
        try
        {
            var user = System.Security.SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
            System.IO.File.WriteAllText(file, $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
                  <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Priority>4</Priority>
                  </Settings>
                  <Actions Context="Author"><Exec><Command>{System.Security.SecurityElement.Escape(exe)}</Command><Arguments>--autostart</Arguments></Exec></Actions>
                </Task>
                """, System.Text.Encoding.Unicode);
            return Run("/Create", "/F", "/TN", TaskName, "/XML", file);
        }
        catch (Exception ex) { Log.Error("autostart task could not be created from XML", ex); return -1; }
        finally { try { System.IO.File.Delete(file); } catch { } }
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
