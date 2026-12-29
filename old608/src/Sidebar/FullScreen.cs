using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Whether a window can be seen above a full screen game. Most "exclusive" full screen games are only told so: Windows
/// runs them borderless (its full screen optimizations). A game that really owns the screen shows nothing but itself.
/// </summary>
internal static class FullScreen
{
    /// <summary>What the game itself takes for exclusive full screen (Direct3D), real or not.</summary>
    public static bool SeemsExclusive() => SHQueryUserNotificationState(out var state) == 0 && state == 3 /* QUNS_RUNNING_D3D_FULL_SCREEN */;

    /// <summary>Somebody really owns the screen: no other window can be seen on it. Null: Windows does not say.</summary>
    public static bool? Owned(string device)
    {
        var dc = CreateDCW(null, device, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            var open = new OpenFromHdc { Dc = dc };
            if (D3DKMTOpenAdapterFromHdc(ref open) != 0) return null;
            try
            {
                var ask = new Ownership { Adapter = open.Adapter, Source = open.Source };
                var status = unchecked((uint)D3DKMTCheckVidPnExclusiveOwnership(ref ask));
                LastStatus = status;
                return status switch { 0 => false, 0xC01E0006 /* STATUS_GRAPHICS_PRESENT_OCCLUDED */ or 0xC01E0005 /* ..._MODE_CHANGED */ => true, _ => null };
            }
            finally { var close = new CloseAdapter { Adapter = open.Adapter }; D3DKMTCloseAdapter(ref close); }
        }
        finally { DeleteDC(dc); }
    }

    public static uint LastStatus { get; private set; }

    [StructLayout(LayoutKind.Sequential)] private struct OpenFromHdc { public IntPtr Dc; public uint Adapter, LuidLow; public int LuidHigh; public uint Source; }
    [StructLayout(LayoutKind.Sequential)] private struct Ownership { public uint Adapter, Source; }
    [StructLayout(LayoutKind.Sequential)] private struct CloseAdapter { public uint Adapter; }
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDCW(string? driver, string device, string? port, IntPtr mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromHdc(ref OpenFromHdc data);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCheckVidPnExclusiveOwnership(ref Ownership data);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref CloseAdapter data);
}
