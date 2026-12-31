using System.Runtime.InteropServices;
using System.Security.AccessControl;

namespace Sidebar;

/// <summary>
/// Windows' window manager (dwm) steers the task view, Start, its own apps and the Game Bar with every controller it can open.
/// It has the real one, so it must not have the virtual one as well: every press would come twice. It runs under an account of
/// its own, and that account alone is refused at the virtual controller. Every other program finds it as always.
/// </summary>
internal static class PadRights
{
    // The group every window manager belongs to (Window Manager\Window Manager Group); the rest is what Windows gives this device anyway.
    private const string Rights = "D:P(D;;FA;;;S-1-5-90-0)(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1201bf;;;WD)(A;;0x1200a9;;;RC)";

    /// <summary>Windows remembers it for this device; it counts from the next time it is plugged in. 0: done, else Windows' error.</summary>
    public static int KeepFromWindows(string instanceId)
    {
        var set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        try
        {
            var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref device)) return Marshal.GetLastWin32Error();
            var rights = new RawSecurityDescriptor(Rights);
            var bytes = new byte[rights.BinaryLength];
            rights.GetBinaryForm(bytes, 0);
            return SetupDiSetDeviceRegistryPropertyW(set, ref device, 0x17 /* SPDRP_SECURITY */, bytes, bytes.Length) ? 0 : Marshal.GetLastWin32Error();
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct DeviceInfo { public int Size; public Guid Class; public uint Instance; public IntPtr Reserved; }
    [DllImport("setupapi.dll")] private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr of, IntPtr window);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr window, uint flags, ref DeviceInfo device);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo device, uint property, byte[] data, int size);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
