using System.ComponentModel;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;

namespace Sidebar;

/// <summary>
/// One virtual Xbox controller, plugged in properly or not at all. While Windows is still busy with a real controller that has
/// just been plugged in, the virtual one can take too long to get ready: ViGEmBus gives up after a second, but leaves it
/// plugged in half set up (its error is "The operation completed successfully"). No rumble or light comes back from it, and
/// games had trouble with its input. ControllerBridge therefore waits until Windows is done. Should it happen all the same, it
/// is unplugged and plugged in anew, but only after a while: Steam looks for controllers about once a second, and one that is
/// replaced faster stays in Steam as a ghost that has the first place.
/// Each has a connection to ViGEmBus of its own: closing that is the only way to unplug a half one, and touches no other.
/// </summary>
internal sealed class VirtualPad : IDisposable
{
    public required IXbox360Controller Pad { get; init; }
    /// <summary>Its device, null if Windows shows none.</summary>
    public string? Path { get; private init; }
    /// <summary>Not half set up.</summary>
    public bool Proper { get; private init; }
    private ViGEmClient? _client;

    /// <summary>Long enough for Steam to notice that the half one is gone.</summary>
    internal static int PauseMs { get; set; } = 4000;
    /// <summary>How often it is tried. For tests on a Windows without the Xbox driver, where it never gets ready.</summary>
    internal static int Tries { get; set; } = 3;
    /// <summary>For tests: this try (from 0) counts as half set up.</summary>
    internal static Func<int, bool>? Half { get; set; }

    public static VirtualPad PlugIn(Action<IXbox360Controller> prepare)
    {
        for (var i = 0; ; i++)
        {
            var before = DriverPad.AllPaths();
            var client = new ViGEmClient();
            try
            {
                var pad = client.CreateXbox360Controller();
                prepare(pad);
                var proper = true;
                try { pad.Connect(); }
                catch (Win32Exception w) when (w.NativeErrorCode == 0) { proper = false; }
                if (Half?.Invoke(i) == true) proper = false;
                if (proper || i >= Tries - 1)
                {
                    string? path = null;
                    for (var n = 0; n < 80 && path is null; n++)
                    {
                        path = DriverPad.AllPaths().Except(before, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                        if (path is null) Thread.Sleep(50);
                    }
                    if (i > 0 || !proper) Log.Info(proper ? $"[controller] the virtual controller is ready after {i + 1} tries" : $"[controller] the virtual controller did not get ready in {i + 1} tries: used as it is");
                    return new VirtualPad { Pad = pad, Path = path, Proper = proper, _client = client };
                }
            }
            catch { client.Dispose(); throw; }
            Log.Info("[controller] the virtual controller was only half set up by Windows: plugged in anew");
            client.Dispose(); // unplugs it
            for (var n = 0; n < 60 && DriverPad.AllPaths().Except(before, StringComparer.OrdinalIgnoreCase).Any(); n++) Thread.Sleep(50);
            Thread.Sleep(PauseMs);
        }
    }

    public void Dispose()
    {
        try { Pad.Disconnect(); } catch { } // a half one does not know that it is plugged in
        try { _client?.Dispose(); } catch { }
        _client = null;
    }
}
