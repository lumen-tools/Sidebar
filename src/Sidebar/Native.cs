using System.Runtime.InteropServices;
using System.Text;

namespace Sidebar;

/// <summary>Win32 functions used by the app. Kept in one place so the rest of the code stays readable.</summary>
internal static class Native
{
    // Audio threads: the multimedia class scheduler (MMCSS) runs a "Pro Audio" thread at real-time priority, so a game
    // that keeps the CPU busy (loading screens, frame generation) cannot hold it up. JUCE's WASAPI devices, which Virtual
    // Surround Host Direct uses, do the same for their audio threads.
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll")] public static extern bool AvSetMmThreadPriority(IntPtr handle, int priority);
    [DllImport("avrt.dll")] public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
    public const int AVRT_PRIORITY_NORMAL = 0;

    /// <summary>Registers the calling thread as a "Pro Audio" thread, exactly as JUCE's WASAPI devices (Virtual Surround
    /// Host Direct) do; IntPtr.Zero if Windows refused.</summary>
    public static IntPtr ProAudioThread()
    {
        uint index = 0;
        var handle = AvSetMmThreadCharacteristics("Pro Audio", ref index);
        if (handle != IntPtr.Zero) AvSetMmThreadPriority(handle, AVRT_PRIORITY_NORMAL);
        return handle;
    }

    // Hotkeys
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008, MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // Windows and focus
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    public static uint PidOf(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(ContentWindow(hWnd), out var pid);
        return pid;
    }

    /// <summary>
    /// Apps from the Microsoft Store (UWP), a few games among them, are shown in a frame that belongs to
    /// ApplicationFrameHost.exe; the app's own window, of its own process, is the CoreWindow inside. Every other window
    /// is returned as it is.
    /// </summary>
    private static IntPtr ContentWindow(IntPtr hWnd)
    {
        if (!IsAppFrame(hWnd)) return hWnd;
        var core = FindWindowExW(hWnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
        return core == IntPtr.Zero ? hWnd : core; // empty while the app starts
    }
    public static bool IsAppFrame(IntPtr hWnd)
    {
        var name = new StringBuilder(64);
        return GetClassNameW(hWnd, name, name.Capacity) > 0 && name.ToString() == "ApplicationFrameWindow";
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? title);
    /// <summary>
    /// The game is really on screen: one of its windows is in front and not minimized. (A minimized window can still be
    /// the one "in front" for Windows, with the desktop to be seen.)
    /// </summary>
    public static bool InFront(uint gamePid)
    {
        var front = GetForegroundWindow();
        return gamePid != 0 && front != IntPtr.Zero && PidOf(front) == gamePid && !IsIconic(front);
    }
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int max);
    public static string ClassOf(IntPtr hWnd)
    {
        var name = new StringBuilder(256);
        return GetClassNameW(hWnd, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    /// <summary>
    /// A part of Windows itself (Start, Search, Widgets, the taskbar). These never get the focus back: closed ones stay in
    /// front unseen and take the next keys, as if the Windows key had been pressed.
    /// </summary>
    public static bool IsShellSurface(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        if (ClassOf(hWnd) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow") return true;
        return System.IO.Path.GetFileNameWithoutExtension(GetProcessPath(PidOf(hWnd)) ?? "").ToLowerInvariant()
            is "searchhost" or "searchapp" or "startmenuexperiencehost" or "shellexperiencehost" or "shellhost" or "widgets" or "widgetboard";
    }
    /// <summary>
    /// Windows itself is in front, not a program: also the desktop, and the task view with all its windows. Of Explorer only
    /// its folders are a program. The task view closes as soon as anyone takes the keyboard focus from it.
    /// </summary>
    public static bool IsWindowsOwn(IntPtr hWnd) => IsShellSurface(hWnd) || ClassOf(hWnd) is "Progman" or "WorkerW"
        || ClassOf(hWnd) is not ("CabinetWClass" or "ExploreWClass")
        && string.Equals(System.IO.Path.GetFileName(GetProcessPath(PidOf(hWnd)) ?? ""), "explorer.exe", StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// The task view, also of Alt+Tab: of ShellHost in Xbox mode, of Explorer on the desktop. In Xbox mode it has had other
    /// names, too: there it is every window of Explorer that is not the desktop, the taskbar or what lies behind the programs.
    /// </summary>
    public static bool IsTaskView(IntPtr hWnd, bool xboxMode) => hWnd != IntPtr.Zero && ClassOf(hWnd) switch
    {
        "ShellUXFrameWindowClass" or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" => true,
        "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "GamingFallbackWindow" or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow" => false,
        _ => xboxMode && !IsShellSurface(hWnd) && IsWindowsOwn(hWnd),
    };
    [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int dwProcessId);

    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TOOLWINDOW = 0x00000080, WS_EX_APPWINDOW = 0x00040000, WS_EX_TRANSPARENT = 0x00000020, WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_NOZORDER = 0x0004, SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002;

    // Leaves a window out of screen capture (Windows 10 2004 and later): it stays visible on the screen itself.
    public const uint WDA_NONE = 0x0, WDA_EXCLUDEFROMCAPTURE = 0x11;
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    /// <summary>Waits for the next frame of Windows' compositor (the monitor's refresh).</summary>
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    // Monitors and DPI
    public const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    /// <summary>
    /// The monitor of a window. A window that has just closed has none (a game between two windows, a short Windows
    /// message): then the monitor of the window in front, else the primary one. Never "no monitor".
    /// </summary>
    public static IntPtr MonitorOf(IntPtr window)
    {
        foreach (var hwnd in new[] { window, GetForegroundWindow() })
            if (hwnd != IntPtr.Zero && MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) is var monitor && monitor != IntPtr.Zero)
                return monitor;
        return MonitorFromWindow(IntPtr.Zero, 1 /* MONITOR_DEFAULTTOPRIMARY */);
    }

    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    // Processes
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);

    public static string? GetProcessPath(uint pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageName(handle, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    // Foreground change events
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003, WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;

    public delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod, WinEventDelegate proc, uint idProcess, uint idThread, uint flags);

    [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] public static extern void NotifyWinEvent(uint eventType, IntPtr hwnd, int idObject, int idChild);

    // XInput (the Xbox button is not needed: it cannot be part of the panel's shortcut).
    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    public static extern uint XInputGetState(uint userIndex, out XINPUT_STATE state);

    // XInputGetState leaves the Xbox button out; ordinal 100 has it (as Handheld Companion reads it).
    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE_EX { public XINPUT_STATE State; public uint Reserved; }
    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint XInputGetStateEx(uint userIndex, out XINPUT_STATE_EX state);
    private static bool _noStateEx;

    /// <summary>The controller's state with the Xbox button (0x0400).</summary>
    public static uint XInputGetStateWithGuide(uint userIndex, out XINPUT_STATE state)
    {
        if (!_noStateEx)
        {
            try
            {
                var result = XInputGetStateEx(userIndex, out var ex);
                state = ex.State;
                return result;
            }
            catch (EntryPointNotFoundException) { _noStateEx = true; }
        }
        return XInputGetState(userIndex, out state);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_VIBRATION
    {
        public ushort wLeftMotorSpeed, wRightMotorSpeed;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
    public static extern uint XInputSetState(uint userIndex, ref XINPUT_VIBRATION vibration);
}
