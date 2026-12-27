using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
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
  void All(string m){ Front(); Do(m+": once",()=>Press(90)); Do(m+": once more (closes it?)",()=>Press(90)); Front(); foreach(var gap in new[]{80,150,250,350}){ Do($"{m}: twice, {gap} ms between",()=>{Press(80);Thread.Sleep(gap);Press(80);}); Do("   (state, then closed)",()=>{ if(Bars().Contains("GameBar"))FseTest.Keys(0x1B); },1500); Front(); } Do(m+": held 1.5 s",()=>Press(1500)); FseTest.Keys(0x1B); Thread.Sleep(1000); }
  foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{} Process.Start("notepad.exe"); Thread.Sleep(4000); pad.Connect(); Thread.Sleep(5000);
  All("DESKTOP"); I("XBOX MODE "+FseTest.Enter()); Thread.Sleep(4000); Process.Start("notepad.exe"); Thread.Sleep(5000); All("XBOX MODE "+XboxMode.Active); on=false;
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
