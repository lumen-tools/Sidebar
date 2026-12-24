using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Closes the desktop version of a program while Sidebar's own copy of it is working (after AppCloser's idea).
/// Sidebar's copies are told apart by their folder: everything that runs from elsewhere is the desktop version.
/// A program is first asked to close like a click on X; only if it is still there after 3 seconds is it ended.
/// </summary>
internal static class DesktopCloser
{
    public const string Rtss = "RTSS";
    public const string LosslessScaling = "LosslessScaling";
    /// <summary>The tray program of the MangoHud RTSS Overlays: it feeds RTSS's Overlay editor as Sidebar's LT MangoHud does.</summary>
    public const string GeneratedFrames = "RTSSGeneratedFrames";
    public const string MangoHud = "LTMangoHudWindows";
    public const string WinGlass = "WinGlass";
    public const string AsioBridge = "VBCABLE_AsioBridge";
    public const string LiveMeter = "Live.Meter";
    public const string VirtualSurroundHost = "VirtualSurroundHost";
    public const string SkylightHorizon = "Skylight Horizon 360";

    private const uint WM_CLOSE = 0x0010;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    private static readonly string[] OwnFolders =
    [
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
        Path.TrimEndingDirectorySeparator(AppPaths.DataDir),
    ];

    /// <summary>Closes every desktop instance of the named program (exe name without ".exe"). Returns how many were closed.</summary>
    public static int Close(string name)
    {
        var closed = 0;
        foreach (var p in Process.GetProcessesByName(name))
        {
            try
            {
                if (p.Id == Environment.ProcessId) continue;
                var path = Native.GetProcessPath((uint)p.Id);
                if (path is null) continue; // cannot tell whose it is: leave it alone
                if (OwnFolders.Any(f => path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;

                Log.Info($"[closer] closing the desktop {name} (pid {p.Id}) while Sidebar's own copy works");
                // Skylight Horizon goes on playing in the tray after a click on X; "--quit" ends it for good.
                var quits = name == SkylightHorizon && AskToQuit(path);
                if (!quits) AskToClose((uint)p.Id);
                if (!p.WaitForExit(quits ? 1500 : 3000))
                {
                    p.Kill();
                    p.WaitForExit(2000);
                    Log.Info($"[closer] desktop {name} did not close; ended it");
                }
                closed++;
            }
            catch (Exception ex) { Log.Error($"[closer] desktop {name} could not be closed", ex); }
            finally { p.Dispose(); }
        }
        if (closed > 0 && name.StartsWith("HWiNFO", StringComparison.OrdinalIgnoreCase)) HwInfoTrace.EndOrphan();
        return closed;
    }

    /// <summary>Starts the program once more with "--quit": the running one ends at once, tray icon included.</summary>
    private static bool AskToQuit(string path)
    {
        try
        {
            using var asker = Process.Start(new ProcessStartInfo(path, "--quit") { UseShellExecute = false });
            return asker is not null;
        }
        catch (Exception ex) { Log.Error($"[closer] {path} --quit", ex); return false; }
    }

    private static void AskToClose(uint pid)
    {
        // Tray programs have no visible main window, so every top-level window of the process gets WM_CLOSE.
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner == pid) PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }
}

/// <summary>An engine that runs Sidebar's own copy of a program the user may also have on the desktop.</summary>
internal interface IDesktopCounterpart
{
    /// <summary>True while Sidebar's own copy is working.</summary>
    bool Active { get; }
    /// <summary>Exe names (without ".exe") of the desktop programs that must not run at the same time.</summary>
    string[] DesktopNames { get; }
}
