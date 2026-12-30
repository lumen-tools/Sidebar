using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// Xbox mode: an Xbox controller's own reports, read from the device itself. Windows' raw input brings the same ones, but
/// falls silent for good once the controller was hidden on the desktop. For the panel and Desktop Mode, and on the desktop for
/// the Game Bar (ControllerBridge): while it is open, the driver tells other programs of the Xbox button only.
/// </summary>
internal static class HidPad
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, SafeFileHandle> Open = new(StringComparer.OrdinalIgnoreCase);
    private static bool _started;

    /// <summary>For tests: a Windows without Xbox mode.</summary>
    internal static bool Always { get; set; }

    /// <summary>The Game Bar is open on the desktop, and only the virtual controller reaches it.</summary>
    public static volatile bool ForGameBar;
    private static bool Wanted => Always || RealPad.InXboxMode || ForGameBar;
    private static readonly Dictionary<string, (string Port, Native.XINPUT_GAMEPAD Pad)> States = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the controller at this USB port reports itself. False: it is not read at the moment.</summary>
    public static bool Read(string port, out Native.XINPUT_GAMEPAD pad)
    {
        lock (Gate)
            foreach (var state in States.Values)
                if (state.Port.Equals(port, StringComparison.OrdinalIgnoreCase)) { pad = state.Pad; return true; }
        pad = default;
        return false;
    }

    public static void Start()
    {
        lock (Gate) { if (_started) return; _started = true; }
        new Thread(() => { while (true) { try { Look(); } catch (Exception ex) { Log.Once("hidpad", "[controller] the device itself: " + ex.Message); } for (var i = 0; i < 20; i++) { var before = Wanted; Thread.Sleep(25); if (Wanted && !before) break; } } })
            { IsBackground = true, Name = "Sidebar.HidPad" }.Start();
    }

    private static void Look()
    {
        if (!Wanted)
        {
            lock (Gate) { foreach (var h in Open.Values) CancelIoEx(h, IntPtr.Zero); }
            return;
        }
        foreach (var path in DriverPad.HidPaths())
        {
            if (!path.Contains("ig_", StringComparison.OrdinalIgnoreCase) || SonyPad.Kind(path) > 0) continue;
            lock (Gate) if (Open.ContainsKey(path)) continue;
            string id;
            try { var device = Nefarius.Utilities.DeviceManagement.PnP.PnPDevice.GetDeviceByInterfaceId(path); if (!DriverPad.IsReal(device)) continue; id = device.InstanceId; } catch { continue; } // plugged out just now
            var handle = CreateFileW(path, 0x80000000 /* read */, 3 /* shared */, IntPtr.Zero, 3, 0x40000000 /* overlapped */, IntPtr.Zero);
            if (handle.IsInvalid) { Log.Once("hidpad-open" + path, $"[controller] the device itself cannot be read (Windows error {Marshal.GetLastWin32Error()})"); handle.Dispose(); continue; }
            if (!HidD_GetPreparsedData(handle, out var description)) { handle.Dispose(); continue; }
            var caps = new byte[64];
            HidP_GetCaps(description, caps);
            var length = BitConverter.ToUInt16(caps, 4);
            if (length == 0) { HidD_FreePreparsedData(description); handle.Dispose(); continue; }
            lock (Gate) Open[path] = handle;
            var port = PadLink.Port(id) ?? "";
            new Thread(() => Loop(path, port, handle, description, length)) { IsBackground = true, Name = "Sidebar.HidPad.Read", Priority = ThreadPriority.AboveNormal }.Start();
        }
    }

    private static void Loop(string path, string port, SafeFileHandle handle, IntPtr description, int length)
    {
        var last = default(Native.XINPUT_GAMEPAD);
        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, 1 /* unbuffered */, isAsync: true);
            var report = new byte[length];
            lock (Gate) States[path] = (port, default);
            while (Wanted && stream.Read(report, 0, length) > 0)
            {
                var pad = RawPad.Decode(report, description);
                lock (Gate) States[path] = (port, pad);
                if (!Always && !RealPad.InXboxMode || PadSources.Same(pad, last)) continue;
                last = pad;
                RawPad.Take(pad);
                PadSources.Set(PadSources.Device, pad);
                if (pad.wButtons != 0) Log.Once("hidpad-input", "[controller] Xbox mode: input from the device itself");
            }
        }
        catch { } // plugged out, or Xbox mode has ended
        lock (Gate) { Open.Remove(path); States.Remove(path); }
        if (!PadSources.Same(last, default)) { RawPad.Take(default); PadSources.Set(PadSources.Device, default); } // nothing stays pressed
        HidD_FreePreparsedData(description);
        handle.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, [Out] byte[] caps);
}
