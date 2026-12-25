using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// What Sidebar needs from outside and whether it is there. Shown on the setup page; Sidebar never installs
/// anything silently: the user downloads from the official site (or brings a copy), Sidebar finds it.
/// </summary>
internal static class Components
{
    public sealed record Item(string Id, string Name, string Purpose, bool Found, string Detail, string? Action, string? ActionLabel);

    public static List<Item> Check()
    {
        var engines = Path.Combine(AppContext.BaseDirectory, "engines");
        var list = new List<Item>
        {
            Included("overlay", "Overlay", "LT MangoHud engine", Path.Combine(engines, "overlay", "LTMangoHudWindows.exe")),
            new Item("tdp", "TDP", "Power limit of the chip, on Lenovo handhelds only (through Lenovo's own interface)", true, "Included", null, null),
            Included("shader", "Shader", "WinGlass engine", Path.Combine(engines, "shader", "WinGlass.exe")),
            Included("surround-engine", "Surround", "Surround engine and rooms", Path.Combine(engines, "surround", "rooms")),
        };

        list.Add(new Item("desktop", "Desktop Mode", "The controller as a mouse on the desktop", true, "Included", null, null));

        // Comes with Sidebar's setup (installed by it where missing).
        var drivers = ControllerBridge.HidHideInstalled() && ControllerBridge.ViGEmBusInstalled();
        list.Add(new Item("controller", "Controller · HidHide + ViGEmBus", "While the panel is out, the game gets no controller input",
            drivers, drivers ? "Included" : "Missing: run Sidebar's setup again", null, null));

        // Below: programs you install yourself.

        var rtss = RtssDir();
        // Sidebar's own copy keeps working after the desktop RTSS was uninstalled (it is made again only for updates).
        var copy = File.Exists(Path.Combine(AppPaths.DataDir, "rtss", "RTSS.exe"));
        list.Add(new Item("rtss", "FPS limit + Overlay · RTSS", "FPS limit and the RTSS overlay. Sidebar uses its own copy, your installation stays as it is",
            rtss is not null || copy, rtss is not null ? "Installed" : copy ? "Sidebar's copy (RTSS itself is not installed)" : "Not found",
            rtss is null && !copy ? "https://www.guru3d.com/download/rtss-rivatuner-statistics-server-download" : null, "Get RTSS"));

        var hwinfo = HwInfoEngine.InstalledDir() is not null;
        list.Add(new Item("hwinfo", "RTSS overlay · HWiNFO", "Battery percent and remaining time in the RTSS overlay. Sidebar uses its own copy, your installation stays as it is",
            hwinfo, hwinfo ? "Installed" : "Not found", hwinfo ? null : "https://www.hwinfo.com/download/", "Get HWiNFO"));

        var cable = HiFiCableInstalled();
        list.Add(new Item("hificable", "Surround · VB-Audio HiFi-Cable", "Virtual 7.1 device that games play into",
            cable, cable ? "Installed" : "Not found", cable ? null : "https://vb-audio.com/Cable/#DownloadASIOBridge", "Get HiFi-Cable"));

        var ls = LosslessScalingDir();
        list.Add(new Item("lossless", "Frame Gen · Lossless Scaling", "Frame Gen and scaling run in your Lossless Scaling (Sidebar adds a profile of its own)",
            ls is not null, ls is null ? "Not installed" : LsController.NeverOpened ? "Installed, but never opened: open it once from Steam and close it again" : "Installed in Steam", ls is null ? "steam://install/993090" : null, "Install with Steam"));
        var pawnio = PawnIOInstalled();
        list.Add(new Item("pawnio", "LT MangoHud overlay · PawnIO", "CPU temperature in the LT MangoHud overlay",
            pawnio, pawnio ? "Installed" : "Not found", pawnio ? null : "https://github.com/namazso/PawnIO.Setup/releases/latest", "Get PawnIO"));

        return list;
    }

    private static Item Included(string id, string name, string purpose, string path) =>
        new(id, name, purpose, File.Exists(path) || Directory.Exists(path), File.Exists(path) || Directory.Exists(path) ? "Included" : "Missing from this build", null, null);

    public static string? RtssDir()
    {
        foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Unwinder\RTSS", @"SOFTWARE\Unwinder\RTSS" })
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            if (k?.GetValue("InstallDir") is string dir && File.Exists(Path.Combine(dir, "RTSS.exe"))) return dir;
        }
        foreach (var dir in new[] { @"C:\Program Files (x86)\RivaTuner Statistics Server", @"C:\Program Files\RivaTuner Statistics Server" })
            if (File.Exists(Path.Combine(dir, "RTSS.exe"))) return dir;
        var copy = Path.Combine(AppPaths.DataDir, "rtss", "RTSS.exe");
        return File.Exists(copy) ? Path.GetDirectoryName(copy) : null;
    }

    public static bool PawnIOInstalled()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (k is not null) return true;
        }
        return false;
    }

    public static bool HiFiCableInstalled()
    {
        try
        {
            using var e = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            return e.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active | NAudio.CoreAudioApi.DeviceState.Disabled | NAudio.CoreAudioApi.DeviceState.Unplugged)
                .Any(SurroundEngine.IsCable);
        }
        catch { return false; }
    }

    /// <summary>Looks for Lossless Scaling (app 993090) in every Steam library.</summary>
    public static string? LosslessScalingDir()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamPath") is not string steam) return null;
            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            var libraries = new List<string> { steam };
            if (File.Exists(vdf))
                foreach (var line in File.ReadLines(vdf))
                {
                    var t = line.Trim();
                    if (!t.StartsWith("\"path\"")) continue;
                    var parts = t.Split('"', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3) libraries.Add(parts[^1].Replace(@"\\", @"\"));
                }
            foreach (var lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var manifest = Path.Combine(lib, "steamapps", "appmanifest_993090.acf");
                var dir = Path.Combine(lib, "steamapps", "common", "Lossless Scaling");
                if (File.Exists(manifest) && File.Exists(Path.Combine(dir, "Lossless.dll"))) return dir;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Opens a download page or a steam:// link. Only the fixed addresses above are ever opened.</summary>
    public static void Open(string id)
    {
        var item = Check().FirstOrDefault(i => i.Id == id);
        if (item?.Action is null) return;
        // Through Explorer, so the browser or Steam does not start with Sidebar's administrator rights.
        try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { item.Action } }); }
        catch (Exception ex) { Log.Error($"could not open {item.Action}", ex); }
    }
}
