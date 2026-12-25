using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace Sidebar;

/// <summary>
/// Who moves the mouse pointer while Desktop Mode is on. Windows marks what a program sends (a real mouse or touchpad has
/// no such mark), and Sidebar signs its own. A pointer that another program keeps moving is another gamepad cursor: the
/// Game Bar's. Listens only while Desktop Mode is on; nothing is held back or changed.
/// </summary>
internal sealed class PointerWatch : IDisposable
{
    /// <summary>Sidebar's signature on its own mouse events.</summary>
    public static readonly IntPtr Own = new(0x53494442);

    private const int Enough = 6;           // moves by another program ...
    private const long Within = 500;        // ... in this time (ms); a single jump of the pointer is not a cursor

    private readonly HookProc _proc; // kept: Windows calls it
    private readonly Thread _thread;
    private uint _threadId;
    private volatile bool _ready;
    private readonly long[] _times = new long[Enough];
    private int _next;
    private long _any;
    private int _injected, _set, _hardware;
    private int _x = int.MinValue, _y;

    /// <summary>Called on the hook's thread or the caller of Sample.</summary>
    public event Action<string>? Other;

    public PointerWatch()
    {
        _proc = Hook;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sidebar.PointerWatch", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Loop()
    {
        _threadId = GetCurrentThreadId();
        var hook = SetWindowsHookExW(14 /* MOUSE_LL */, _proc, GetModuleHandleW(null), 0);
        if (hook == IntPtr.Zero) { Log.Info($"[cursor] pointer cannot be watched ({Marshal.GetLastWin32Error()})"); return; }
        _ready = true;
        while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
        UnhookWindowsHookEx(hook);
    }

    private IntPtr Hook(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && message == 0x0200 /* WM_MOUSEMOVE */)
        {
            var e = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data);
            var now = Environment.TickCount64;
            Volatile.Write(ref _any, now);
            if (e.extra == Own) { }
            else if (((ulong)e.extra.ToInt64() & 0xFFFFFF00) == 0xFF515700) { } // touch and pen
            else if ((e.flags & 1) == 0) _hardware++;
            else { _injected++; Count(now, $"sent by a program (flags {e.flags:X}, mark {e.extra.ToInt64():X})"); }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    /// <summary>
    /// A few times in a tenth of a second: a pointer that moves without any mouse event was put there by a program.
    /// </summary>
    public void Sample(int x, int y, bool showing)
    {
        if (!_ready) return;
        var now = Environment.TickCount64;
        var moved = _x != int.MinValue && (x != _x || y != _y);
        (_x, _y) = (x, y);
        if (!moved || !showing || now - Volatile.Read(ref _any) < 100) return;
        _set++;
        Count(now, "put by a program");
    }

    private void Count(long now, string how)
    {
        lock (_times)
        {
            var oldest = _times[_next];
            _times[_next] = now;
            _next = (_next + 1) % Enough;
            if (oldest == 0 || now - oldest > Within) return;
            Array.Clear(_times);
        }
        Other?.Invoke(how);
    }

    /// <summary>What moved the pointer besides Sidebar, for the log.</summary>
    public string Summary => $"moves by a program {_injected}, put by a program {_set}, by a mouse or touchpad {_hardware}; Windows notes: {Noted()}";

    /// <summary>What the Game Bar notes about its cursor (not documented by Microsoft; only for the log).</summary>
    private static string Noted()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Volatile Environment\GameInput");
            return key is null ? "nothing" : string.Join(", ", key.GetValueNames().Select(n => $"{n}={key.GetValue(n)}"));
        }
        catch (Exception ex) { return ex.Message; }
    }

    public void Dispose()
    {
        for (var i = 0; i < 50 && _threadId == 0; i++) Thread.Sleep(2);
        PostThreadMessageW(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
    }

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public int x, y; public uint mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; public uint priv; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, uint message, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
