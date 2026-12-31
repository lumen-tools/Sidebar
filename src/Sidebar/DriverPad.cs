using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Nefarius.Utilities.DeviceManagement.PnP;

namespace Sidebar;

/// <summary>
/// The real controllers, asked of Windows' own Xbox controller driver instead of XInput. In Xbox mode XInput gives a
/// controller's input only to the program in front; the driver answers every program that may open the controller, also one
/// that is hidden from all others. Every controller that works with XInput has this interface: built in, by cable or wireless.
/// PlayStation controllers have no such driver and are read by SonyPad; here they count like the others.
/// A controller keeps its place (0 to 3) as long as it is connected: the slot Windows has given it.
/// </summary>
internal static class DriverPad
{
    private static readonly Guid Interface = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");
    private const uint GetInformation = 0x80006000, GetLed = 0x8000E008, GetState = 0x8000E00C, SetState = 0x8000A010;

    private static readonly Guid HidInterface = new("4D1E55B2-F16F-11CF-88CB-001111000030");
    private sealed class Pad { public required string Path, Id; public SafeFileHandle? Handle; public SonyPad? Sony; public int Place; public ushort Version; public void Close() { Handle?.Dispose(); Sony?.Dispose(); } }

    private static readonly object Gate = new(), LookGate = new();
    private static readonly List<Pad> Pads = new();
    private static readonly AutoResetEvent LookSignal = new(false);
    private static bool _started;
    private static string _failed = "", _listed = "?";
    private static long _notBefore;

    /// <summary>For tests, where the "real" controller is a virtual one, too.</summary>
    internal static Func<PnPDevice, bool>? CountsAsReal { get; set; }
    internal static bool IsReal(PnPDevice device) => CountsAsReal?.Invoke(device) ?? !device.IsVirtual();

    /// <summary>Like XInputGetState with the Xbox button (0: connected), for the place of a real controller.</summary>
    public static uint Read(uint place, out Native.XINPUT_STATE state)
    {
        if (!_started) Start();
        lock (Gate)
            foreach (var pad in Pads)
                if (pad.Place == place)
                {
                    if (Ask(pad, out state)) return 0;
                    Drop(pad);
                    LookNow();
                    break;
                }
        state = default;
        return 1167; // not connected
    }

    /// <summary>Looks for controllers on a thread of its own: asking Windows for its devices takes time, and passing on must not wait for it.</summary>
    private static void Start()
    {
        lock (LookGate)
        {
            if (_started) return;
            _started = true;
            Look();
            new Thread(() => { while (true) { LookSignal.WaitOne(1000); lock (LookGate) Look(); } }) { IsBackground = true, Name = "Sidebar.DriverPad" }.Start();
        }
    }

    /// <summary>Looked for again at once.</summary>
    public static void LookNow() { _listed = "?"; LookSignal.Set(); }

    /// <summary>Within LookGate. Asks for more than the names only when these have changed, or a controller was lost.</summary>
    private static void Look()
    {
        if (Environment.TickCount64 < Interlocked.Read(ref _notBefore)) return;
        try
        {
            List<string> xbox = Listed(Interface), sony = Listed(HidInterface).Where(p => SonyPad.Kind(p) > 0).ToList();
            var all = string.Join('|', xbox) + "||" + string.Join('|', sony);
            if (all == _listed) return;
            _listed = all;
            var again = false;
            List<Pad> gone;
            lock (Gate) { gone = Pads.Where(p => !xbox.Contains(p.Path) && !sony.Contains(p.Path)).ToList(); foreach (var pad in gone) Drop(pad); }
            foreach (var path in xbox.Concat(sony))
            {
                lock (Gate) if (Pads.Any(p => p.Path == path)) continue;
                PnPDevice device;
                try { device = PnPDevice.GetDeviceByInterfaceId(path); if (!IsReal(device)) continue; }
                catch { again = true; continue; } // plugged out just now
                if (SonyPad.Kind(path) is var kind and > 0)
                {
                    if (SonyPad.Open(path, kind) is { } pad) Settle(new Pad { Path = path, Id = device.InstanceId, Sony = pad }, -1);
                    continue;
                }
                if (Open(path) is not { } handle) { again = true; continue; }
                var found = new Pad { Path = path, Id = device.InstanceId, Handle = handle, Version = VersionOf(handle) };
                if (Ask(found, out _)) Settle(found, PlaceOf(handle, found.Version));
                else { found.Close(); again = true; } // not ready yet, or a receiver without a controller
            }
            if (again) _listed = "?"; // tried again in a second
        }
        catch (Exception ex) { Log.Once("driver-pad", "[controller] the controllers could not be listed: " + ex.Message); }
    }

    /// <summary>The names of the devices with this interface that are there. Quick.</summary>
    private static List<string> Listed(Guid of)
    {
        for (var i = 0; i < 5; i++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out var length, ref of, null, 0) != 0 || length < 2) return new();
            var names = new char[length];
            var result = CM_Get_Device_Interface_ListW(ref of, null, names, length, 0);
            if (result == 0) return new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (result != 0x1A /* another one came meanwhile */) break;
        }
        return new();
    }

    /// <summary>The place it is asked for, or else the first free one. (The places of the virtual controllers are XInput's, not these.)</summary>
    private static void Settle(Pad pad, int place)
    {
        lock (Gate)
        {
            pad.Place = place >= 0 && Pads.All(p => p.Place != place) ? place : Enumerable.Range(0, 4).FirstOrDefault(n => Pads.All(p => p.Place != n), -1);
            if (pad.Place < 0) { pad.Close(); return; } // a fifth one
            Pads.Add(pad);
        }
        Interlocked.Exchange(ref _cameAt, Environment.TickCount64);
        Log.Info($"[controller] {(pad.Sony is null ? "read from the driver" : "PlayStation controller")}: {pad.Id}, place {pad.Place + 1}");
    }

    private static void Drop(Pad pad) { Pads.Remove(pad); pad.Close(); }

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
        if (pad.Sony is { } sony) { state = sony.State; return !sony.Gone; }
        if (pad.Handle is null) return false;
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
    /// Gives a virtual controller this slot, and its real one (at this place) another, for every program that starts from
    /// now on: many games read only the first. Nothing is switched off or plugged out for it. Tells whether it was done.
    /// </summary>
    public static bool GiveSlot(string virtualPath, int slot, int place)
    {
        try
        {
            using var other = Open(virtualPath);
            if (other is null) return false;
            var version = VersionOf(other);
            lock (Gate)
            {
                if (Pads.FirstOrDefault(p => p.Place == place)?.Handle is { } real)
                {
                    var its = PlaceOf(other, version);
                    Light(real, its >= 0 && its != slot ? its : slot < 3 ? slot + 1 : 0);
                }
                return Light(other, slot) && PlaceOf(other, version) == slot;
            }
        }
        catch (Exception ex) { Log.Error("[controller] slot could not be set", ex); return false; }
    }

    /// <summary>
    /// A program that notices the new virtual controller a moment later (any that reads controllers) may give it another slot,
    /// the one after the real one. A game started then finds the first slot empty. Tells whether it had to be put right.
    /// </summary>
    public static bool KeepSlot(string virtualPath, int slot, int place)
    {
        using (var pad = Open(virtualPath))
            if (pad is null || PlaceOf(pad, VersionOf(pad)) == slot) return false;
        return GiveSlot(virtualPath, slot, place);
    }

    /// <summary>
    /// The slot for one more virtual controller: the first free one. Never the real one's: Windows may give a controller that
    /// is just plugged in the second slot although it is the only one, and a game that reads the first would get nothing.
    /// </summary>
    public static int FreeSlot(IEnumerable<int> taken) => Enumerable.Range(0, 4).Except(taken).First();

    /// <summary>
    /// The real controllers get the first slots, the first one number 1, except those that virtual ones still have. Never the
    /// number a controller had when Sidebar found it: that can be one an earlier Sidebar gave it on the desktop, and it would
    /// move on from update to update (a handheld's only controller was number 3 in the end).
    /// </summary>
    public static void FirstPlaces(IEnumerable<int>? taken = null)
    {
        if (!_started) Start();
        lock (Gate)
        {
            var free = new Queue<int>(Enumerable.Range(0, 4).Except(taken ?? []));
            foreach (var pad in Pads.OrderBy(p => p.Place))
            {
                if (pad.Handle is not { } handle || !free.TryDequeue(out var slot)) continue;
                var had = PlaceOf(handle, pad.Version);
                if (had == slot) continue;
                if (Light(handle, slot)) Log.Once($"first{had}{slot}", $"[controller] the real controller is number {slot + 1} (it was {(had < 0 ? "none yet" : had + 1)})");
            }
        }
    }

    private static long _cameAt = long.MinValue / 2;
    /// <summary>A controller came a moment ago: Windows and other programs may still give it a number.</summary>
    public static bool JustCame => Environment.TickCount64 - Interlocked.Read(ref _cameAt) < 6000;

    public static int Count { get { lock (Gate) return Pads.Count; } }
    /// <summary>A PlayStation controller has this place.</summary>
    public static bool IsSony(uint place)
    {
        if (!_started) Start();
        lock (Gate) { foreach (var pad in Pads) if (pad.Place == place) return pad.Sony is not null; }
        return false;
    }
    public static string? IdOf(int place) { lock (Gate) return Pads.FirstOrDefault(p => p.Place == place)?.Id; }

    /// <summary>Closed for a moment, so that it can be switched off.</summary>
    public static void LetGo(int place)
    {
        Interlocked.Exchange(ref _notBefore, Environment.TickCount64 + 1500);
        lock (Gate) if (Pads.FirstOrDefault(p => p.Place == place) is { } pad) Drop(pad);
    }

    /// <summary>It is back already: looked for at once, without waiting for the end of LetGo's time.</summary>
    public static void LookAgain() { Interlocked.Exchange(ref _notBefore, 0); LookNow(); }

    /// <summary>Rumble for the real controller at this place.</summary>
    public static bool Rumble(uint place, byte large, byte small)
    {
        byte[] ask = [0, 0, large, small, 2 /* the motors only */];
        lock (Gate)
            return Pads.FirstOrDefault(p => p.Place == place) is { } pad
                && (pad.Sony?.Rumble(large, small) ?? DeviceIoControl(pad.Handle!, SetState, ask, ask.Length, null, 0, out _, IntPtr.Zero));
    }

    private static bool Light(SafeFileHandle handle, int place)
    {
        byte[] ask = [0, (byte)(6 + place), 0, 0, 1 /* the light only */];
        return DeviceIoControl(handle, SetState, ask, ask.Length, null, 0, out _, IntPtr.Zero);
    }

    /// <summary>Every way a program can have a real controller open: the driver's device, its HID part, PlayStation controllers.</summary>
    public static List<string> RealPaths() => Listed(Interface).Concat(Listed(HidInterface).Where(p => SonyPad.Kind(p) > 0 || p.Contains("ig_", StringComparison.OrdinalIgnoreCase)))
        .Where(p => { try { return IsReal(PnPDevice.GetDeviceByInterfaceId(p)); } catch { return false; } }).ToList();

    public static List<string> HidPaths() => Listed(HidInterface);

    /// <summary>All devices at the driver, for finding the virtual one that has just been plugged in.</summary>
    public static HashSet<string> AllPaths() => Listed(Interface).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Windows' Xbox interface is on this very device; asked also of one that is not there now.</summary>
    public static bool HasXboxInterface(string instanceId)
    {
        var of = Interface;
        return CM_Get_Device_Interface_List_SizeW(out var length, ref of, instanceId, 1 /* all, not only those that are there */) == 0 && length > 1;
    }

    /// <summary>When Windows saw this device connect the last time, UTC (null: not told).</summary>
    public static DateTime? ConnectedAt(string instanceId)
    {
        var key = new PropertyKey { Set = new("83DA6326-97A6-4088-9453-A1923F573B29"), Id = 102 }; // DEVPKEY_Device_LastArrivalDate
        var size = 8;
        return CM_Locate_DevNodeW(out var node, instanceId, 0) == 0 && CM_Get_DevNode_PropertyW(node, ref key, out var type, out var time, ref size, 0) == 0
            && type == 0x10 /* a time */ ? DateTime.FromFileTimeUtc(time) : null;
    }

    /// <summary>A USB hub: with whatever else is plugged into it, no part of a controller.</summary>
    public static bool IsHub(string instanceId)
    {
        try { return PnPDevice.GetDeviceByInstanceId(instanceId, DeviceLocationFlags.Phantom).GetProperty<string>(DevicePropertyKey.Device_Service)?.Contains("hub", StringComparison.OrdinalIgnoreCase) == true; }
        catch { return false; }
    }

    /// <summary>The device this one belongs to (null: not told, or it is at a hub itself).</summary>
    public static string? ParentOf(string instanceId)
    {
        try { return PnPDevice.GetDeviceByInstanceId(instanceId, DeviceLocationFlags.Phantom).GetProperty<string>(DevicePropertyKey.Device_Parent) is { Length: > 0 } parent && !IsHub(parent) ? parent : null; }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Set; public uint Id; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, out long value, ref int size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out int length, ref Guid of, string? device, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(ref Guid of, string? device, [Out] char[] names, int length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);
}
