using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace Sidebar;

/// <summary>
/// Windows' window manager (dwm) steers the task view, Start, its own apps and the Game Bar with every controller it can open.
/// It has the real one, so it must not have the virtual one as well: every press would come twice. It runs under an account of
/// its own, and that account alone is refused at the virtual controller. Every other program finds it as always.
/// Windows remembers it for the device and goes by it when the device is plugged in; Sidebar takes it back when it ends, as other
/// programs get virtual controllers of the same names.
/// </summary>
internal static class PadRights
{
    // The group every window manager belongs to (Window Manager\Window Manager Group).
    private static readonly SecurityIdentifier WindowManagers = new("S-1-5-90-0");
    // What Windows gives this device anyway. The first form refuses the window managers.
    private const string Usual = "(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1201bf;;;WD)(A;;0x1200a9;;;RC)";
    private const string Without = "D:P(D;;FA;;;S-1-5-90-0)" + Usual;
    private const uint Security = 0x17; // SPDRP_SECURITY

    /// <summary>For tests: these are never touched.</summary>
    internal static Func<string, bool>? Leave { get; set; }

    /// <summary>The names ViGEmBus gives: 01, 02 and so on. A real controller has a longer one.</summary>
    private static bool IsVirtual(string id) => Regex.IsMatch(id, @"^USB\\VID_045E&PID_028E\\\d\d$", RegexOptions.IgnoreCase) && Leave?.Invoke(id) != true;

    /// <summary>For the virtual controllers that are not plugged in at the moment: the next one will have it from the start.</summary>
    public static void Prepare(bool keepFromWindows)
    {
        foreach (var id in Known()) if (CM_Locate_DevNodeW(out _, id, 0) != 0) Set(id, keepFromWindows);
    }

    /// <summary>True: it has been changed, and counts once this device is plugged in anew.</summary>
    public static bool Set(string id, bool keepFromWindows)
    {
        if (!IsVirtual(id)) return false;
        var set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        try
        {
            var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            if (!SetupDiOpenDeviceInfoW(set, id, IntPtr.Zero, 0, ref device) || IsKept(set, ref device) == keepFromWindows) return false;
            var rights = new RawSecurityDescriptor(keepFromWindows ? Without : "D:P" + Usual);
            var bytes = new byte[rights.BinaryLength];
            rights.GetBinaryForm(bytes, 0);
            if (SetupDiSetDeviceRegistryPropertyW(set, ref device, Security, bytes, bytes.Length)) return true;
            Log.Info($"[controller] the rights of {id} could not be set (Windows error {Marshal.GetLastWin32Error()}): Windows' own surfaces may count a press twice");
            return false;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>Sidebar ends: no virtual controller of another program is kept from Windows.</summary>
    public static void Release()
    {
        try { foreach (var id in Known()) Set(id, false); }
        catch (Exception ex) { Log.Error("[controller] the rights of the virtual controllers", ex); }
    }

    private static bool IsKept(IntPtr set, ref DeviceInfo device)
    {
        var bytes = new byte[2048];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref device, Security, out _, bytes, bytes.Length, out var size) || size == 0) return false;
        return new RawSecurityDescriptor(bytes, 0).DiscretionaryAcl?.OfType<CommonAce>().Any(a => a.AceQualifier == AceQualifier.AccessDenied && a.SecurityIdentifier == WindowManagers) == true;
    }

    private static List<string> Known()
    {
        const string kind = @"USB\VID_045E&PID_028E";
        if (CM_Get_Device_ID_List_SizeW(out var length, kind, 1 /* of this kind, not only those that are there */) != 0 || length < 2) return [];
        var names = new char[length];
        return CM_Get_Device_ID_ListW(kind, names, length, 1) != 0 ? [] : new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(IsVirtual).ToList();
    }

    [StructLayout(LayoutKind.Sequential)] private struct DeviceInfo { public int Size; public Guid Class; public uint Instance; public IntPtr Reserved; }
    [DllImport("setupapi.dll")] private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr of, IntPtr window);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr window, uint flags, ref DeviceInfo device);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo device, uint property, byte[] data, int size);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo device, uint property, out uint type, [Out] byte[] data, int size, out int needed);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_List_SizeW(out int length, string? filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] names, int length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string? id, uint flags);
}
