using System.Diagnostics; using System.Runtime.InteropServices; using System.Windows.Forms; using System.Drawing;
static class U {
 public delegate IntPtr Hook(int c,IntPtr w,IntPtr l);
 [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookExW(int id,Hook p,IntPtr m,uint t);
 [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h,int c,IntPtr w,IntPtr l);
 [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
 [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandleW(string n);
 [StructLayout(LayoutKind.Sequential)] public struct RID{public ushort page,usage;public uint flags;public IntPtr hwnd;}
 [DllImport("user32.dll")] public static extern bool RegisterRawInputDevices(RID[] r,int n,int size);
 [DllImport("user32.dll")] public static extern uint GetRawInputData(IntPtr h,uint cmd,byte[] d,ref uint size,int head);
 [DllImport("user32.dll")] public static extern void mouse_event(uint f,int x,int y,uint d,IntPtr e);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);
 [DllImport("user32.dll")] public static extern bool ClipCursor(ref Rectangle r); [DllImport("user32.dll")] public static extern bool ClipCursor(IntPtr r);
}
class Game:Form{ public static string F=Path.Combine(Path.GetTempPath(),"game.txt"); int raw,rawBtn,move,down,deact;
 public Game(){Text="game";FormBorderStyle=FormBorderStyle.None;WindowState=FormWindowState.Maximized;BackColor=Color.Navy;TopMost=true;}
 protected override void OnShown(EventArgs e){base.OnShown(e);Activate();U.RegisterRawInputDevices(new[]{new U.RID{page=1,usage=2,hwnd=Handle}},1,Marshal.SizeOf<U.RID>());
  var t=new System.Windows.Forms.Timer{Interval=50};t.Tick+=(_,_)=>{try{File.WriteAllText(F,$"{raw} {rawBtn} {move} {down} {deact}");}catch{}};t.Start();}
 protected override void WndProc(ref Message m){ if(m.Msg==0xFF){raw++;uint s=0;int head=8+2*IntPtr.Size;U.GetRawInputData(m.LParam,0x10000003,null,ref s,head);var b=new byte[s];U.GetRawInputData(m.LParam,0x10000003,b,ref s,head);if(BitConverter.ToUInt16(b,head+4)!=0)rawBtn++;}
  if(m.Msg==0x200)move++; if(m.Msg==0x201)down++; if(m.Msg==0x1C&&m.WParam==IntPtr.Zero)deact++; base.WndProc(ref m);} }
class Panel:Form{ public int clicks; public Panel(){Text="panel";FormBorderStyle=FormBorderStyle.None;StartPosition=FormStartPosition.Manual;Bounds=new Rectangle(0,0,300,500);TopMost=true;BackColor=Color.Green;MouseDown+=(_,_)=>clicks++;}
 protected override bool ShowWithoutActivation=>true; protected override CreateParams CreateParams{get{var c=base.CreateParams;c.ExStyle|=0x08000000|8|0x80;return c;}}
 protected override void WndProc(ref Message m){if(m.Msg==0x21){m.Result=(IntPtr)3;return;}base.WndProc(ref m);} }
static class P{ static bool block; static int hooked; static U.Hook proc=(c,w,l)=>{ if(c==0){hooked++; if(block) return (IntPtr)1;} return U.CallNextHookEx(IntPtr.Zero,c,w,l);};
 static int[] G()=>File.ReadAllText(Game.F).Split(' ').Select(int.Parse).ToArray();
 [STAThread] static int Main(string[] a){ if(a.Length>0){Application.Run(new Game());return 0;}
  try{File.Delete(Game.F);}catch{} var g=Process.Start(Environment.ProcessPath,"game"); Thread.Sleep(3000); var p=new Panel();
  bool Front(){U.GetWindowThreadProcessId(U.GetForegroundWindow(),out var x);return x==g.Id;}
  p.Shown+=(_,_)=>new Thread(()=>{ try{
   Thread.Sleep(800);Console.WriteLine($"T panel shown, game still in front {Front()}"); void Move(){for(var i=0;i<20;i++){U.mouse_event(1,3,2,0,0);Thread.Sleep(10);}} void Click(){U.mouse_event(2,0,0,0,0);Thread.Sleep(40);U.mouse_event(4,0,0,0,0);Thread.Sleep(40);}
   void Run(string n,int x,int y,bool hook,bool b){ U.SetCursorPos(x,y);Thread.Sleep(200);block=b;IntPtr h=IntPtr.Zero;hooked=0;var c0=p.clicks;var s=G();if(hook)p.Invoke(()=>h=U.SetWindowsHookExW(14,proc,U.GetModuleHandleW(null),0));
    Move();Click();Click();Thread.Sleep(300);var e=G();if(hook)p.Invoke(()=>U.UnhookWindowsHookEx(h));
    Console.WriteLine($"T {n}: raw events +{e[0]-s[0]}, raw clicks +{e[1]-s[1]}, normal moves +{e[2]-s[2]}, normal clicks +{e[3]-s[3]}, deactivated {e[4]}, panel clicks +{p.clicks-c0}, hook saw {hooked}, game in front {Front()}"); }
   Run("over the game, nothing blocked",600,300,false,false); Run("over the panel, nothing blocked",100,100,false,false); Run("over the panel, blocked by hook",100,100,true,true); Run("over the game, blocked by hook",600,300,true,true);
  }catch(Exception e){Console.WriteLine("T ERR "+e);} g.Kill();p.Invoke(p.Close);}){IsBackground=true}.Start(); Application.Run(p); return 0;} }
