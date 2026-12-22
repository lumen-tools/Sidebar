using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// Keeps Sidebar's HWiNFO copy apart from the desktop HWiNFO. Its general settings are in the INI file next to the
/// program (the copy has its own), but everything about sensors - renamed, hidden or switched off ones, their order,
/// custom ones - is in the registry, in one place that every HWiNFO on the PC shares. The RTSS overlay finds the
/// battery by its sensor's name ("Charge Level"), so a sensor renamed or switched off on the desktop could lose it.
/// Before Sidebar's HWiNFO starts, the desktop's settings are saved and the place is emptied: the copy runs with
/// HWiNFO's defaults (an empty key is what HWiNFO's own "Reset Preferences" leaves). When the copy has ended, the
/// desktop's settings are put back exactly and whatever the copy wrote is gone. The saved settings are in the registry
/// as well, so a crash or a shutdown in between is put right at Sidebar's next start, and by the uninstaller.
/// </summary>
internal static class HwInfoIsolation
{
    private const string Store = @"Software\lumen-tools\Sidebar\HWiNFO desktop settings";
    private const string Complete = "Complete"; // written last: without it the saved settings are not whole
    private static readonly string[] Keys = [@"Software\HWiNFO64", @"Software\HWiNFO32"];
    private static readonly object Gate = new();

    /// <summary>Saves the desktop HWiNFO's settings and empties their place. Call with no HWiNFO running.</summary>
    public static void SaveAndPrepare()
    {
        lock (Gate)
        {
            Restore(); // left over from a session that did not end cleanly
            var user = Registry.CurrentUser;
            user.DeleteSubKeyTree(Store, false);
            var values = 0;
            using (var store = user.CreateSubKey(Store))
            {
                foreach (var path in Keys)
                {
                    using var from = user.OpenSubKey(path);
                    if (from is null) continue;
                    using var to = store.CreateSubKey(Name(path));
                    values += CopyTree(from, to);
                }
                store.SetValue(Complete, 1, RegistryValueKind.DWord);
                store.Flush(); // on disk before anything is removed
            }
            foreach (var path in Keys) user.DeleteSubKeyTree(path, false);
            Log.Info($"[hwinfo] desktop HWiNFO's sensor settings saved ({values} values), Sidebar's HWiNFO starts with defaults");
        }
    }

    /// <summary>Puts the desktop HWiNFO's settings back exactly as they were. Call after the copy has ended.</summary>
    public static void Restore()
    {
        lock (Gate)
        {
            var user = Registry.CurrentUser;
            using (var store = user.OpenSubKey(Store))
            {
                if (store?.GetValue(Complete) is null) return; // nothing saved, or nothing was emptied yet
                foreach (var path in Keys)
                {
                    user.DeleteSubKeyTree(path, false);
                    using var from = store.OpenSubKey(Name(path));
                    if (from is null) continue; // there was none
                    using var to = user.CreateSubKey(path);
                    CopyTree(from, to);
                    to.Flush();
                }
            }
            user.DeleteSubKeyTree(Store, false);
            Log.Info("[hwinfo] desktop HWiNFO's sensor settings restored");
        }
    }

    private static string Name(string path) => path[(path.LastIndexOf('\\') + 1)..];

    private static int CopyTree(RegistryKey from, RegistryKey to)
    {
        var count = 0;
        foreach (var name in from.GetValueNames())
        {
            to.SetValue(name, from.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, from.GetValueKind(name));
            count++;
        }
        foreach (var name in from.GetSubKeyNames())
        {
            using var source = from.OpenSubKey(name);
            if (source is null) continue;
            using var target = to.CreateSubKey(name);
            count += CopyTree(source, target);
        }
        return count;
    }
}
