using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// The Game Bar's gamepad cursor needs a virtual device of Windows ("XBOX Synthetic Gamepad Bus") that does not start while
/// HidHide is installed: HidHide sits on every device of its class, and this one accepts no such driver unless it is told
/// to (HidHide's issue 223). Two values at this one device tell it; then only this device is started again, and only if it
/// failed. The real controller and HidHide itself are not touched. The uninstall takes the values out again.
/// </summary>
internal static class XboxCursor
{
    private const string Devices = @"SYSTEM\CurrentControlSet\Enum\SWD\SyntheticGamepadEnum";
    private static readonly string[] Values = ["KernelModeClientPolicy", "UpperDriverOk"];
    private static readonly string Marker = Path.Combine(AppPaths.DataDir, "xbox-cursor-values");
    private static System.Threading.Timer? _timer;
    private static int _tries, _busy;

    /// <summary>Looks now and every ten seconds: Windows can make the device later, or make it anew.</summary>
    public static void Start()
    {
        if (!ControllerBridge.HidHideInstalled()) return;
        _timer = new System.Threading.Timer(_ =>
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;
            try { Check(); }
            catch (Exception ex) { Log.Once("xbox-cursor", "[xbox cursor] " + ex.Message); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }, null, 0, 10_000);
    }

    public static void Stop() { _timer?.Dispose(); _timer = null; }

    private static void Check()
    {
        using var devices = Registry.LocalMachine.OpenSubKey(Devices);
        if (devices is null) return;
        foreach (var name in devices.GetSubKeyNames())
        {
            var id = @"SWD\SyntheticGamepadEnum\" + name;
            if (!Failed(id)) continue;
            if (_tries >= 3) { Log.Once("xbox-cursor-off", "[xbox cursor] Windows' virtual Xbox device still does not start"); return; }
            _tries++;
            using (var key = Registry.LocalMachine.CreateSubKey($@"{Devices}\{name}\Device Parameters\WUDF"))
            {
                var ours = Values.Where(v => key.GetValue(v) is null).ToList();
                if (ours.Count > 0) File.AppendAllLines(Marker, ours.Select(v => name + "|" + v));
                foreach (var v in Values) key.SetValue(v, 1, RegistryValueKind.DWord);
            }
            var code = Restart(id);
            Thread.Sleep(1500);
            Log.Info($"[xbox cursor] Windows' virtual Xbox device did not start with HidHide: started again ({code}), {(Failed(id) ? "still fails" : "works now")}");
        }
    }

    /// <summary>The device is there but could not start (code 10).</summary>
    private static bool Failed(string id) =>
        CM_Locate_DevNodeW(out var node, id, 0) == 0 && CM_Get_DevNode_Status(out var status, out var problem, node, 0) == 0
        && (status & 0x400 /* DN_HAS_PROBLEM */) != 0 && problem == 10 /* CM_PROB_FAILED_START */;

    private static int Restart(string id)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
        {
            ArgumentList = { "/restart-device", id }, UseShellExecute = false, CreateNoWindow = true,
        });
        if (p is null) return -1;
        return p.WaitForExit(15_000) ? p.ExitCode : -2;
    }

    /// <summary>Uninstall: takes out what Sidebar has set.</summary>
    public static void Restore()
    {
        try
        {
            if (!File.Exists(Marker)) return;
            foreach (var line in File.ReadAllLines(Marker).Distinct())
                if (line.Split('|') is [var name, var value] && Values.Contains(value))
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"{Devices}\{name}\Device Parameters\WUDF", writable: true);
                    key?.DeleteValue(value, false);
                }
            File.Delete(Marker);
        }
        catch (Exception ex) { Log.Error("[xbox cursor] values could not be taken out", ex); }
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
}
