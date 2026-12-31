using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// Xbox mode: an Xbox controller's own reports, read from the device itself. Windows' raw input brings the same ones, but
/// falls silent for good once the controller was hidden on the desktop. Only for the panel and Desktop Mode.
/// </summary>
internal static class HidPad
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, SafeFileHandle> Open = new(StringComparer.OrdinalIgnoreCase);
    private static bool _started;

    /// <summary>For tests: a Windows without Xbox mode.</summary>
    internal static bool Always { get; set; }

    public static void Start()
    {
        lock (Gate) { if (_started) return; _started = true; }
        new Thread(() => { while (true) { try { Look(); } catch (Exception ex) { Log.Once("hidpad", "[controller] the device itself: " + ex.Message); } Thread.Sleep(500); } })
            { IsBackground = true, Name = "Sidebar.HidPad" }.Start();
    }

    private static void Look()
    {
        if (!Always && !RealPad.InXboxMode)
        {
            lock (Gate) { foreach (var h in Open.Values) CancelIoEx(h, IntPtr.Zero); }
            return;
        }
        var paths = DriverPad.HidPaths();
        RawPad.Keep(paths);
        foreach (var path in paths)
        {
            if (!path.Contains("ig_", StringComparison.OrdinalIgnoreCase) || SonyPad.Kind(path) > 0) continue;
            lock (Gate) if (Open.ContainsKey(path)) continue;
            try { if (!DriverPad.IsReal(Nefarius.Utilities.DeviceManagement.PnP.PnPDevice.GetDeviceByInterfaceId(path))) continue; } catch { continue; } // plugged out just now
            var handle = CreateFileW(path, 0x80000000 /* read */, 3 /* shared */, IntPtr.Zero, 3, 0x40000000 /* overlapped */, IntPtr.Zero);
            if (handle.IsInvalid) { Log.Once("hidpad-open" + path, $"[controller] the device itself cannot be read (Windows error {Marshal.GetLastWin32Error()})"); handle.Dispose(); continue; }
            if (!HidD_GetPreparsedData(handle, out var description)) { handle.Dispose(); continue; }
            var caps = new byte[64];
            HidP_GetCaps(description, caps);
            var length = BitConverter.ToUInt16(caps, 4);
            if (length == 0) { HidD_FreePreparsedData(description); handle.Dispose(); continue; }
            lock (Gate) Open[path] = handle;
            new Thread(() => Loop(path, handle, description, length)) { IsBackground = true, Name = "Sidebar.HidPad.Read", Priority = ThreadPriority.AboveNormal }.Start();
        }
    }

    private static void Loop(string path, SafeFileHandle handle, IntPtr description, int length)
    {
        var last = default(Native.XINPUT_GAMEPAD);
        var device = RawPad.NameOf(path);
        // The device itself knows best. Raw input that has fallen silent never tells of a button that was let go.
        void Is(Native.XINPUT_GAMEPAD pad)
        {
            RawPad.Take(device, pad);
            PadSources.Set(PadSources.Raw, pad, device);
            PadSources.Set(PadSources.Device, pad, device);
        }
        Is(default);
        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, 1 /* unbuffered */, isAsync: true);
            var report = new byte[length];
            while ((Always || RealPad.InXboxMode) && stream.Read(report, 0, length) > 0)
            {
                var pad = RawPad.Decode(report, description);
                if (PadSources.Same(pad, last)) continue;
                last = pad;
                Is(pad);
                if (pad.wButtons != 0) Log.Once("hidpad-input", "[controller] Xbox mode: input from the device itself");
            }
        }
        catch { } // plugged out, or Xbox mode has ended
        lock (Gate) Open.Remove(path);
        if (!PadSources.Same(last, default)) Is(default); // nothing stays pressed
        HidD_FreePreparsedData(description);
        handle.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, [Out] byte[] caps);
}
