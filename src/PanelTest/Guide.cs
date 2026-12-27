using System.Linq; using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// What a program sees from outside when the Xbox button is pressed: once, twice, held. No reading of the controller.
static class GuideTest {
 static void I(string s)=>Console.WriteLine("T     "+s);
 delegate bool EP(IntPtr h,IntPtr l); [DllImport("user32.dll")] static extern bool EnumWindows(EP p,IntPtr l); [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h); [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int a,out int v,int s); [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h,System.Text.StringBuilder s,int n);
 static string N(IntPtr h){ if(h==0)return "nobody"; var t=new System.Text.StringBuilder(80); GetWindowTextW(h,t,80); return Path.GetFileNameWithoutExtension(Native.GetProcessPath(Native.PidOf(h))??"?")+"/"+Native.ClassOf(h)+(t.Length>0?"'"+t+"'":""); }
 /// Windows of the Game Bar that are really to be seen.
 static string Bars(){ var l=new List<string>(); EnumWindows((h,_)=>{ if(IsWindowVisible(h)){ DwmGetWindowAttribute(h,14,out var c,4); var p=Path.GetFileName(Native.GetProcessPath(Native.PidOf(h))??""); if(c==0&&(p.StartsWith("GameBar",StringComparison.OrdinalIgnoreCase)||p.Equals("ShellHost.exe",StringComparison.OrdinalIgnoreCase)))l.Add(N(h)); } return true; },0); return l.Count==0?"-":string.Join("+",l); }
 public static void Run(){ try{ using var c=new ViGEmClient(); var pad=c.CreateXbox360Controller(); pad.AutoSubmitReport=false; 
  var log=new List<string>(); var sw=Stopwatch.StartNew(); var on=true; string last=""; new Thread(()=>{ while(on){ var s="front "+N(Native.GetForegroundWindow())+" | seen "+Bars(); if(s!=last){ last=s; lock(log)log.Add($"{sw.ElapsedMilliseconds} ms: {s}"); } Thread.Sleep(8);} }){IsBackground=true}.Start();
  void Press(int ms){ lock(log)log.Add($"{sw.ElapsedMilliseconds} ms: PRESS"); pad.SetButtonState(Xbox360Button.Guide,true); pad.SubmitReport(); Thread.Sleep(ms); pad.SetButtonState(Xbox360Button.Guide,false); pad.SubmitReport(); lock(log)log.Add($"{sw.ElapsedMilliseconds} ms: let go"); }
  void Do(string n,Action a,int wait=4000){ lock(log)log.Clear(); last=""; sw.Restart(); Thread.Sleep(300); a(); Thread.Sleep(wait); I("---- "+n); lock(log)foreach(var l in log)I("   "+l); }
  void Front(){ foreach(var q in Process.GetProcessesByName("notepad"))if(q.MainWindowHandle!=0){FseTest.Keys(0x12);SetForegroundWindow(q.MainWindowHandle);} Thread.Sleep(1200); }
  var two=c.CreateXbox360Controller(); two.AutoSubmitReport=false;
  void Both(int apart){ lock(log)log.Add($"{sw.ElapsedMilliseconds} ms: PRESS both"); foreach(var v in new[]{true,false}){ pad.SetButtonState(Xbox360Button.Guide,v); pad.SubmitReport(); if(apart>0)Thread.Sleep(apart); two.SetButtonState(Xbox360Button.Guide,v); two.SubmitReport(); Thread.Sleep(90);} }
  void Close(){ for(var i=0;i<3&&N(Native.GetForegroundWindow()).StartsWith("GameBar");i++){ FseTest.Keys(0x1B); Thread.Sleep(1200);} Front(); }
  void Procs()=>I("processes: "+string.Join(", ",Process.GetProcesses().Where(q=>q.ProcessName.Contains("GameBar",StringComparison.OrdinalIgnoreCase)||q.ProcessName.Contains("gameinput",StringComparison.OrdinalIgnoreCase)).Select(q=>q.ProcessName+" "+q.Id)));
  int X(int n){ var got=0; for(var i=0;i<n;i++){ pad.SetButtonState(Xbox360Button.Y,true); pad.SubmitReport(); var hit=false; for(var j=0;j<18;j++){ for(uint k=0;k<4;k++)if(Native.XInputGetState(k,out var st)==0&&(st.Gamepad.wButtons&0x8000)!=0)hit=true; Thread.Sleep(5);} if(hit)got++; pad.SetButtonState(Xbox360Button.Y,false); pad.SubmitReport(); Thread.Sleep(90);} return got; }
  void Round(string m){ Procs(); Front(); Do(m+": Windows + G",()=>FseTest.Keys(0x5B,0x47),6000); Procs(); Close();
   for(var r=0;r<3;r++){ Do($"{m}: ONE controller {r}",()=>Press(90)); Close(); }
   two.Connect(); Thread.Sleep(4000);
   foreach(var ap in new[]{0,0,4,15}){ Do($"{m}: TWO at once, {ap} ms apart",()=>Both(ap)); Close(); }
   Do($"{m}: two there, one pressed",()=>Press(90)); Close();
   two.Disconnect(); Thread.Sleep(3000); Do($"{m}: ONE again",()=>Press(90));
   if(N(Native.GetForegroundWindow()).StartsWith("GameBar")){ I($"   without the focus: Y {X(4)}/4, front {N(Native.GetForegroundWindow())}"); using(var pf=new PadFocus{Always=true,Wanted=true,Game=()=>Native.PidOf(Native.GetForegroundWindow())}){ Thread.Sleep(150); I($"   with the focus: Y {X(4)}/4, front {N(Native.GetForegroundWindow())}, seen {Bars()}"); } Thread.Sleep(400); I($"   given back: front {N(Native.GetForegroundWindow())}, seen {Bars()}"); }
   Close(); }
  foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{} Process.Start("notepad.exe"); Thread.Sleep(4000); pad.Connect(); Thread.Sleep(5000);
  Round("DESKTOP"); I("XBOX MODE "+FseTest.Enter()); Thread.Sleep(3000); foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{} Process.Start("notepad.exe"); Thread.Sleep(6000); Round("XBOX MODE "+XboxMode.Active); on=false;
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
