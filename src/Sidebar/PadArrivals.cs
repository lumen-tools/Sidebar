using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>Told by Windows at once when an Xbox controller's own device (HID, "IG_") or a PlayStation controller comes or goes. The names are instance ids.</summary>
internal sealed class PadArrivals : IDisposable
{
    /// <summary>For tests: other controllers, too.</summary>
    internal static bool All { get; set; }

    private readonly BlockingCollection<(bool Came, string Id)> _news = new();
    private readonly Callback _callback; // kept: Windows calls it as long as it is registered
    private IntPtr _registered;

    public PadArrivals(Action<bool, string> told)
    {
        _callback = OnNews;
        var filter = new byte[416]; // CM_NOTIFY_FILTER: size, flags, type (0: device interfaces), reserved, class
        BitConverter.GetBytes(416).CopyTo(filter, 0);
        new Guid("4D1E55B2-F16F-11CF-88CB-001111000030").ToByteArray().CopyTo(filter, 16);
        var result = CM_Register_Notification(filter, IntPtr.Zero, _callback, out _registered);
        if (result != 0) { Log.Info($"[controller] Windows does not tell of new controllers ({result})"); return; }
        new Thread(() =>
        {
            foreach (var (came, id) in _news.GetConsumingEnumerable())
                try { told(came, id); }
                catch (Exception ex) { Log.Error("[controller] a controller that " + (came ? "came" : "went"), ex); }
        }) { IsBackground = true, Name = "Sidebar.PadArrivals", Priority = ThreadPriority.Highest }.Start();
    }

    private uint OnNews(IntPtr registered, IntPtr context, int action, IntPtr data, uint size)
    {
        try
        {
            // CM_NOTIFY_EVENT_DATA: type, reserved, class (16 bytes), then the name of the interface.
            if (action is 0 or 1 && Marshal.PtrToStringUni(data + 24) is { } name && InstanceId(name) is { } id && (All || id.Contains("IG_", StringComparison.Ordinal) || SonyPad.Kind(id) > 0))
                _news.TryAdd((action == 0, id));
        }
        catch { } // ended
        return 0;
    }

    /// <summary>\\?\HID#VID_045E&amp;PID_0B12&amp;IG_00#7&amp;1&amp;0&amp;0000#{class} -> HID\VID_045E&amp;PID_0B12&amp;IG_00\7&amp;1&amp;0&amp;0000, in capitals as Windows lists it</summary>
    internal static string? InstanceId(string name)
    {
        var end = name.LastIndexOf("#{", StringComparison.Ordinal);
        return name.Length > 4 && name.StartsWith(@"\\", StringComparison.Ordinal) && end > 4 ? name[4..end].Replace('#', '\\').ToUpperInvariant() : null;
    }

    public void Dispose()
    {
        if (_registered != IntPtr.Zero) CM_Unregister_Notification(_registered);
        _registered = IntPtr.Zero;
        _news.CompleteAdding();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Callback(IntPtr registered, IntPtr context, int action, IntPtr data, uint size);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Register_Notification(byte[] filter, IntPtr context, Callback callback, out IntPtr registered);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Unregister_Notification(IntPtr registered);
}
