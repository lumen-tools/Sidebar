using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Nefarius.Utilities.DeviceManagement.PnP;

namespace Sidebar;

/// <summary>
/// The real controllers, asked of Windows' own Xbox controller driver instead of XInput. In Xbox mode XInput gives a
/// controller's input only to the program in front; the driver answers every program that may open the controller, also one
/// that is hidden from all others. Every controller that works with XInput has this interface: built in, by cable or wireless.
/// A controller keeps its place (0 to 3) as long as it is connected: the slot Windows has given it.
/// </summary>
internal static class DriverPad
{
    private static readonly Guid Interface = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");
    private const uint GetInformation = 0x80006000, GetLed = 0x8000E008, GetState = 0x8000E00C, SetState = 0x8000A010;

    private sealed class Pad { public required string Path, Id; public required SafeFileHandle Handle; public int Place; public ushort Version; }

    private static readonly object Gate = new();
    private static readonly List<Pad> Pads = new();
    private static long _nextLook;
    private static string _failed = "";

    /// <summary>For tests, where the "real" controller is a virtual one, too.</summary>
    internal static Func<PnPDevice, bool>? CountsAsReal { get; set; }
    internal static bool IsReal(PnPDevice device) => CountsAsReal?.Invoke(device) ?? !device.IsVirtual();

    /// <summary>Like XInputGetState with the Xbox button (0: connected), for the place of a real controller.</summary>
    public static uint Read(uint place, out Native.XINPUT_STATE state)
    {
        state = default;
        lock (Gate)
        {
            Look(false);
            foreach (var pad in Pads)
                if (pad.Place == place)
                {
                    if (Ask(pad, out state)) return 0;
                    Drop(pad);
                    _nextLook = 0;
                    break;
                }
        }
        return 1167; // not connected
    }

    /// <summary>A device came or went: looked for again at once.</summary>
    public static void Changed() { lock (Gate) _nextLook = 0; }

    public static int Count { get { lock (Gate) { Look(false); return Pads.Count; } } }

    private static void Look(bool now)
    {
        if (!now && Environment.TickCount64 < _nextLook) return;
        _nextLook = Environment.TickCount64 + 1500;
        var there = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var i = 0; Devcon.FindByInterfaceGuid(Interface, out var path, out _, i); i++)
            {
                if (path is null) continue;
                var device = PnPDevice.GetDeviceByInterfaceId(path);
                if (!IsReal(device)) continue;
                there.Add(path);
                if (Pads.Any(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                if (Open(path) is not { } handle) continue;
                var pad = new Pad { Path = path, Id = device.InstanceId, Handle = handle, Version = VersionOf(handle) };
                if (!Ask(pad, out _)) { handle.Dispose(); continue; } // a receiver without a controller
                var place = PlaceOf(handle, pad.Version);
                pad.Place = place >= 0 && Pads.All(p => p.Place != place) ? place : Enumerable.Range(0, 4).FirstOrDefault(n => Pads.All(p => p.Place != n), -1);
                if (pad.Place < 0) { handle.Dispose(); continue; }
                Pads.Add(pad);
                Log.Info($"[controller] read from the driver: {pad.Id}, slot {pad.Place + 1}");
            }
        }
        catch (Exception ex) { Log.Once("driver-pad", "[controller] the driver's controllers could not be listed: " + ex.Message); return; }
        foreach (var gone in Pads.Where(p => !there.Contains(p.Path)).ToList()) Drop(gone);
    }

    private static void Drop(Pad pad) { Pads.Remove(pad); pad.Handle.Dispose(); }

    private static SafeFileHandle? Open(string path)
    {
        var handle = CreateFileW(path, 0xC0000000 /* read, write */, 3 /* shared */, IntPtr.Zero, 3 /* existing */, 0x80, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var text = $"[controller] the driver refuses {path} (Windows error {Marshal.GetLastWin32Error()})";
        if (_failed != text) Log.Info(_failed = text);
        handle.Dispose();
        return null;
    }

    private static ushort VersionOf(SafeFileHandle handle)
    {
        var info = new byte[12];
        return DeviceIoControl(handle, GetInformation, null, 0, info, info.Length, out var got, IntPtr.Zero) && got >= 2 ? BitConverter.ToUInt16(info) : (ushort)0x0101;
    }

    // Version, number of the controller at this device (a receiver's others are devices of their own today).
    private static byte[] Request(ushort version) => version >= 0x0101 ? [1, 1, 0] : [0];

    private static bool Ask(Pad pad, out Native.XINPUT_STATE state)
    {
        state = default;
        var ask = Request(pad.Version);
        var answer = new byte[29];
        if (!DeviceIoControl(pad.Handle, GetState, ask, ask.Length, answer, answer.Length, out var got, IntPtr.Zero)) return false;
        if (pad.Version < 0x0101 || got < 23 || answer[2] != 1) return false;
        state.dwPacketNumber = BitConverter.ToUInt32(answer, 5);
        state.Gamepad = new Native.XINPUT_GAMEPAD
        {
            wButtons = BitConverter.ToUInt16(answer, 11), bLeftTrigger = answer[13], bRightTrigger = answer[14],
            sThumbLX = BitConverter.ToInt16(answer, 15), sThumbLY = BitConverter.ToInt16(answer, 17),
            sThumbRX = BitConverter.ToInt16(answer, 19), sThumbRY = BitConverter.ToInt16(answer, 21),
        };
        return true;
    }

    /// <summary>The slot a controller shows on its ring of light: XInput gives it the same one in every program (-1: none yet).</summary>
    private static int PlaceOf(SafeFileHandle handle, ushort version)
    {
        var ask = Request(version);
        var answer = new byte[3];
        if (!DeviceIoControl(handle, GetLed, ask, ask.Length, answer, answer.Length, out var got, IntPtr.Zero) || got < 3) return -1;
        return answer[2] switch { >= 2 and <= 5 => answer[2] - 2, >= 6 and <= 9 => answer[2] - 6, _ => -1 };
    }

    /// <summary>
    /// Gives the virtual controller the first slot and the real one the virtual one's, for every program that starts from now
    /// on: many games read only the first. Nothing is switched off or plugged out for it. Tells whether it was done.
    /// </summary>
    public static bool SwapPlaces(string virtualPath, int virtualPlace, int realPlace)
    {
        try
        {
            using var other = Open(virtualPath);
            lock (Gate)
            {
                Look(true);
                if (other is null || Pads.FirstOrDefault(p => p.Place == realPlace) is not { } real) return false;
                return Light(real.Handle, virtualPlace) && Light(other, realPlace) && PlaceOf(other, VersionOf(other)) == realPlace;
            }
        }
        catch (Exception ex) { Log.Error("[controller] slots could not be swapped", ex); return false; }
    }

    private static bool Light(SafeFileHandle handle, int place)
    {
        byte[] ask = [0, (byte)(6 + place), 0, 0, 1 /* the light only */];
        return DeviceIoControl(handle, SetState, ask, ask.Length, null, 0, out _, IntPtr.Zero);
    }

    /// <summary>The virtual controllers' devices at the driver, for finding the one that has just been plugged in.</summary>
    public static HashSet<string> VirtualPaths()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; Devcon.FindByInterfaceGuid(Interface, out var path, out _, i); i++)
            if (path is not null && !IsReal(PnPDevice.GetDeviceByInterfaceId(path))) found.Add(path);
        return found;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);
}
