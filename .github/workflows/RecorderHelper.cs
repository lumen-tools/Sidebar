// For the check of the recorder only. "close <window>": puts that window in front of the task view, as a program could.
// "ghost": shows a window named as the task view for three seconds without giving it the focus.
using System; using System.Runtime.InteropServices; using System.Threading;
static class Helper {
  delegate IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l); static Proc proc = DefWindowProc;
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct WNDCLASS { public uint style; public Proc proc; public int a, b; public IntPtr inst, icon, cursor, brush; public string menu, name; }
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WNDCLASS c);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(uint ex, string c, string t, uint s, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr d);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c); [DllImport("user32.dll")] static extern bool PeekMessage(byte[] m, IntPtr h, uint a, uint b, uint r);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow(); [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr p); [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool c); [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
  static void Main(string[] a) {
    var m = new byte[64]; PeekMessage(m, IntPtr.Zero, 0, 0, 0);
    if (a[0] == "close") { var own = GetCurrentThreadId(); var its = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero); AttachThreadInput(own, its, true); SetForegroundWindow(new IntPtr(long.Parse(a[1]))); AttachThreadInput(own, its, false); return; }
    var c = new WNDCLASS { proc = proc, name = "MultitaskingViewFrame" }; RegisterClassW(ref c);
    var h = CreateWindowExW(0x08000000, "MultitaskingViewFrame", "ghost", 0x80000000, 0, 0, 800, 600, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); ShowWindow(h, 4);
    for (var i = 0; i < 150; i++) { while (PeekMessage(m, IntPtr.Zero, 0, 0, 1)) { } Thread.Sleep(20); }
  } }