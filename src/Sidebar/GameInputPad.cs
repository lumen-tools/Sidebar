using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Xbox mode: the controller through GameInput, Windows' own interface for controllers. It is the only one that is made to
/// also bring them to a program that is not in front, whatever is in front; XInput and the driver bring nothing there, and
/// an Xbox controller on a cable or its wireless receiver brings nothing on the device itself either. Only reading.
/// The first version of the interface, which every Windows 11 has built in, also when a newer one is installed.
/// </summary>
internal static unsafe class GameInputPad
{
    private const uint Gamepad = 0x40000, BackgroundInput = 0x40, BackgroundXboxButton = 0x80, XboxButton = 1;
    /// <summary>For tests.</summary>
    internal static uint FocusPolicy { get; set; } = BackgroundInput | BackgroundXboxButton;
    private static readonly object Gate = new();
    private static IntPtr _input;
    private static bool _started;

    /// <summary>The Xbox button is held on any controller. GameInput tells of it by itself, and it is told to a program in the background, too.</summary>
    public static bool XboxHeld => _xboxHeld;
    private static volatile bool _xboxHeld;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static void XboxChanged(ulong token, IntPtr context, IntPtr device, ulong time, uint now, uint before) => _xboxHeld = (now & XboxButton) != 0;

    /// <summary>The state of the controller used last. False: none, or not ready yet (the first call only starts it).</summary>
    public static bool Read(out Native.XINPUT_GAMEPAD pad)
    {
        pad = default;
        lock (Gate)
        {
            if (!_started)
            {
                _started = true;
                new Thread(Start) { IsBackground = true, Name = "Sidebar.GameInput" }.Start(); // it may start a service of Windows first
            }
            if (_input == IntPtr.Zero) return false;
            IntPtr reading;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr*, int>)Method(_input, 4 /* GetCurrentReading */))(_input, Gamepad, IntPtr.Zero, &reading) < 0 || reading == IntPtr.Zero)
                return false;
            State state;
            var got = ((delegate* unmanaged[Stdcall]<IntPtr, State*, byte>)Method(reading, 22 /* GetGamepadState */))(reading, &state) != 0;
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Method(reading, 2 /* Release */))(reading);
            if (!got) return false;
            for (var i = 0; i < Bits.Length; i++) if ((state.Buttons & (1u << i)) != 0) pad.wButtons |= Bits[i];
            (pad.bLeftTrigger, pad.bRightTrigger) = (Trigger(state.LeftTrigger), Trigger(state.RightTrigger));
            (pad.sThumbLX, pad.sThumbLY) = (Axis(state.LeftX), Axis(state.LeftY));
            (pad.sThumbRX, pad.sThumbRY) = (Axis(state.RightX), Axis(state.RightY));
            return true;
        }
    }

    private static void Start()
    {
        try
        {
            var result = GameInputCreate(out var input);
            if (result < 0 || input == IntPtr.Zero) { Log.Info($"[controller] GameInput not available (0x{result:X8})"); return; }
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, void>)Method(input, 21 /* SetFocusPolicy */))(input, FocusPolicy);
            // Windows 11 before 24H2 has another method in this place; Xbox mode came later.
            if (Environment.OSVersion.Version.Build >= 26100)
            {
                ulong token;
                var told = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, delegate* unmanaged[Stdcall]<ulong, IntPtr, IntPtr, ulong, uint, uint, void>, ulong*, int>)Method(input, 10 /* RegisterSystemButtonCallback */))
                    (input, IntPtr.Zero, XboxButton, IntPtr.Zero, &XboxChanged, &token);
                if (told < 0) Log.Info($"[controller] GameInput does not tell of the Xbox button (0x{told:X8})");
            }
            lock (Gate) _input = input;
        }
        catch (Exception ex) { Log.Info("[controller] GameInput not available: " + ex.Message); } // an older Windows has none
    }

    private static IntPtr Method(IntPtr of, int number) => (*(IntPtr**)of)[number];
    private static byte Trigger(float pull) => (byte)Math.Clamp(pull * 255f, 0f, 255f);
    private static short Axis(float way) => (short)Math.Clamp(way * 32767f, -32767f, 32767f);

    // Menu View A B X Y, D-pad up down left right, LB RB, left stick right stick
    private static readonly ushort[] Bits = [0x0010, 0x0020, 0x1000, 0x2000, 0x4000, 0x8000, 0x0001, 0x0002, 0x0004, 0x0008, 0x0100, 0x0200, 0x0040, 0x0080];

    [StructLayout(LayoutKind.Sequential)] private struct State { public uint Buttons; public float LeftTrigger, RightTrigger, LeftX, LeftY, RightX, RightY; }
    [DllImport("gameinput.dll")] private static extern int GameInputCreate(out IntPtr input);
}
