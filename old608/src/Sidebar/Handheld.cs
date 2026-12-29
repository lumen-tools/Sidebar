using Microsoft.Win32;

namespace Sidebar;

/// <summary>Is this PC a handheld? Told by what Windows and the screen report, not by a list of models.</summary>
internal static class Handheld
{
    private static bool? _is;

    public static bool Is => _is ??= Find();

    private static bool Find()
    {
        var form = 0;
        try
        {
            // Set by the makers of handhelds; Windows' Xbox mode goes by it.
            using var oem = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\OEM");
            form = oem?.GetValue("DeviceForm") is int f ? f : 0;
        }
        catch { }
        // A Windows installed by hand may not have it: then a screen of less than 10 inches tells.
        double inches = 0;
        try
        {
            var monitor = Native.MonitorFromWindow(IntPtr.Zero, 1 /* MONITOR_DEFAULTTOPRIMARY */);
            var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetDpiForMonitor(monitor, 2 /* MDT_RAW_DPI */, out var x, out var y) == 0 && Native.GetMonitorInfo(monitor, ref info))
            {
                double density = Math.Sqrt((double)x * y), w = info.rcMonitor.Right - info.rcMonitor.Left, h = info.rcMonitor.Bottom - info.rcMonitor.Top;
                if (density is > 60 and < 500) inches = Math.Sqrt(w * w + h * h) / density;
            }
        }
        catch { }
        var handheld = form == 46 || inches is > 4 and < 10;
        Log.Info($"[pc] {(handheld ? "handheld" : "no handheld")} (device form {form}, screen {inches:0.0} inches)");
        return handheld;
    }
}
