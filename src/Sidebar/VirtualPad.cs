using System.ComponentModel;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace Sidebar;

/// <summary>
/// One virtual Xbox controller, plugged in properly or not at all. While Windows is still busy with a real controller that has
/// just been plugged in, the virtual one can take too long to get ready: ViGEmBus gives up after a second, but leaves it
/// plugged in half set up (its error is "The operation completed successfully"). No rumble or light comes back from it, and
/// games had trouble with its input. ControllerBridge therefore waits until Windows is done. Should it happen all the same, it
/// is unplugged and plugged in anew, but only once Windows shows its device: ViGEmBus passes over one that is not there yet when
/// the connection is closed. It appears a moment later all the same, belongs to nobody, and stays until Windows is restarted:
/// a ghost that has the first place in Steam and in games.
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
    private End _end = new();
    private HashSet<string> _before = [];

    /// <summary>Long enough for Steam to notice that the half one is gone.</summary>
    internal static int PauseMs { get; set; } = 4000;
    /// <summary>How often it is tried. For tests on a Windows without the Xbox driver, where it never gets ready.</summary>
    internal static int Tries { get; set; } = 3;
    /// <summary>For tests: this try (from 0) counts as half set up.</summary>
    internal static Func<int, bool>? Half { get; set; }

    /// <summary>How long a half set up one is waited for.</summary>
    internal static int AppearMs { get; set; } = 15000;

    /// <summary>The device that has come since then, null if there is none in this time.</summary>
    private static string? Appeared(HashSet<string> before, int ms)
    {
        for (var until = Environment.TickCount64 + ms; ; Thread.Sleep(50))
        {
            if (DriverPad.AllPaths().Except(before, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } path) return path;
            if (Environment.TickCount64 >= until) return null;
        }
    }

    /// <summary>keepFromWindows: Windows itself does not get this one, it has the real one (PadRights).</summary>
    public static VirtualPad PlugIn(Action<IXbox360Controller> prepare, bool keepFromWindows = false)
    {
        PadRights.Prepare(keepFromWindows);
        var told = false;
        for (var i = 0; ; i++)
        {
            var before = DriverPad.AllPaths();
            var client = new ViGEmClient();
            var end = new End();
            IXbox360Controller? pad = null;
            try
            {
                pad = client.CreateXbox360Controller();
                pad.FeedbackReceived += end.Stay; // before and after the others: see Close
                prepare(pad);
                pad.FeedbackReceived += end.Stay;
                var proper = true;
                try { pad.Connect(); }
                catch (Win32Exception w) when (w.NativeErrorCode == 0) { proper = false; }
                if (Half?.Invoke(i) == true) proper = false;
                var path = Appeared(before, proper ? 4000 : AppearMs);
                // The first time ever that Windows sees a virtual controller of this name: its rights count from the next time.
                if (!told && path is not null && PadRights.Set(Nefarius.Utilities.DeviceManagement.PnP.PnPDevice.GetDeviceByInterfaceId(path).InstanceId, keepFromWindows))
                {
                    told = true;
                    i--;
                    Log.Info("[controller] a virtual controller Windows has not seen before: plugged in anew with its rights");
                    PlugOut(client, pad!, end, before);
                    continue;
                }
                // Never seen: closing it now would leave a ghost, so it is kept, too.
                if (proper || path is null || i >= Tries - 1)
                {
                    if (i > 0 || !proper) Log.Info(proper ? $"[controller] the virtual controller is ready after {i + 1} tries" : $"[controller] the virtual controller did not get ready in {i + 1} tries: used as it is");
                    return new VirtualPad { Pad = pad, Path = path, Proper = proper, _client = client, _end = end, _before = before };
                }
            }
            catch { Appeared(before, 1000); Close(client, pad, end); throw; }
            Log.Info("[controller] the virtual controller was only half set up by Windows: plugged in anew");
            PlugOut(client, pad!, end, before);
        }
    }

    /// <summary>
    /// A thread of ViGEmClient waits for rumble and light. If the connection is closed while it waits, it ends. If it is just
    /// passing one on, it would ask again with what has been freed meanwhile, and that ends Sidebar without a word. So from
    /// here on it does not come back from passing one on.
    /// </summary>
    private sealed class End
    {
        public volatile bool Now;
        public void Stay(object sender, Xbox360FeedbackReceivedEventArgs e) { if (Now) Thread.Sleep(Timeout.Infinite); }
    }

    /// <summary>What such a thread still holds is never freed: one small object for each that was unplugged.</summary>
    private static readonly List<IXbox360Controller> Kept = [];

    private static void Close(ViGEmClient client, IXbox360Controller? pad, End end)
    {
        if (pad is not null) lock (Kept) Kept.Add(pad);
        end.Now = true;
        Thread.Sleep(50); // one that was on its way back is waiting again
        try { client.Dispose(); } catch { } // unplugs it
    }

    private static void PlugOut(ViGEmClient client, IXbox360Controller pad, End end, HashSet<string> before)
    {
        Close(client, pad, end);
        for (var n = 0; n < 60 && DriverPad.AllPaths().Except(before, StringComparer.OrdinalIgnoreCase).Any(); n++) Thread.Sleep(50);
        Thread.Sleep(PauseMs);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _client, null) is not { } client) return; // once only
        if (Path is null) Appeared(_before, 1000); // see above: never closed before it is there
        Close(client, Pad, _end);
    }
}
