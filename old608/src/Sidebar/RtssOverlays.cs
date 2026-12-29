using System.IO;

namespace Sidebar;

/// <summary>
/// The MangoHud RTSS overlays (github.com/lumen-tools/MangoHud-RTSS-Overlays), shipped in engines\rtss-overlays:
/// levels 1 to 3, levels 2 and 3 also with the 1% low, each in eight sizes (one per screen height).
/// </summary>
internal static class RtssOverlays
{
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "engines", "rtss-overlays", "overlays");

    // The screen heights the overlays come in; 1080p is MangoHud's own size on Linux (24 px).
    private static readonly int[] Heights = [720, 800, 1080, 1200, 1440, 1600, 2160, 2400];

    /// <summary>
    /// The layout file for the panel's settings. "Like Linux" is the 1080p file on every screen (as LT MangoHud's
    /// 24 px); "Same size" is the file for the screen's height (the nearest one), so it has the same share of it.
    /// </summary>
    public static string? LayoutFor(PanelSettings settings, int screenHeight, bool shownFrames = false)
    {
        if (settings.Overlay == "0")
        {
            // Nothing of the overlay itself, only Live Meter (RtssMeter writes it into a slot of its own).
            var empty = Path.Combine(AppContext.BaseDirectory, "engines", "rtss-overlays", "Level 0.ovl");
            return File.Exists(empty) ? empty : null;
        }
        var level = Math.Clamp(int.TryParse(settings.Overlay, out var l) ? l : 1, 1, 3); // level 4 is LT MangoHud only
        var height = settings.OverlaySize == "screen" && screenHeight > 0
            ? Heights.OrderBy(h => Math.Abs(h - screenHeight)).First()
            : 1080;
        var size = height == 1080 ? "1080p (Linux-Skalierung)" : $"{height}p";
        var onePct = settings.OverlayOnePct && level >= 2 ? " + 1% Low" : "";
        if (shownFrames)
        {
            // The same overlay with the frames measured on screen.
            var shown = Path.Combine(Folder, "Generated frames", $"MangoHud Level {level}{onePct} (Generated frames) - {size}.ovl");
            if (File.Exists(shown)) return shown;
        }
        var path = Path.Combine(Folder, $"MangoHud Level {level}{onePct} - {size}.ovl");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The same layout for the charger as Windows reports it. The overlay itself can only go by the battery's power draw,
    /// and a battery also gives a few watts now and then while the charger is connected: plug and remaining time took
    /// turns. So Sidebar hands RTSS a copy that says "plugged in" or "on battery" outright. Without a battery in the
    /// layout, or when Windows does not know, it stays the file it is.
    /// </summary>
    public static string? ForPower(string? layout, bool? pluggedIn)
    {
        if (layout is null || pluggedIn is not { } plugged) return layout;
        try
        {
            var text = File.ReadAllText(layout, System.Text.Encoding.Latin1);
            var lines = text.Split("\r\n");
            var name = "";
            var changed = false;
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].StartsWith('[')) name = "";
                else if (lines[i].StartsWith("Name=", StringComparison.Ordinal)) name = lines[i][5..];
                else if (lines[i].StartsWith("Formula=", StringComparison.Ordinal) && name is ("BatDraining" or "HasBatTime" or "PluggedIn"))
                {
                    // On battery: right after unplugging the battery still reports next to nothing for some seconds (that
                    // made 99:59), so only 1 W or more counts, and the time stays through a single empty reading.
                    lines[i] = "Formula=" + (name, plugged) switch
                    {
                        ("PluggedIn", true) => "HasBatLevel ? 1 : 0",
                        ("BatDraining", false) => "BatDraw >= 1",
                        ("HasBatTime", false) => "(swavg(BatDraining,25) > 0) ? (validate(BatCapacity) ? (BatCapacity > 0) : 0) : 0",
                        _ => "HasBatLevel ? 0 : 0",
                    };
                    changed = true;
                }
            }
            if (!changed) return layout;
            text = string.Join("\r\n", lines);
            var file = Path.Combine(AppPaths.DataDir, "rtss-layouts", plugged ? "Plugged in" : "On battery", Path.GetFileName(layout));
            if (!File.Exists(file) || File.ReadAllText(file, System.Text.Encoding.Latin1) != text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text, System.Text.Encoding.Latin1);
            }
            return file;
        }
        catch (Exception ex) { Log.Once("rtss-power", "[overlay] layout for the charger: " + ex.Message); return layout; }
    }

    /// <summary>Whether the charger is connected, as Windows says it (null: Windows does not know).</summary>
    public static bool? PluggedIn() => GetSystemPowerStatus(out var now) ? now.Line switch { 0 => false, 1 => true, _ => null } : null;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct PowerStatus { public byte Line, Battery, Percent, Saver; public int Left, Full; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
}

/// <summary>Reads and writes RTSS's ini-style files (profiles, Config, plugin settings) the way RTSS itself does.</summary>
internal static class Ini
{
    public static string? Read(string file, string section, string key)
    {
        if (!File.Exists(file)) return null;
        var sb = new System.Text.StringBuilder(1024);
        var n = GetPrivateProfileStringW(section, key, "\u0001", sb, sb.Capacity, file);
        var v = sb.ToString(0, (int)n);
        return v == "\u0001" ? null : v;
    }

    public static void Write(string file, string section, string key, string value)
    {
        if (!WritePrivateProfileStringW(section, key, value, file))
            throw new IOException($"{Path.GetFileName(file)}: [{section}] {key} could not be written");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetPrivateProfileStringW(string section, string key, string def, System.Text.StringBuilder value, int size, string file);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool WritePrivateProfileStringW(string section, string key, string value, string file);
}
