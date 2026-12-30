using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// Windows' Xbox mode (full screen experience). In it Windows gives a controller's input only to the program in front;
/// every other program sees the controller connected with nothing pressed.
/// </summary>
internal static class XboxMode
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int IsActiveFn();
    private static readonly IsActiveFn? Ask = Find();
    private static readonly long Started = Environment.TickCount64;
    private static bool _seen;

    private static IsActiveFn? Find()
    {
        if (NativeLibrary.TryLoad("api-ms-win-gaming-experience-l1-1-0.dll", out var dll) && NativeLibrary.TryGetExport(dll, "IsGamingFullScreenExperienceActive", out var fn))
            return Marshal.GetDelegateForFunctionPointer<IsActiveFn>(fn);
        Log.Info("[xbox mode] this Windows has none");
        return null;
    }

    internal static bool? Say; // test only: the way back is told, as the test machine does not survive it
    public static bool Active
    {
        get
        {
            if (Say is bool say) return say;
            if (Ask is null) return false;
            var active = false;
            try { active = Ask() != 0; } catch (Exception ex) { Log.Once("xbox-mode", "[xbox mode] cannot be asked: " + ex.Message); }
            if (active) _seen = true;
            // Windows starts into it: Sidebar is there first, and what is set up for the desktop in these seconds
            // (controller hidden) would stay with the programs that start meanwhile.
            return active || (!_seen && Environment.TickCount64 - Started < 45_000 && Environment.TickCount64 < 240_000 && StartsWithWindows());
        }
    }

    private static bool? _startsWithWindows;
    private static bool StartsWithWindows()
    {
        if (_startsWithWindows is bool known) return known;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\GamingConfiguration");
            _startsWithWindows = k?.GetValue("StartupToGamingHome") is int on && on != 0;
        }
        catch { _startsWithWindows = false; }
        return _startsWithWindows.Value;
    }
}
