using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// HWiNFO counts frames too (PresentMon), in a Windows trace session (ETW) of its own. When HWiNFO is killed, that
/// session stays in Windows with nobody reading it. It fills its backing file in less than a minute, and from then on
/// LT MangoHud loses its events as well: its overlay disappeared or showed 0 fps about 45 seconds after Sidebar had
/// ended its HWiNFO (switching from the RTSS overlay to LT MangoHud). So the session is ended with HWiNFO.
/// </summary>
internal static class HwInfoTrace
{
    private const int NameChars = 1024, PropertiesSize = 120; // EVENT_TRACE_PROPERTIES on 64-bit Windows
    private const uint Stop = 1, NotFound = 4201;

    /// <summary>Ends the session a killed HWiNFO left behind. Does nothing while any HWiNFO runs.</summary>
    public static void EndOrphan()
    {
        foreach (var name in new[] { "HWiNFO64", "HWiNFO32" })
        {
            try
            {
                if (Running("HWiNFO64") || Running("HWiNFO32")) return;
                var size = PropertiesSize + 2 * NameChars * sizeof(char);
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.Copy(new byte[size], 0, buffer, size);
                    Marshal.WriteInt32(buffer, 0, size);                                             // Wnode.BufferSize
                    Marshal.WriteInt32(buffer, 112, PropertiesSize + NameChars * sizeof(char));      // LogFileNameOffset
                    Marshal.WriteInt32(buffer, 116, PropertiesSize);                                 // LoggerNameOffset
                    var result = ControlTrace(0, name, buffer, Stop);
                    if (result == 0) Log.Info($"[hwinfo] its trace session \"{name}\" was left behind: ended ({Marshal.ReadInt32(buffer, 88)} events lost in it)");
                    else if (result != NotFound) Log.Info($"[hwinfo] its trace session \"{name}\" could not be ended (error {result})");
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            catch (Exception ex) { Log.Error($"[hwinfo] trace session \"{name}\" could not be checked", ex); }
        }
    }

    private static bool Running(string name)
    {
        var found = Process.GetProcessesByName(name);
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    private static extern uint ControlTrace(ulong session, string name, IntPtr properties, uint control);
}
