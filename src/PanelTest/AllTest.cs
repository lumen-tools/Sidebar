using System.Diagnostics; using System.IO; using System.Linq; using System.Collections.Generic; using System.Reflection; using System.Runtime.InteropServices; using System.Windows; using Nefarius.Drivers.HidHide; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Everything the user does with the controller, in every state: before Sidebar, with it, in Xbox mode, back from it, twice, started again.
/// Nothing is left out silently: what cannot be tested says so (NOT TESTED).
static class AllTest {
 static void I(string s){Console.WriteLine("T     "+s);Console.Out.Flush();}
 static void T(string n,bool ok,string x=""){Console.WriteLine($"T {(ok?"ok ":"BAD")} all: {n} {x}");Console.Out.Flush();}
 delegate IntPtr HP(int c,IntPtr w,IntPtr l);
 [DllImport("user32.dll",SetLastError=true)] static extern IntPtr SetWindowsHookExW(int id,HP p,IntPtr m,uint t); [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h,int c,IntPtr w,IntPtr l); [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? n);
 [StructLayout(LayoutKind.Sequential)] struct MSG{public IntPtr h;public uint m;public IntPtr w,l;public uint t;public int x,y;public uint p;} [DllImport("user32.dll")] static extern int GetMessageW(out MSG m,IntPtr h,uint a,uint b);
 static int downs; static HP? keep; const string Id=@"USB\VID_045E&PID_028E\01";
 static string F(){var h=Native.GetForegroundWindow();return h==0?"nobody":Path.GetFileNameWithoutExtension(Native.GetProcessPath(Native.PidOf(h))??"?")+"/"+Native.ClassOf(h).Split('[')[0];}
 static bool Until(Func<bool> f,int ms){var t=Stopwatch.StartNew();while(t.ElapsedMilliseconds<ms){if(f())return true;Thread.Sleep(40);}return f();}
 static object C(string m,params object[] a)=>typeof(TabUse).GetMethod(m,BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,a)!;
 static int[] Snap()=>(int[])C("Snap"); static int Diff(int[] a,int[] b)=>(int)C("Diff",a,b);
 static string Bar(){ var l=new List<string>(); foreach(var p in Process.GetProcessesByName("GameBar"))using(p)try{l.Add($"{p.Id} from {p.StartTime:HH:mm:ss.fff}");}catch{l.Add(p.Id+"");} return l.Count==0?"none":string.Join("+",l); }
 static string Focused(){ try{ var e=System.Windows.Automation.AutomationElement.FocusedElement; return e==null?"nothing":(e.Current.Name+"#"+e.Current.AutomationId).Replace("\n"," "); }catch(Exception e){return "? "+e.Message.Replace("\n"," ");} }
 static Action<Xbox360Button,bool> set=(_,_)=>{};
 static void Press(Xbox360Button b,int ms=90,int after=450){ set(b,true); Thread.Sleep(ms); set(b,false); Thread.Sleep(after); }
 static void Tidy(){ foreach(var n in new[]{"wsl","WindowsTerminal","OpenConsole","WWAHost"})foreach(var q in Process.GetProcessesByName(n))try{q.Kill();}catch{} }
 static bool View()=>Native.IsTaskView(Native.GetForegroundWindow(),true)||Native.IsTaskView(Native.GetForegroundWindow(),false);
 static void Shut(){ for(var i=0;i<5&&GuideTest.Open();i++){FseTest.Keys(0x5B,0x47);Thread.Sleep(1800);} for(var i=0;i<4&&View();i++){FseTest.Keys(0x1B);Thread.Sleep(1200);} }
 static void Front(){ Tidy(); Shut(); var n=Process.GetProcessesByName("notepad").FirstOrDefault(q=>q.MainWindowHandle!=0); if(n==null){Process.Start("notepad.exe");Thread.Sleep(3000);n=Process.GetProcessesByName("notepad").FirstOrDefault(q=>q.MainWindowHandle!=0);} if(n!=null){FseTest.Keys(0x12);Native.SetForegroundWindow(n.MainWindowHandle);} Thread.Sleep(900); }
 /// Presses right and left in turn: how often the picture changed, and whether it came back to where it was.
 static (int moved,int noise,int back,int keys) Steps(Xbox360Button there,Xbox360Button andBack){ var q0=Snap(); Thread.Sleep(550); var noise=Diff(q0,Snap()); Interlocked.Exchange(ref downs,0); var moved=0; var s0=Snap(); for(var i=0;i<6;i++){ var a=Snap(); Press(i%2==0?there:andBack); if(Diff(a,Snap())>Math.Max(300,noise*2))moved++; } return (moved,noise,Diff(s0,Snap()),Volatile.Read(ref downs)); }

 // ---- P1: the Game Bar
 static bool GameBar(string z,string how="button"){ Front(); var was=Bar(); if(how=="button")Press(Xbox360Button.Guide,90,0); else FseTest.Keys(0x5B,0x47); var t=Stopwatch.StartNew(); var open=Until(GuideTest.Open,6000); var ms=t.ElapsedMilliseconds; Thread.Sleep(2500); var stays=open&&GuideTest.Open(); if(!stays){ T($"{z} P1 Game Bar",false,$"opened {open} after {ms} ms, stays {stays}, front {F()}, process {was} then {Bar()}"); GuideTest.Pic(z.Replace(" ","")+"bar"); Shut(); return false; }
  var r=Steps(Xbox360Button.Right,Xbox360Button.Left); var there=GuideTest.Open(); if(r.moved<6)GuideTest.Pic(z.Replace(" ","")+"bar"); var names=new List<string>{Focused()}; for(var i=0;i<3;i++){Press(Xbox360Button.Right);names.Add(Focused());} Press(Xbox360Button.B); Thread.Sleep(900); if(GuideTest.Open()){Press(Xbox360Button.B);Thread.Sleep(900);} var shut=!GuideTest.Open();
  T($"{z} P1 Game Bar",r.moved==6&&there&&shut,$"moved {r.moved} of 6 (still picture {r.noise}, back to {r.back}), keys {r.keys}, open after {ms} ms, stayed {there}, B shuts it {shut}, process {was} then {Bar()}"); I($"{z} P1 fields: {string.Join(" > ",names)}"); Shut(); return r.moved==6; }
 // ---- P2: the task view, twice
 static void Tasks(string z){ for(var k=0;k<2;k++){ Front(); for(var i=0;i<3&&!View();i++){FseTest.Keys(0x5B,0x09);Until(View,4000);} Thread.Sleep(1500); if(!View()){T($"{z} P2 task view {k+1}",false,"did not open, front "+F());continue;} var r=Steps(Xbox360Button.Right,Xbox360Button.Left); var there=View(); Press(Xbox360Button.A); Thread.Sleep(1200); var chosen=!View(); T($"{z} P2 task view {k+1}",r.moved==6&&r.keys==6&&there&&chosen,$"moved {r.moved} of 6, keys {r.keys} of 6, stayed {there}, A chooses {chosen}, front {F()}"); Shut(); } }
 // ---- P3: Start and an app of Windows
 static void Apps(string z,bool start){ if(start){ Front(); FseTest.Keys(0x5B); Thread.Sleep(2500); var f=F(); if(!f.Contains("Start")&&!f.Contains("Search"))T($"{z} P3 Start",false,"did not open, front "+f); else { var r=Steps(Xbox360Button.Down,Xbox360Button.Up); T($"{z} P3 Start",r.keys==6,$"keys {r.keys} of 6, moved {r.moved}, front {f}"); FseTest.Keys(0x1B); Thread.Sleep(900); } } else I($"{z} P3 Start: NOT TESTED, there is none in Xbox mode");
  Front(); for(var i=0;i<4&&!F().StartsWith("SystemSettings");i++){Process.Start(new ProcessStartInfo("ms-settings:bluetooth"){UseShellExecute=true});Until(()=>F().StartsWith("SystemSettings"),6000);} Thread.Sleep(2500); if(!F().StartsWith("SystemSettings")){I($"{z} P3 Settings: NOT TESTED, front {F()}");return;} var s=Steps(Xbox360Button.Down,Xbox360Button.Up); T($"{z} P3 Settings",s.keys==6,$"keys {s.keys} of 6, moved {s.moved}"); foreach(var q in Process.GetProcessesByName("SystemSettings"))try{q.Kill();}catch{} }
 // ---- P4, P5: the panel and its shortcut
 static PanelWindow? panel; static ControllerService? service; static Application? app; static T0 Ui<T0>(Func<T0> f)=>app!.Dispatcher.Invoke(f);
 static void Chord(){ set(Xbox360Button.Back,true); Thread.Sleep(60); set(Xbox360Button.Y,true); Thread.Sleep(150); set(Xbox360Button.Y,false); Thread.Sleep(30); set(Xbox360Button.Back,false); Thread.Sleep(1500); }
 static bool Out()=>Ui(()=>panel!.IsOpen);
 static void Panel(string z){ if(panel==null){I($"{z} P4 panel: NOT TESTED, it could not be made");return;}
  Front(); if(Out())Ui(()=>{panel!.Close(false);return 0;}); Chord(); var o=Out(); var m=0; if(o)for(var i=0;i<3;i++){var a=Snap();Press(Xbox360Button.Down);if(Diff(a,Snap())>300)m++;} Chord(); var c=!Out(); T($"{z} P4 panel by shortcut",o&&m==3&&c,$"opened {o}, moved {m} of 3, closed {c}, front {F()}");
  Front(); for(var i=0;i<3&&!View();i++){FseTest.Keys(0x5B,0x09);Until(View,4000);} Thread.Sleep(1500); if(!View())I($"{z} P5 over the task view: NOT TESTED, it did not open"); else { Chord(); o=Out(); m=0; if(o)for(var i=0;i<3;i++){var a=Snap();Press(Xbox360Button.Down);if(Diff(a,Snap())>300)m++;} Chord(); c=!Out(); var v=View(); var r=v?Steps(Xbox360Button.Right,Xbox360Button.Left):default; T($"{z} P5 shortcut over the task view",o&&m==3&&c&&v&&r.moved==6,$"opened {o}, moved {m} of 3, closed {c}, view still there {v}, then moved {r.moved} of 6"); }
  if(Out())Ui(()=>{panel!.Close(false);return 0;}); Shut(); }
 // ---- P7, P8: what a program reads
 static void Reads(string z,string p,ControllerBridge? b){ Front(); var hit=0; for(var i=0;i<6;i++){ set(Xbox360Button.LeftThumb,true); if(Until(()=>(PadSources.Read().wButtons&0x40)!=0,500))hit++; set(Xbox360Button.LeftThumb,false); Thread.Sleep(180); } var stuck=PadSources.Read().wButtons; T($"{z} {p} controller is read",hit==6&&stuck==0,$"{hit} of 6, held afterwards 0x{stuck:X4}, virtual {(b==null?"-":Virtual(b)+"")}, filter {PadKeys.Beside}"); }
 static bool Virtual(ControllerBridge b)=>((Array)typeof(ControllerBridge).GetField("_virtual",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(b)!).Cast<object?>().Any(x=>x!=null);
 // ---- P9: every part of the real controller is hidden on the desktop, none in Xbox mode, under whatever name it came back
 static void Hidden(string z,ControllerBridge? b){ if(b==null)return; var ids=(List<string>)typeof(ControllerBridge).GetMethod("RealIds",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,null)!; var free=ids.Where(x=>!FakeHide.Blocked.Contains(x,StringComparer.OrdinalIgnoreCase)).ToList(); var want=Virtual(b); T($"{z} P9 real controller {(want?"hidden":"shown")} with all its parts",ids.Count>1&&(want?free.Count==0:free.Count==ids.Count),$"parts {string.Join(" , ",ids)}; not hidden: {(free.Count==0?"none":string.Join(" , ",free))}"); }
 static void Table(string z,ControllerBridge? b,bool start=true){ I($"==== {z}: front {F()}, Xbox mode {XboxMode.Active}, virtual {(b==null?"-":Virtual(b)+"")}, Game Bar {Bar()}"); foreach(var (n,f) in new (string,Action)[]{("P9",()=>Hidden(z,b)),("P7",()=>Reads(z,"P7",b)),("P1",()=>GameBar(z)),("P2",()=>Tasks(z)),("P3",()=>Apps(z,start)),("P4",()=>{if(b!=null)Panel(z);}),("P1 again",()=>GameBar(z+" again")),("P8",()=>Reads(z,"P8",b))})try{f();}catch(Exception e){T($"{z} {n}",false,"EXC "+e.Message.Replace("\n"," "));} }

 static IXbox360Controller Plug(ViGEmClient c){ for(var i=1;;i++){ var p=c.CreateXbox360Controller(); p.AutoSubmitReport=false; try{p.Connect();return p;}catch when(i<8){Thread.Sleep(2500);} } }
 static void Again(IXbox360Controller p){ for(var i=0;i<10;i++)try{p.Connect();return;}catch{Thread.Sleep(400);} I("the controller could not be connected again"); }
 static void Hook(){ keep=(c,w,l)=>{ if(c>=0){ var vk=(uint)Marshal.ReadInt32(l); if(vk>=0xC3&&vk<=0xDA&&((long)w==0x100||(long)w==0x104))Interlocked.Increment(ref downs);} return CallNextHookEx(0,c,w,l); }; new Thread(()=>{SetWindowsHookExW(13,keep,GetModuleHandleW(null),0);while(GetMessageW(out _,0,0,0)>0){}}){IsBackground=true}.Start(); Thread.Sleep(500); }
 static bool Mine(string? at){ for(;at!=null;at=DriverPad.ParentOf(at))if(at.StartsWith(@"USB\VID_045E&PID_028E\",StringComparison.OrdinalIgnoreCase))return at.Equals(Id,StringComparison.OrdinalIgnoreCase); return false; }
 static void Set(IXbox360Controller[] ps,Xbox360Button b,bool on){ foreach(var p in ps)try{p.SetButtonState(b,on);p.SubmitReport();}catch{} }

 public static void Run(string what,string way){ app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown}; app.DispatcherUnhandledException+=(_,e)=>{Console.WriteLine("T EXC "+e.Exception.ToString().Replace("\r","").Replace("\n"," | "));e.Handled=true;}; app.Startup+=async(_,_)=>{ try{ if(what=="order")await Task.Run(Order); else await All(way=="real"); }catch(Exception e){Console.WriteLine("T EXC all "+e.ToString().Replace("\r","").Replace("\n"," | "));} I("END"); app.Shutdown(); }; app.Run(); }

 /// Which order makes the Game Bar deaf: no Sidebar here, only what it does to the controllers and to the Game Bar.
 static void Order(){ Hook(); using var c=new ViGEmClient(); var real=Plug(c); Thread.Sleep(5000); var hide=DispatchProxy.Create<IHidHideControlService,FakeHide>(); DriverPad.CountsAsReal=d=>Mine(d.InstanceId); IXbox360Controller? v=null; set=(b,on)=>Set(v==null?new[]{real}:new[]{real,v},b,on);
  Front(); FseTest.Keys(0x5B,0x47); Thread.Sleep(9000); Shut(); GameBar("before");
  void Kill(){ foreach(var p in Process.GetProcessesByName("GameBar"))using(p)try{p.Kill();p.WaitForExit(2000);}catch{} } void Off(){ real.Disconnect(); Thread.Sleep(600); Again(real); Thread.Sleep(500); }
  for(var r=1;r<=5;r++)foreach(var k in new[]{"A ended, virtual 50 ms later","B not ended","C ended, virtual once the new one runs","D nothing changed, only ended","E ended, virtual 50 ms later, opened by keys"}){
   if(v!=null){try{v.Disconnect();}catch{} v=null;} hide.RemoveBlockedInstanceId(Id); real.Disconnect(); Thread.Sleep(1200); Again(real); Thread.Sleep(2500); Front(); FseTest.Keys(0x5B,0x47); Until(GuideTest.Open,8000); Thread.Sleep(1500); Shut(); var before=Bar();
   if(k[0]=='D'){ Kill(); Thread.Sleep(6000); } else { hide.AddBlockedInstanceId(Id); Off(); if(k[0]!='B')Kill(); if(k[0]=='C'){ var self=Until(()=>Process.GetProcessesByName("GameBar").Length>0,8000); if(!self)I("   Windows did not start the Game Bar by itself"); Thread.Sleep(3000); } else Thread.Sleep(50); v=Plug(c); Thread.Sleep(5000); }
   I($"{k} {r}: Game Bar before {before}, now {Bar()}"); GameBar($"order {k} {r}",k[0]=='E'?"keys":"button"); } }

 static async Task All(bool really){ Hook(); Directory.CreateDirectory(AppPaths.DataDir); var c=new ViGEmClient(); var real=await Task.Run(()=>Plug(c)); await Task.Delay(5000); set=(b,on)=>Set(new[]{real},b,on);
  DriverPad.CountsAsReal=d=>Mine(d.InstanceId); ControllerBridge.Service=()=>DispatchProxy.Create<IHidHideControlService,FakeHide>(); var cycles=0; PadLink.PortOf=x=>Mine(x)?Id:null; PadLink.Cycle=_=>{ cycles++; real.Disconnect(); new Thread(()=>{Thread.Sleep(600);Again(real);}){IsBackground=true}.Start(); return true; };
  using var keys=new PanelShortcut(new uint[]{0x2D}); using var bar=new GameBarWatch();
  try{ var p=new PanelWindow(); var ready=new TaskCompletionSource(); p.MessageReceived+=m=>{if(m.GetProperty("type").GetString()=="ready")ready.TrySetResult();}; await p.InitializeAsync(); await Task.WhenAny(ready.Task,Task.Delay(20000)); service=new ControllerService(); p.OpenChanged+=o=>service.PanelOpen=o; service.ToggleRequested+=()=>p.Dispatcher.BeginInvoke(()=>{if(p.IsOpen)p.Close(true);else p.Open(0);}); service.Navigate+=k=>p.Dispatcher.BeginInvoke(()=>{if(k=="b"&&p.IsOpen)p.Close(true);else p.Send(new{type="nav",key=k});}); panel=p; }catch(Exception e){I("panel: "+e.Message);}
  await Task.Run(()=>{ Front(); FseTest.Keys(0x5B,0x47); Thread.Sleep(9000); Shut(); Table("Z0 before Sidebar",null);
   ControllerBridge b=new(); panel?.Dispatcher.Invoke(()=>panel.OpenChanged+=o=>{var x=b;x.PanelOpen=o;});
   void There(bool virt,string z){ var ok=Until(()=>Virtual(b)==virt,25000); Thread.Sleep(4000); T($"{z}: virtual controller {(virt?"there":"gone")}",ok,$"connected anew {cycles} times, Game Bar {Bar()}"); cycles=0; }
   There(true,"Z1"); Table("Z1 desktop",b);
   for(var r=0;r<2;r++){ var x=r==0?"Z2 Xbox mode":"Z4 Xbox mode"; var d=r==0?"Z3 back":"Z5 back"; XboxMode.Say=null;
    if(!XboxMode.Active)I("XBOX MODE "+FseTest.Enter()); Thread.Sleep(5000); if(!XboxMode.Active){T(x,false,"it could not be entered");return;} There(false,x); Table(x,b,false);
    if(really){ I("LEAVE "+FseTest.Leave()); if(XboxMode.Active){I(d+": NOT TESTED, Windows does not leave Xbox mode");return;} } else { Front(); XboxMode.Say=false; } There(true,d); Table(d+(really?" (really)":" (told)"),b,really); }
   XboxMode.Say=really?null:false; b.Dispose(); Thread.Sleep(3000); b=new(); There(true,"Z6"); Table("Z6 started again",b,really); b.Dispose(); }); }
}
