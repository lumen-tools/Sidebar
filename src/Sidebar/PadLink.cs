using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Nefarius.Utilities.DeviceManagement.Extensions;
using Nefarius.Utilities.DeviceManagement.PnP;

namespace Sidebar;

/// <summary>
/// Windows' own connection to a real controller. Its window manager (dwm) opens every controller when it connects, never later.
/// HidHide lets it through, so it always has the real one, but for one that connected when it was not let through (hidden by a
/// Sidebar up to 2.5.2). Such a one is connected anew: its USB port is switched off and on for a moment (CyclePort), as the
/// author of HidHide asks for and as Handheld Companion does it. The controller itself is never disabled (CM_Disable_DevNode):
/// that is remembered by Windows, and one that did not come back was gone after a restart too.
/// Not for controllers without a port of their own (Bluetooth, receivers), nor Xbox One and later (Windows' raw input would
/// lose them, see ControllerBridge.Came): these have it once they are switched on again.
/// </summary>
internal static class PadLink
{
    private const int GoneMs = 3000, BackMs = 8000;
    private static string RefusedFile => Path.Combine(AppPaths.DataDir, "controllers-not-reconnected.txt");

    /// <summary>For tests.</summary>
    internal static Func<string, bool>? Cycle { get; set; }
    internal static Func<string, string?>? PortOf { get; set; }

    /// <summary>The USB device a controller's entry belongs to, if it can be connected anew.</summary>
    public static string? Port(string id)
    {
        if (PortOf is not null) return PortOf(id);
        try
        {
            for (var (at, i) = (id, 0); i < 5 && at is not null; at = DriverPad.ParentOf(at), i++)
            {
                if (at.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) return null;
                if (!at.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) || at.Contains("&MI_", StringComparison.OrdinalIgnoreCase) || at.Contains("&IG_", StringComparison.OrdinalIgnoreCase)) continue;
                // Receivers (Xbox 360 wireless, Xbox Wireless Adapter): the port is the receiver's, with every controller on it.
                if (new[] { "PID_0719", "PID_0291", "PID_02A9", "PID_02E6", "PID_02FE" }.Any(p => at.Contains(p, StringComparison.OrdinalIgnoreCase))) return null;
                return at;
            }
        }
        catch { }
        return null;
    }

    /// <summary>It did not come back once: never tried again with this one.</summary>
    public static bool Refused(string port)
    {
        try { return File.Exists(RefusedFile) && File.ReadAllLines(RefusedFile).Contains(port, StringComparer.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>Windows' window manager has this controller open. Null: it cannot be told.</summary>
    public static bool? WindowsHas(string port) => Has(port, "dwm");

    /// <summary>Windows' GameInput service has this controller open: it reads controllers for every program that asks it. Null: it cannot be told.</summary>
    public static bool? GameInputHas(string port) => Has(port, "GameInputRedistService", "GameInputSvc");

    private static bool GameInputRuns() => new[] { "GameInputRedistService", "GameInputSvc" }.Any(name => { var all = Process.GetProcessesByName(name); foreach (var p in all) p.Dispose(); return all.Length > 0; });

    private static bool? Has(string port, params string[] programs)
    {
        try
        {
            var paths = DriverPad.RealPaths().Where(p => Belongs(p, port)).ToList();
            if (paths.Count == 0) return null;
            var pids = new List<uint>();
            foreach (var p in programs.SelectMany(Process.GetProcessesByName)) using (p) pids.Add((uint)p.Id);
            var has = Handles.At(paths, pids, close: false);
            return has.Any(h => h.Contains('(')) ? null : has.Count > 0;
        }
        catch { return null; }
    }

    private static bool Belongs(string path, string port)
    {
        try
        {
            for (var (at, i) = (PnPDevice.GetDeviceByInterfaceId(path).InstanceId, 0); i < 6 && at is not null; at = DriverPad.ParentOf(at), i++)
                if (at.Equals(port, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Connects it anew and waits until it is there again. False: nothing was done, or it did not come back.</summary>
    public static bool Renew(string port, bool wait = true)
    {
        var began = Environment.TickCount64;
        try { if (!(Cycle?.Invoke(port) ?? CyclePort(port))) return false; }
        catch (Exception ex) { Log.Info($"[controller] {port} could not be connected anew ({ex.Message})"); return false; }
        if (!wait) return true;
        // It goes first, up to 1.5 s after it was asked for (measured): until then it is still there, not there again.
        // Asked twice: while devices come and go, one of them can fail to be read for a moment.
        for (var missed = 0; missed < 2; missed = There(port) ? 0 : missed + 1)
        {
            if (Environment.TickCount64 - began > GoneMs) { Log.Info($"[controller] {port} was not seen to go within {GoneMs / 1000} s: taken as not connected anew"); return false; }
            Thread.Sleep(10);
        }
        var gone = Environment.TickCount64;
        var again = false;
        while (Environment.TickCount64 - gone < BackMs)
        {
            if (There(port)) { Log.Info($"[controller] {port} connected anew, gone after {gone - began} ms, back after {Environment.TickCount64 - began} ms"); return true; }
            if (!again && Environment.TickCount64 - gone > 4000) { again = true; LookForDevices(); }
            Thread.Sleep(50);
        }
        Log.Info($"[controller] {port} did not come back within {BackMs / 1000} s: from now on it is left connected");
        try { File.AppendAllLines(RefusedFile, [port]); } catch { }
        return false;
    }

    private static bool There(string port) => DriverPad.RealPaths().Any(p => Belongs(p, port));

    private static bool CyclePort(string port)
    {
        PnPDevice.GetDeviceByInstanceId(port).ToUsbPnPDevice().CyclePort();
        return true;
    }

    /// <summary>As "Scan for hardware changes" in the device manager.</summary>
    public static void LookForDevices()
    {
        if (CM_Locate_DevNodeW(out var root, null, 0) == 0) CM_Reenumerate_DevNode(root, 0);
    }

    /// <summary>
    /// The ports of these entries that may be connected anew. An Xbox One or Series controller has two entries, its own and the
    /// USB one above it, and only the first tells what it is: the port both belong to is left alone.
    /// </summary>
    internal static List<string> Ports(IEnumerable<string> entries)
    {
        var ids = entries.Where(id => SonyPad.Kind(id) == 0).ToList();
        var own = ids.Where(ControllerBridge.IsOwn).Select(Port).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ids.Where(id => !ControllerBridge.IsOwn(id)).Select(Port).OfType<string>().Where(port => !own.Contains(port)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// These are shown again: Windows opens them only when they connect, and so does its GameInput service. One that connected while
    /// it was hidden is in neither, and games that ask GameInput would find none.
    /// </summary>
    public static void GiveBack(IEnumerable<string> shown, bool wait)
    {
        foreach (var port in Ports(shown))
            if (!Refused(port) && (WindowsHas(port) == false || GameInputHas(port) == false && GameInputRuns()) && Renew(port, wait)) Log.Info($"[controller] {port}: Windows has it again");
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string? id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Reenumerate_DevNode(uint node, uint flags);
}
