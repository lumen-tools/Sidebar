using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// The Xbox button opens and shuts the Game Bar. Windows takes it from every controller it has open: told by the real one and by
/// its virtual one, it opens and shuts again at once. So each press reaches Windows once: from the real controller if Windows
/// has that, else from the virtual one (ControllerBridge.Pass).
/// </summary>
internal static class XboxButton
{
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <summary>The Game Bar is there and opens with it (Windows' setting, on unless it was switched off). Else the button is free for Steam and games.</summary>
    public static bool IsForGameBar()
    {
        try
        {
            using var bar = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            if (bar?.GetValue("UseNexusForGameBarEnabled") is 0) return false;
            using var packages = Registry.CurrentUser.OpenSubKey(Packages);
            return packages is null || packages.GetSubKeyNames().Any(n => n.StartsWith("Microsoft.XboxGamingOverlay_", StringComparison.OrdinalIgnoreCase));
        }
        catch { return true; }
    }

    /// <summary>Held together with anything else: a shortcut, not the Game Bar.</summary>
    public static bool WithOthers(in Native.XINPUT_GAMEPAD g) => (g.wButtons & 0x0400) != 0
        && ((g.wButtons & ~0x0400) != 0 || g.bLeftTrigger > 60 || g.bRightTrigger > 60 || Far(g.sThumbLX) || Far(g.sThumbLY) || Far(g.sThumbRX) || Far(g.sThumbRY));
    private static bool Far(short axis) => axis is > 16000 or < -16000;
}
