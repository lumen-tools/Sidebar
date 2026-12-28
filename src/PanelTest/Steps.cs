using System.Diagnostics; using System.IO; using System.Linq; using System.Runtime.InteropServices; using System.Windows.Automation; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// How many steps the Game Bar makes for one press: after the virtual controller was plugged anew (an update of Sidebar), after a helper took the focus from it.
static class Steps {
 static void I(string s){Console.WriteLine("T     "+s);Console.Out.Flush();}
 [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h,int c); [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
 static string Foc(){ try{ var e=AutomationElement.FocusedElement; var r=e.Current.BoundingRectangle; return $"{e.Current.Name.Replace('\n',' ')}@{(int)r.X},{(int)r.Y}"; }catch(Exception e){return "?"+e.GetType().Name;} }
 public static void Run(){ try{ var c=new ViGEmClient(); IXbox360Controller New(){var p=c.CreateXbox360Controller();p.AutoSubmitReport=false;p.Connect();Thread.Sleep(4000);return p;} var pads=new List<IXbox360Controller>{New()};
  Process.Start("notepad.exe"); Thread.Sleep(2500); foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{}
  using var w=new GameBarWatch();
  void Guide(){ pads[0].SetButtonState(Xbox360Button.Guide,true); pads[0].SubmitReport(); Thread.Sleep(90); pads[0].SetButtonState(Xbox360Button.Guide,false); pads[0].SubmitReport(); }
  void Clean(){ foreach(var n in new[]{"SearchHost","StartMenuExperienceHost","WWAHost"})foreach(var q in Process.GetProcessesByName(n))try{q.Kill();}catch{} foreach(var q in Process.GetProcessesByName("WindowsTerminal"))foreach(var h in LsController.WindowsOf((uint)q.Id))ShowWindow(h,0); Thread.Sleep(1200); if(!GameBarWatch.Open)foreach(var q in Process.GetProcessesByName("notepad"))if(q.MainWindowHandle!=0&&!Native.InFront((uint)q.Id)){FseTest.Keys(0x12);SetForegroundWindow(q.MainWindowHandle);} Thread.Sleep(500); }
  void Shut(){ for(var i=0;i<8&&GameBarWatch.Open;i++){ if(i%2==0)Guide();else FseTest.Keys(0x1B); Thread.Sleep(1800);} }
  void Press(Xbox360Button b){ foreach(var p in pads){p.SetButtonState(b,true);p.SubmitReport();} Thread.Sleep(90); foreach(var p in pads){p.SetButtonState(b,false);p.SubmitReport();} Thread.Sleep(600); }
  void Open(){ Shut(); for(var t=0;t<5;t++){ Clean(); if(!GameBarWatch.Open)Guide(); for(var i=0;i<80&&!GameBarWatch.Open;i++)Thread.Sleep(100); Thread.Sleep(2500); if(GameBarWatch.Open&&GuideTest.N(Native.GetForegroundWindow()).StartsWith("GameBar"))return; I("  again: open "+GameBarWatch.Open+", front "+GuideTest.N(Native.GetForegroundWindow())); Shut(); } }
  void Count(string n){ var l=new List<string>{Foc()}; foreach(var b in new[]{Xbox360Button.Right,Xbox360Button.Right,Xbox360Button.Right,Xbox360Button.Left,Xbox360Button.Left,Xbox360Button.Left}){Press(b);l.Add(Foc());} var procs=Process.GetProcessesByName("GameBar").Select(p=>p.Id+"/"+p.StartTime.ToString("HH:mm:ss")); I($"STEPS {n}: bar open {GameBarWatch.Open}, front {GuideTest.N(Native.GetForegroundWindow())}, GameBar {string.Join(",",procs)} | {string.Join(" > ",l)}"); }
  void Replug(int ms){ foreach(var p in pads)p.Disconnect(); pads.Clear(); Thread.Sleep(ms); pads.Add(New()); }
  void Steal(){ var k=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"barpic 1500 True"){UseShellExecute=false,RedirectStandardOutput=true})!; FocusKeeper.Watch(k,"test",TimeSpan.FromSeconds(5)); try{k.Kill();}catch{} Thread.Sleep(1000); }
  Open(); Thread.Sleep(8000); Shut();
  for(var r=0;r<2;r++){ I("ROUND "+r);
   Open(); Count("as always"); if(r==0){GuideTest.Pic("bar0");Press(Xbox360Button.Right);GuideTest.Pic("bar1");}
   pads.Add(New()); Open(); if(r==0){GuideTest.Pic("two0");Press(Xbox360Button.Right);GuideTest.Pic("two1");} Count("CONTROL two controllers"); pads[1].Disconnect(); pads.RemoveAt(1); Thread.Sleep(2000); Open(); Count("one of them gone again");
   Shut(); Replug(22000); Open(); Count("plugged anew, bar closed");
   Open(); Replug(6000); Count("plugged anew under the open bar"); Open(); Count("  opened again");
   Open(); Steal(); Count("a helper took the focus, given back"); Open(); Count("  opened again");
   Shut(); Replug(22000); Open(); Steal(); Count("anew and focus taken"); Open(); Count("  opened again"); Shut(); }
 }catch(Exception e){Console.WriteLine("T EXC steps "+e.ToString().Replace("\n"," | "));} }
}
