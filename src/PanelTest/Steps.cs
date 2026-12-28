using System.Diagnostics; using System.IO; using System.Linq; using System.Runtime.InteropServices; using System.Windows.Automation; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// How many steps the Game Bar makes for one press: after the virtual controller was plugged anew (an update of Sidebar), after a helper took the focus from it.
static class Steps {
 static void I(string s){Console.WriteLine("T     "+s);Console.Out.Flush();}
 [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h,int c); [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
 static string Foc(){ var l=new List<string>(); foreach(var h in GuideTest.BarWindows().Where(IsWindowVisible))try{ foreach(AutomationElement e in AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.HasKeyboardFocusProperty,true))){ var r=e.Current.BoundingRectangle; var t=$"{e.Current.Name.Replace('\n',' ')}@{(int)r.X},{(int)r.Y}"; if(!l.Contains(t))l.Add(t); } }catch(Exception e){l.Add("?"+e.GetType().Name);} return l.Count==0?"-":string.Join("+",l); }
 [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h); static int _pn;
 public static void Run(){ try{ var c=new ViGEmClient(); IXbox360Controller New(){var p=c.CreateXbox360Controller();p.AutoSubmitReport=false;p.Connect();Thread.Sleep(4000);return p;} var pads=new List<IXbox360Controller>{New()};
  Process.Start("notepad.exe"); Thread.Sleep(2500); foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{}
  using var w=new GameBarWatch();
  void Guide(){ pads[0].SetButtonState(Xbox360Button.Guide,true); pads[0].SubmitReport(); Thread.Sleep(90); pads[0].SetButtonState(Xbox360Button.Guide,false); pads[0].SubmitReport(); }
  void Clean(){ foreach(var n in new[]{"SearchHost","StartMenuExperienceHost","WWAHost"})foreach(var q in Process.GetProcessesByName(n))try{q.Kill();}catch{} foreach(var q in Process.GetProcessesByName("WindowsTerminal"))foreach(var h in LsController.WindowsOf((uint)q.Id))ShowWindow(h,0); Thread.Sleep(1200); if(!GameBarWatch.Open)foreach(var q in Process.GetProcessesByName("notepad"))if(q.MainWindowHandle!=0&&!Native.InFront((uint)q.Id)){FseTest.Keys(0x12);SetForegroundWindow(q.MainWindowHandle);} Thread.Sleep(500); }
  void Shut(){ for(var i=0;i<8&&GameBarWatch.Open;i++){ if(i%2==0)Guide();else FseTest.Keys(0x1B); Thread.Sleep(1800);} }
  void Press(Xbox360Button b){ foreach(var p in pads){p.SetButtonState(b,true);p.SubmitReport();} Thread.Sleep(90); foreach(var p in pads){p.SetButtonState(b,false);p.SubmitReport();} Thread.Sleep(600); }
  void Open(){ Shut(); for(var t=0;t<5;t++){ Clean(); if(!GameBarWatch.Open)Guide(); for(var i=0;i<120&&!GameBarWatch.Open;i++)Thread.Sleep(100); Thread.Sleep(2500); if(GameBarWatch.Open)return; I("  again: open "+GameBarWatch.Open+", front "+GuideTest.N(Native.GetForegroundWindow())); Shut(); } }
  void Count(string n){ if(_pn<11){ GuideTest.Pic($"c{_pn:00}a"); Press(Xbox360Button.Right); GuideTest.Pic($"c{_pn:00}b"); Press(Xbox360Button.Right); GuideTest.Pic($"c{_pn:00}c"); I($"PICTURES c{_pn:00} = {n}"); _pn++; } var l=new List<string>{Foc()}; foreach(var b in new[]{Xbox360Button.Right,Xbox360Button.Right,Xbox360Button.Right,Xbox360Button.Left,Xbox360Button.Left,Xbox360Button.Left}){Press(b);l.Add(Foc());} var procs=Process.GetProcessesByName("GameBar").Select(p=>p.Id+"/"+p.StartTime.ToString("HH:mm:ss")); I($"STEPS {n}: bar open {GameBarWatch.Open}, front {GuideTest.N(Native.GetForegroundWindow())}, GameBar {string.Join(",",procs)} | {string.Join(" > ",l)}"); }
  void Replug(int ms){ foreach(var p in pads)p.Disconnect(); pads.Clear(); Thread.Sleep(ms); pads.Add(New()); }
  void Steal(){ var k=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"barpic 1500 True"){UseShellExecute=false,RedirectStandardOutput=true})!; FocusKeeper.Watch(k,"test",TimeSpan.FromSeconds(5)); try{k.Kill();}catch{} Thread.Sleep(1000); }
  Open(); Thread.Sleep(8000); Shut();
  string Fr()=>GuideTest.N(Native.GetForegroundWindow()); var offset=0;
  void One(Xbox360Button b){ foreach(var v in new[]{true,false}){ for(var k=0;k<pads.Count;k++){ if(k>0&&offset>0)Thread.Sleep(offset); pads[k].SetButtonState(b,v); pads[k].SubmitReport(); } Thread.Sleep(90);} Thread.Sleep(700); }
  void Look(string n){ var t=$"p{_pn++:00}"; I($"PICTURES {t} = {n}: open {GameBarWatch.Open}, front {Fr()}"); for(var q=0;q<4;q++)One(Xbox360Button.Right); GuideTest.Pic(t+"a"); One(Xbox360Button.Left); GuideTest.Pic(t+"b"); One(Xbox360Button.Left); GuideTest.Pic(t+"c"); I($"   after it: open {GameBarWatch.Open}, front {Fr()}"); }
  void Fore(string cls){ var hs=GuideTest.BarWindows().Where(h=>IsWindowVisible(h)&&Native.ClassOf(h)==cls).ToList(); foreach(var h in hs){ var ft=Native.GetWindowThreadProcessId(Native.GetForegroundWindow(),out _); var me=Native.GetCurrentThreadId(); Native.AttachThreadInput(me,ft,true); SetForegroundWindow(h); Native.AttachThreadInput(me,ft,false); Thread.Sleep(400); if(Fr().StartsWith("GameBar"))break; } I($"   brought to the front ({cls}, {hs.Count} windows): {Fr()}"); }
  // how often a look for the handles finds the Game Bar, which has the controller for certain
  Process.EnterDebugMode(); int Found(){ var n=0; for(var k=0;k<20;k++){ var own=Process.GetProcessesByName("GameBar").Select(q=>(uint)q.Id).ToList(); if(Handles.At(DriverPad.AllPaths().ToList(),own,false).Contains("GameBar.exe"))n++; Thread.Sleep(100);} return n; }
  Open(); I($"FOUND bar open: {Found()} of 20"); Shut(); Thread.Sleep(1500); I($"FOUND bar shut: {Found()} of 20");
  void End(){ foreach(var q in Process.GetProcessesByName("GameBar")){q.Kill();q.WaitForExit(2000);} }
  // ended while shut: how the next presses open it, and how it moves
  for(var k=0;k<4;k++){ Shut(); Clean(); End(); Thread.Sleep(k==0?0:k==1?1000:4000); var sw=Stopwatch.StartNew(); Guide(); long op=-1; while(sw.ElapsedMilliseconds<15000){ if(GameBarWatch.Open){op=sw.ElapsedMilliseconds;break;} Thread.Sleep(20);} Thread.Sleep(3000); I($"ENDED {k}: one press opens it after {op} ms, still open {GameBarWatch.Open}"); if(!GameBarWatch.Open)Open(); Look("after it was ended "+k); }
  // the whole way: the first controller is the real one until the Game Bar is ended, then only the second
  Open(); Shut(); pads.Add(New()); pads[0].Disconnect(); pads.RemoveAt(0); End(); Thread.Sleep(1000); Open(); Look("ended, then only the virtual one"); Shut();
 }catch(Exception e){Console.WriteLine("T EXC steps "+e.ToString().Replace("\n"," | "));} }
}
