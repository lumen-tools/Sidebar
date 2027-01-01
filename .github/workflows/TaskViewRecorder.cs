// Task View Recorder: writes down what happens around the Windows task view, to find out why it sometimes closes by itself.
// It only watches. It records which window comes to the front, which programs start and end, and of the keyboard only
// Windows, Tab, Alt and Esc; of a controller the buttons, while the task view is open. Nothing leaves the computer. Built with the compiler that is part of Windows (C# 5).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class TaskViewRecorder
{
    const string Name = "Task View Recorder";
    const long MaxBytes = 16 * 1024 * 1024; // then the file before it is replaced: never more than twice this
    const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskViewRecorder";
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Task View Recorder");
    static readonly string Installed = Path.Combine(Folder, "TaskViewRecorder.exe");
    static readonly string LogFile = Path.Combine(Folder, "task-view-log.txt"), OldFile = Path.Combine(Folder, "task-view-log-before.txt");
    static readonly object Gate = new object();
    static WinEventProc onFront; static HookProc onKey; // kept, or they would be collected
    static IntPtr keyHook;
    static ToolStripMenuItem state;

    static IntPtr front; static bool view; static long viewSince, lastKey; static string lastKeyText = "none"; static int opened, suspicious;
   
    static readonly HashSet<int> down = new HashSet<int>();

    [STAThread]
    static void Main(string[] args)
    {
        if (Array.IndexOf(args, "--uninstall") >= 0) { Remove(Array.IndexOf(args, "--quiet") >= 0); return; }
        if (!string.Equals(Application.ExecutablePath, Installed, StringComparison.OrdinalIgnoreCase)) { if (Elevated(args, "")) Install(); return; }
        bool first;
        using (var one = new Mutex(true, @"Local\TaskViewRecorder", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            pretendXbox = Array.IndexOf(args, "--pretend-xbox") >= 0;
            Write("START version 5, Windows " + Environment.OSVersion.Version);
            var menu = new ContextMenuStrip();
            state = new ToolStripMenuItem("Running") { Enabled = false };
            menu.Items.Add(state);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open folder", null, delegate { Process.Start("explorer.exe", "\"" + Folder.TrimEnd('\\') + "\""); });
            menu.Items.Add("Exit", null, delegate { Application.Exit(); });
            using (var tray = new NotifyIcon { Icon = MakeIcon(), Text = Name, ContextMenuStrip = menu, Visible = true })
            {
                onFront = OnFront;
                var hook = SetWinEventHook(3, 3, IntPtr.Zero, onFront, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND
                // The keyboard is watched on a thread of its own, so that nothing here can ever hold a key up.
                new Thread(WatchKeys) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
                new Thread(WatchPrograms) { IsBackground = true }.Start();
                try { listener = new Listener(); } catch (Exception ex) { Write("controllers: " + ex.Message); }
                Front(GetForegroundWindow(), 0);
                // Besides the events: a change that Windows does not tell of.
                var look = new System.Windows.Forms.Timer { Interval = 100 };
                look.Tick += delegate { var now = GetForegroundWindow(); if (now != front) Front(now, 0); LookBehind(); };
                look.Start();
                Application.Run();
                if (hook != IntPtr.Zero) UnhookWinEvent(hook);
                if (keyHook != IntPtr.Zero) UnhookWindowsHookEx(keyHook);
                tray.Visible = false;
            }
            Write("END");
        }
    }

    // ---------- installed for this user only, removed in Windows' settings ----------

    static void Install()
    {
        try
        {
            EndRunning();
            Directory.CreateDirectory(Folder);
            File.Copy(Application.ExecutablePath, Installed, true);
            using (var k = Registry.CurrentUser.CreateSubKey(Uninstall))
            {
                k.SetValue("DisplayName", Name);
                k.SetValue("DisplayVersion", "1.0");
                k.SetValue("Publisher", "Sidebar");
                k.SetValue("DisplayIcon", Installed);
                k.SetValue("InstallLocation", Folder);
                k.SetValue("UninstallString", "\"" + Installed + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + Installed + "\" --uninstall --quiet");
                k.SetValue("NoModify", 1); k.SetValue("NoRepair", 1); k.SetValue("EstimatedSize", 40);
            }
            // A task, not the Run key: Windows leaves that one out while it starts into Xbox mode.
            var xml = Path.Combine(Path.GetTempPath(), "task-view-recorder.xml");
            File.WriteAllText(xml, TaskXml(), Encoding.Unicode);
            var failed = Schtasks("/create /f /tn \"" + Name + "\" /xml \"" + xml + "\"");
            File.Delete(xml);
            if (failed != 0) throw new Exception("the autostart could not be set (" + failed + ")");
            Schtasks("/run /tn \"" + Name + "\"");
        }
        catch (Exception ex) { MessageBox.Show("Could not be installed: " + ex.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    /// <summary>Setting and removing the autostart needs an administrator: asked once, the recorder itself runs without.</summary>
    static bool Elevated(string[] args, string more)
    {
        if (new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) return true;
        try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, (string.Join(" ", args) + more).Trim()) { Verb = "runas", UseShellExecute = true }); } catch { }
        return false;
    }

    static int Schtasks(string what)
    {
        using (var p = Process.Start(new ProcessStartInfo("schtasks.exe", what) { UseShellExecute = false, CreateNoWindow = true })) { p.WaitForExit(); return p.ExitCode; }
    }

    static string TaskXml()
    {
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
            + "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId></LogonTrigger></Triggers>"
            + "<Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>"
            + "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
            + "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>5</Priority></Settings>"
            + "<Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(Installed) + "</Command></Exec></Actions></Task>";
    }

    static void Remove(bool quiet)
    {
        if (!quiet && MessageBox.Show("Remove " + Name + " and everything it has recorded?", Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        if (!Elevated(new[] { "--uninstall", "--quiet" }, "")) return;
        EndRunning();
        Schtasks("/delete /f /tn \"" + Name + "\"");
        Registry.CurrentUser.DeleteSubKeyTree(Uninstall, false);
        foreach (var f in new[] { LogFile, OldFile }) try { File.Delete(f); } catch { }
        // The program itself can only go once it has ended.
        Process.Start(new ProcessStartInfo("cmd.exe", "/d /c ping -n 3 127.0.0.1 >nul & del /q \"" + Installed + "\" & rmdir \"" + Folder + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
    }

    static void EndRunning()
    {
        foreach (var p in Process.GetProcessesByName("TaskViewRecorder"))
            using (p)
                try { if (p.Id != Process.GetCurrentProcess().Id && string.Equals(p.MainModule.FileName, Installed, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); } } catch { }
    }

    // ---------- the window in front ----------

    static void OnFront(IntPtr hook, uint what, IntPtr window, int obj, int child, uint thread, uint time)
    {
        var now = GetForegroundWindow();
        if (now == window) { Front(window, time); return; }
        // Told of, but another window is in front by now, or still: written down, and not taken for the one in front.
        if (window != front && ClassOf(window) != "ForegroundStaging") Write((IsView(window) ? "VIEW TOLD OF, but not in front: " : "PASSED BY   ") + Describe(window) + ", in front is " + Describe(now));
        Front(now, 0);
    }

    static void Front(IntPtr window, uint time)
    {
        if (window == front) return;
        if (ClassOf(window) == "ForegroundStaging") return; // Explorer's own, for some milliseconds while the view opens
        front = window;
        var now = Environment.TickCount;
        var name = Describe(window);
        var isView = IsView(window);
        var late = time == 0 ? "" : " (event " + unchecked(now - (int)time) + " ms ago)";
        if (isView && !view)
        {
            view = true; viewSince = Stopwatch.GetTimestamp(); viewTick = Environment.TickCount; opened++;
            lock (held) held.Clear();
            Write("VIEW OPEN   " + (InXboxMode() ? "Xbox mode, " : "desktop, ") + name + late + ", last key: " + Ago(lastKey, lastKeyText));
        }
        else if (!isView && view && window == IntPtr.Zero) { Write("FRONT       nobody, under the view"); front = IntPtr.Zero; }
        else if (!isView && view)
        {
            view = false;
            var open = Ms(viewSince);
            var keySince = lastKey > viewSince;
            var back = lastBack > viewSince; // A or B since it opened: they close it, often more than a second later
            var input = SinceInput();
            var touched = input >= 0 && unchecked(Environment.TickCount - viewTick) - input > 150; // any other input since it opened
            var odd = !keySince && !back && !touched;
            if (odd) suspicious++;
            Write("VIEW CLOSED " + (odd ? "BY ITSELF? " : "") + "after " + open + " ms, now " + name + late
                + ", key since it opened: " + (keySince ? Ago(lastKey, lastKeyText) : "none")
                + ", controller since it opened: " + (lastPad > viewSince ? Ago(lastPad, lastPadText) + (back ? ", last A or B " + Ms(lastBack) + " ms ago" : "") : "none")
                + ", last touch, mouse or key: " + input + " ms ago");
        }
        else Write("FRONT       " + name + late);
        ShowState();
    }

    static bool IsView(IntPtr window)
    {
        var c = ClassOf(window);
        return c == "ShellUXFrameWindowClass" || c == "XamlExplorerHostIslandWindow" || c == "MultitaskingViewFrame";
    }

    // ---------- Xbox mode: the view is to be seen, but another window has the focus, and the controller steers the game ----------
    // On the desktop that is normal and not written down.

    static bool pretendXbox; // for the check of this program
    static bool InXboxMode() { if (pretendXbox) return true; try { return IsGamingFullScreenExperienceActive() != 0; } catch { return false; } }

    static long behindSince; static bool behindTold; static int behind;

    static void LookBehind()
    {
        var shown = view || !InXboxMode() ? IntPtr.Zero : ShownView();
        if (shown == IntPtr.Zero)
        {
            if (behindTold) Write("VIEW VISIBLE BEHIND: over after " + Ms(behindSince) + " ms, now in front: " + Describe(front));
            behindSince = 0; behindTold = false; return;
        }
        if (behindSince == 0) { behindSince = Stopwatch.GetTimestamp(); return; }
        if (behindTold || Ms(behindSince) < 500) return; // it is only just opening or closing
        behindTold = true; behind++;
        var info = new GUITHREADINFO(); info.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
        var keys = GetGUIThreadInfo(0, ref info) ? Describe(info.hwndFocus) : "?";
        Write("VIEW VISIBLE BEHIND: " + Describe(shown) + " can be seen for " + Ms(behindSince) + " ms, but in front is " + Describe(front) + ", the keyboard goes to " + keys + ", last key: " + Ago(lastKey, lastKeyText));
        ShowState();
    }

    static IntPtr ShownView()
    {
        foreach (var c in new[] { "ShellUXFrameWindowClass", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame" })
            for (var h = FindWindowEx(IntPtr.Zero, IntPtr.Zero, c, null); h != IntPtr.Zero; h = FindWindowEx(IntPtr.Zero, h, c, null))
            {
                int cloaked; RECT r;
                if (IsWindowVisible(h) && DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked == 0 && GetWindowRect(h, out r) && r.right - r.left > 300 && r.bottom - r.top > 200) return h;
            }
        return IntPtr.Zero;
    }

    static void ShowState() { try { state.Text = "Opened " + opened + ", closed by itself: " + suspicious + ", game in front of it: " + behind; } catch { } }

    static string Describe(IntPtr window)
    {
        if (window == IntPtr.Zero) return "nobody";
        uint pid; GetWindowThreadProcessId(window, out pid);
        string program = "?";
        try { using (var p = Process.GetProcessById((int)pid)) program = p.ProcessName; } catch { }
        return program + " [" + ClassOf(window) + ", " + pid + "]";
    }

    static string ClassOf(IntPtr window) { var s = new StringBuilder(128); GetClassName(window, s, 128); return s.ToString(); }

    static long SinceInput()
    {
        var info = new LASTINPUTINFO { cbSize = 8 };
        return GetLastInputInfo(ref info) ? (long)unchecked((uint)Environment.TickCount - info.dwTime) : -1L;
    }

    // ---------- Windows, Tab, Alt and Esc ----------

    static void WatchKeys()
    {
        onKey = OnKey;
        keyHook = SetWindowsHookEx(13, onKey, GetModuleHandle(null), 0); // WH_KEYBOARD_LL
        Write(keyHook == IntPtr.Zero ? "the keys cannot be watched" : "watching");
        MSG m; while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
    }

    static IntPtr OnKey(int code, IntPtr what, IntPtr data)
    {
        if (code >= 0)
        {
            var vk = Marshal.ReadInt32(data);
            string key = vk == 0x5B || vk == 0x5C ? "Win" : vk == 0x09 ? "Tab" : vk == 0x12 || vk == 0xA4 || vk == 0xA5 ? "Alt" : vk == 0x1B ? "Esc" : null;
            if (vk >= 0xC3 && vk <= 0xDA) // a controller's button, as Windows gives it to its own surfaces
            {
                var gone = (Marshal.ReadInt32(data, 8) & 0x80) != 0;
                if (gone ? down.Remove(vk) : down.Add(vk)) Pad((vk == 0xC3 ? "A" : vk == 0xC4 ? "B" : "key " + vk.ToString("X2")) + (gone ? " up" : " down") + " (Windows)", vk <= 0xC4);
            }
            if (key != null)
            {
                var flags = Marshal.ReadInt32(data, 8);
                var up = (flags & 0x80) != 0;
                var again = !up && down.Contains(vk);
                if (up) down.Remove(vk); else down.Add(vk);
                if (!again)
                {
                    var text = key + (up ? " up" : " down") + ((flags & 0x10) != 0 ? ", sent by a program" : ", from a keyboard");
                    // Tab alone and its release say nothing about the view; a press is what can open or close it.
                    if (!up) { lastKeyText = text; lastKey = Stopwatch.GetTimestamp(); }
                    ThreadPool.QueueUserWorkItem(delegate { Write("KEY         " + text); });
                }
            }
        }
        return CallNextHookEx(keyHook, code, what, data);
    }

    // ---------- the buttons of a controller, while the view is open ----------

    static long lastPad, lastBack; static int viewTick; static string lastPadText = "none"; static Listener listener;
    static readonly Dictionary<IntPtr, HashSet<ushort>> held = new Dictionary<IntPtr, HashSet<ushort>>();
    static readonly Dictionary<IntPtr, IntPtr> described = new Dictionary<IntPtr, IntPtr>();

    static void Pad(string text, bool back)
    {
        lastPadText = text; lastPad = Stopwatch.GetTimestamp(); if (back) lastBack = lastPad;
        if (view) ThreadPool.QueueUserWorkItem(delegate { Write("CONTROLLER  " + text); });
    }

    /// <summary>Hears every controller Windows shows to this program, without having the focus. It only listens.</summary>
    sealed class Listener : NativeWindow
    {
        public Listener()
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
            var size = Marshal.SizeOf(typeof(RAWINPUTDEVICE));
            var ok = RegisterRawInputDevices(new[] { new RAWINPUTDEVICE { page = 1, usage = 5, flags = 0x100, window = Handle }, new RAWINPUTDEVICE { page = 1, usage = 4, flags = 0x100, window = Handle } }, 2, (uint)size);
            if (!ok) Write("the controllers cannot be heard");
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0xFF && view) try { Heard(m.LParam); } catch { }
            base.WndProc(ref m);
        }
    }

    static void Heard(IntPtr input)
    {
        var head = 8 + 2 * IntPtr.Size; uint size = 0;
        GetRawInputData(input, 0x10000003, null, ref size, (uint)head);
        if (size == 0 || size > 4096) return;
        var raw = new byte[size];
        if (GetRawInputData(input, 0x10000003, raw, ref size, (uint)head) != size || BitConverter.ToInt32(raw, 0) != 2) return;
        var device = IntPtr.Size == 8 ? new IntPtr(BitConverter.ToInt64(raw, 8)) : new IntPtr(BitConverter.ToInt32(raw, 8));
        int length = BitConverter.ToInt32(raw, head), count = BitConverter.ToInt32(raw, head + 4);
        if (length <= 0 || count <= 0 || head + 8 + length * count > raw.Length) return;
        IntPtr about;
        if (!described.TryGetValue(device, out about))
        {
            uint n = 0; GetRawInputDeviceInfo(device, 0x20000005, IntPtr.Zero, ref n);
            if (n > 0) { about = Marshal.AllocHGlobal((int)n); GetRawInputDeviceInfo(device, 0x20000005, about, ref n); }
            described[device] = about;
        }
        if (about == IntPtr.Zero) return;
        var report = new byte[length]; Array.Copy(raw, head + 8 + length * (count - 1), report, 0, length);
        var list = new ushort[64]; uint pressed = 64;
        if (HidP_GetUsages(0, 9, 0, list, ref pressed, about, report, (uint)length) != 0x00110000) return;
        HashSet<ushort> before; var now = new HashSet<ushort>();
        for (var i = 0; i < pressed; i++) now.Add(list[i]);
        lock (held) { if (!held.TryGetValue(device, out before)) before = new HashSet<ushort>(); held[device] = now; }
        foreach (var b in now) if (!before.Contains(b)) Pad("button " + b + " down", b <= 2); // 1 and 2 are A and B
        foreach (var b in before) if (!now.Contains(b)) Pad("button " + b + " up", b <= 2);
    }

    // ---------- programs that start and end ----------

    static void WatchPrograms()
    {
        Dictionary<uint, string> before = null;
        while (true)
        {
            try
            {
                var now = Programs();
                if (before != null && now.Count > 0)
                {
                    foreach (var p in now) if (!before.ContainsKey(p.Key)) Write("STARTED     " + p.Value + " " + p.Key);
                    foreach (var p in before) if (!now.ContainsKey(p.Key)) Write("ENDED       " + p.Value + " " + p.Key);
                }
                if (now.Count > 0) before = now;
            }
            catch (Exception ex) { Write("programs: " + ex.Message); }
            Thread.Sleep(view ? 250 : 1000);
        }
    }

    static Dictionary<uint, string> Programs()
    {
        var all = new Dictionary<uint, string>();
        var snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == new IntPtr(-1)) return all;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32)) };
            for (var more = Process32First(snap, ref e); more; more = Process32Next(snap, ref e)) all[e.th32ProcessID] = e.szExeFile;
        }
        finally { CloseHandle(snap); }
        return all;
    }

    // ---------- the rest ----------

    static long Ms(long since) { return (Stopwatch.GetTimestamp() - since) * 1000 / Stopwatch.Frequency; }
    static string Ago(long since, string text) { return since == 0 ? "none" : text + ", " + Ms(since) + " ms ago"; }

    static void Write(string line)
    {
        line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line + Environment.NewLine;
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(LogFile);
                if (file.Exists && file.Length > MaxBytes) { File.Delete(OldFile); File.Move(LogFile, OldFile); }
                File.AppendAllText(LogFile, line);
            }
            catch { }
        }
    }

    static Icon MakeIcon()
    {
        using (var b = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var back = new SolidBrush(Color.FromArgb(40, 44, 52))) g.FillEllipse(back, 0, 0, 31, 31);
                using (var dot = new SolidBrush(Color.FromArgb(235, 70, 70))) g.FillEllipse(dot, 9, 9, 13, 13);
            }
            return Icon.FromHandle(b.GetHicon());
        }
    }

    delegate void WinEventProc(IntPtr hook, uint what, IntPtr window, int obj, int child, uint thread, uint time);
    delegate IntPtr HookProc(int code, IntPtr what, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT caret; }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string title);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out RECT r);
    [DllImport("api-ms-win-gaming-experience-l1-1-0.dll")] static extern int IsGamingFullScreenExperienceActive();
    [StructLayout(LayoutKind.Sequential)] struct RAWINPUTDEVICE { public ushort page, usage; public uint flags; public IntPtr window; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr input, uint what, [Out] byte[] data, ref uint size, uint header);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr device, uint what, IntPtr data, ref uint size);
    [DllImport("hid.dll")] static extern int HidP_GetUsages(int type, ushort page, ushort collection, [In, Out] ushort[] list, ref uint count, IntPtr about, byte[] report, uint length);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int what, out int value, int size);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr what, IntPtr data);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr window, uint min, uint max);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
