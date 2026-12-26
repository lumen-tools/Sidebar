using System.Diagnostics; using System.Runtime.InteropServices; using System.Windows.Forms; using System.Drawing; using Sidebar;
namespace Sidebar { static class Log { public static void Info(string s)=>Console.WriteLine("T LOG "+s); public static void Error(string s,Exception? e=null)=>Console.WriteLine("T ERR "+s+e); public static void Once(string k,string s)=>Info(s);} }
static class U {
 [StructLayout(LayoutKind.Sequential)] public struct RID{public ushort page,usage;public uint flags;public IntPtr hwnd;}
 [DllImport("user32.dll")] public static extern bool RegisterRawInputDevices(RID[] r,int n,int size);
 [DllImport("user32.dll")] public static extern uint GetRawInputData(IntPtr h,uint cmd,byte[]? d,ref uint size,int head);
 [DllImport("user32.dll")] public static extern void mouse_event(uint f,int x,int y,uint d,IntPtr e); [DllImport("user32.dll")] public static extern void keybd_event(byte v,byte s,uint f,IntPtr e);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y); [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int k);
}
class Game:Form{ public static string F=Path.Combine(Path.GetTempPath(),"game.txt"); int raw,rawKey,move,down,key,deact,lost,poll,held;
 public Game(){Text="game";FormBorderStyle=FormBorderStyle.None;WindowState=FormWindowState.Maximized;BackColor=Color.Navy;TopMost=true;}
 protected override void OnShown(EventArgs e){base.OnShown(e);Activate();U.RegisterRawInputDevices(new[]{new U.RID{page=1,usage=2,hwnd=Handle},new U.RID{page=1,usage=6,hwnd=Handle}},2,Marshal.SizeOf<U.RID>());
  var last=Cursor.Position; var t=new System.Windows.Forms.Timer{Interval=15};t.Tick+=(_,_)=>{ if(Cursor.Position!=last){poll++;last=Cursor.Position;} if((U.GetAsyncKeyState(1)&0x8000)!=0)held++; try{File.WriteAllText(F,$"{raw} {rawKey} {move} {down} {key} {deact} {lost} {poll} {held}");}catch{}};t.Start();}
 protected override void WndProc(ref Message m){ if(m.Msg==0xFF){uint s=0;int head=8+2*IntPtr.Size;U.GetRawInputData(m.LParam,0x10000003,null,ref s,head);var b=new byte[s];U.GetRawInputData(m.LParam,0x10000003,b,ref s,head);if(BitConverter.ToInt32(b,0)==0)raw++;else rawKey++;}
  if(m.Msg==0x200)move++; if(m.Msg==0x201)down++; if(m.Msg==0x100)key++; if(m.Msg==0x1C&&m.WParam==IntPtr.Zero)deact++; if(m.Msg==8)lost++; base.WndProc(ref m);} }
static class P{ static string[] N={"raw mouse","raw keys","moves","clicks","keys","deactivated","focus lost","pointer moved","button seen"};
 static int[] G()=>File.ReadAllText(Game.F).Split(' ').Select(int.Parse).ToArray();
 [STAThread] static int Main(string[] a){ if(a.Length>0){Application.Run(new Game());return 0;}
  try{File.Delete(Game.F);}catch{} var g=Process.Start(Environment.ProcessPath!,"game")!; Thread.Sleep(3000);
  int mv=0,clicks=0,wheel=0,keys=0,lost=0,closed=0,sx=0;
  void Do(){U.SetCursorPos(500,300);} void Input(){for(var i=0;i<20;i++){U.mouse_event(1,3,2,0,0);Thread.Sleep(10);}for(var i=0;i<2;i++){U.mouse_event(2,0,0,0,0);Thread.Sleep(50);U.mouse_event(4,0,0,0,0);Thread.Sleep(50);}U.mouse_event(0x800,0,0,120,0);foreach(var k in new byte[]{87,38,13}){U.keybd_event(k,0,0,0);Thread.Sleep(50);U.keybd_event(k,0,2,0);Thread.Sleep(50);}Thread.Sleep(200);}
  void Report(string n){Do();Thread.Sleep(100);var s=G();mv=clicks=wheel=keys=sx=0;Input();var e=G();Console.WriteLine($"T {n}: GAME got "+string.Join(", ",N.Select((x,i)=>$"{x} {e[i]-s[i]}"))+$" | PANEL got moves {mv} (x {sx}), clicks {clicks}, wheel {wheel}, keys {keys} | game in front {Native.PidOf(Native.GetForegroundWindow())==g.Id}");}
  var sc=new PanelShortcut(KeyChord.Default); sc.Pressed+=()=>closed++; Thread.Sleep(300);
  Report("without");
  var gu=new InputGuard(g.MainWindowHandle,k=>sc.Keys.Contains(k)); gu.Moved+=(x,y)=>{mv++;sx+=x;}; gu.Button+=(b,d)=>{if(d)clicks++;}; gu.Wheel+=w=>wheel+=w; gu.Key+=k=>{if(k.Down)keys++;}; gu.Lost+=()=>lost++;
  Thread.Sleep(500); Report("panel open"); Report("panel open, again");
  U.keybd_event(45,0,1,0);U.keybd_event(45,0,3,0);Thread.Sleep(300);Console.WriteLine($"T Insert still closes: {closed==1}");
  gu.Dispose();Thread.Sleep(500);Report("panel closed again"); Console.WriteLine($"T lost {lost}");
  gu=new InputGuard(g.MainWindowHandle,k=>false);gu.Lost+=()=>lost++;Thread.Sleep(400);g.Kill();Thread.Sleep(600);Console.WriteLine($"T game ended: told {lost}"); gu.Dispose(); sc.Dispose(); return 0;} }
