using System.Diagnostics; using System.IO; using System.Linq; using System.Runtime.InteropServices;
namespace Sidebar;
/// The panel over a game that keeps the focus: a touch or a click on the game closes it, a touch on the panel does not.
static class TouchTest {
 [StructLayout(LayoutKind.Sequential)] struct PI{public int type;public uint id,frame;public uint flags;public IntPtr src,hwnd;public int x,y,hx,hy,rx,ry,hrx,hry;public uint time,hist;public int data;public uint keys;public ulong perf;public int change;}
 [StructLayout(LayoutKind.Sequential)] struct TI{public PI p;public uint flags,mask;public int cl,ct,cr,cb,rl,rt,rr,rb;public uint orient,pressure;}
 [DllImport("user32.dll",SetLastError=true)] static extern bool InitializeTouchInjection(uint n,uint mode); [DllImport("user32.dll",SetLastError=true)] static extern bool InjectTouchInput(uint n,TI[] c);
 [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] static extern void mouse_event(uint f,int x,int y,uint d,IntPtr e); [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
 static void T(string n,bool ok,string x=""){Console.WriteLine($"T {(ok?"ok ":"BAD")} touch: {n} {x}");Console.Out.Flush();}
 static async Task Tap(int x,int y){ TI C(uint f)=>new(){p=new PI{type=2,id=0,flags=f,x=x,y=y},mask=7,cl=x-3,ct=y-3,cr=x+3,cb=y+3,orient=90,pressure=32000}; var a=InjectTouchInput(1,new[]{C(0x10006)}); var e=Marshal.GetLastWin32Error(); await Task.Delay(60); var b=InjectTouchInput(1,new[]{C(0x40000)}); if(!a||!b)Console.WriteLine($"T     inject {a} {b} error {e}"); }
 static async Task<long> Shut(PanelWindow p,int ms){var t=Stopwatch.StartNew();while(t.ElapsedMilliseconds<ms){if(!p.IsOpen)return t.ElapsedMilliseconds;await Task.Delay(10);}return -1;}
 public static async Task Run(){ Console.WriteLine($"T     touch injection {InitializeTouchInjection(1,3)} {Marshal.GetLastWin32Error()}, screen {GetSystemMetrics(0)}x{GetSystemMetrics(1)}");
  var p=new PanelWindow(); IntPtr game=0; var got=new List<string>(); var ready=new TaskCompletionSource(); p.MessageReceived+=m=>{var t=m.GetProperty("type").GetString()!;if(t=="ready")ready.TrySetResult();else lock(got)got.Add(m.GetRawText());}; p.GameWindow=()=>game; await p.InitializeAsync(); await Task.WhenAny(ready.Task,Task.Delay(30000)); await Task.Delay(1500);
  var g=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"bargame"){UseShellExecute=false})!; for(var i=0;i<80&&!Native.InFront((uint)g.Id);i++)await Task.Delay(100); game=Native.GetForegroundWindow(); if(!Native.InFront((uint)g.Id)){T("game in front",false);return;}
  int W=GetSystemMetrics(0),H=GetSystemMetrics(1);
  async Task Out(){ if(p.IsOpen)p.Close(true); await Task.Delay(700); for(var i=0;i<8&&!Native.InFront((uint)g.Id);i++){FseTest.Keys(0x12);SetForegroundWindow(game);await Task.Delay(200);} p.Open(game); await Task.Delay(1800); lock(got)got.Clear(); }
  for(var r=0;r<3;r++)foreach(var (x,y) in new[]{(100,H/2),(W/4,H/3),(W/3,80)}){ await Out(); var o=p.IsOpen; await Tap(x,y); var c=await Shut(p,2500); T($"a touch on the game at {x},{y} closes it",o&&c>=0,$"after {c} ms, page got {got.Count}"); }
  for(var r=0;r<2;r++){ await Out(); await Tap(W-120,H-40); await Task.Delay(1500); T("a touch on the panel leaves it open",p.IsOpen); await Tap(100,H/2); var c=await Shut(p,2500); T("then one on the game closes it",c>=0,$"after {c} ms"); }
  { await Out(); mouse_event(0x8001,100*65535/W,H/2*65535/H,0,0); await Task.Delay(100); mouse_event(2,0,0,0,0); await Task.Delay(50); mouse_event(4,0,0,0,0); var c=await Shut(p,2500); T("pointer put beside it (pen, remote), click closes it",c>=0,$"after {c} ms"); }
  { await Out(); mouse_event(0x8001,(W-120)*65535/W,(H-40)*65535/H,0,0); await Task.Delay(100); mouse_event(2,0,0,0,0); await Task.Delay(50); mouse_event(4,0,0,0,0); await Task.Delay(1200); T("pointer put onto it, click leaves it open",p.IsOpen); }
  { await Out(); for(var k=0;k<40;k++){mouse_event(1,-40,0,0,0);await Task.Delay(8);} mouse_event(2,0,0,0,0); await Task.Delay(50); mouse_event(4,0,0,0,0); var c=await Shut(p,2500); T("mouse moved beside it, click closes it",c>=0,$"after {c} ms"); }
  { await Out(); mouse_event(1,5,5,0,0); await Task.Delay(100); mouse_event(2,0,0,0,0); await Task.Delay(50); mouse_event(4,0,0,0,0); await Task.Delay(1200); T("mouse on it, click leaves it open",p.IsOpen); }
  if(p.IsOpen)p.Close(true); try{g.Kill();}catch{} }
}
