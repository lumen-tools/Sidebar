using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// The Game Bar's gamepad cursor needs a virtual device of Windows ("XBOX Synthetic Gamepad Bus") that does not start while
/// HidHide is installed (HidHide's issue 223). Sidebar 2.3.4 to 2.3.6 made it start with two values at this one device.
/// The cursor still failed whenever the controller was hidden, and Sidebar has its own now (GamepadCursor): the values are
/// taken out again, so the Game Bar's cannot be switched on beside it. That is how Windows with HidHide is without Sidebar.
/// </summary>
internal static class XboxCursor
{
    private const string Devices = @"SYSTEM\CurrentControlSet\Enum\SWD\SyntheticGamepadEnum";
    private static readonly string[] Values = ["KernelModeClientPolicy", "UpperDriverOk"];
    private static readonly string Marker = Path.Combine(AppPaths.DataDir, "xbox-cursor-values");

    /// <summary>Takes out what an earlier Sidebar has set (nothing else), and starts this one device again.</summary>
    public static void Restore()
    {
        try
        {
            if (!File.Exists(Marker)) return;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadAllLines(Marker).Distinct())
                if (line.Split('|') is [var name, var value] && Values.Contains(value))
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"{Devices}\{name}\Device Parameters\WUDF", writable: true);
                    key?.DeleteValue(value, false);
                    names.Add(name);
                }
            File.Delete(Marker);
            foreach (var name in names) Restart(@"SWD\SyntheticGamepadEnum\" + name);
            Log.Info("[xbox cursor] the Game Bar's gamepad cursor is as HidHide leaves it (off); Sidebar has its own");
        }
        catch (Exception ex) { Log.Error("[xbox cursor] values could not be taken out", ex); }
    }

    private static void Restart(string id)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
        {
            ArgumentList = { "/restart-device", id }, UseShellExecute = false, CreateNoWindow = true,
        });
        p?.WaitForExit(15_000);
    }
}
