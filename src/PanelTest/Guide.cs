using System.Linq; using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// What a program sees from outside when the Xbox button is pressed: once, twice, held. No reading of the controller.
static class GuideTest {
 static void I(string s)=>Console.WriteLine("T     "+s);
 delegate bool EP(IntPtr h,IntPtr l); [DllImport("user32.dll")] static extern bool EnumWindows(EP p,IntPtr l); [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h); [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int a,out int v,int s); [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h,System.Text.StringBuilder s,int n);
 public static string N(IntPtr h){ if(h==0)return "nobody"; var t=new System.Text.StringBuilder(80); GetWindowTextW(h,t,80); return Path.GetFileNameWithoutExtension(Native.GetProcessPath(Native.PidOf(h))??"?")+"/"+Native.ClassOf(h)+(t.Length>0?"'"+t+"'":""); }
 /// Windows of the Game Bar that are really to be seen.
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr p,IntPtr a,string? c,string? n);
 /// EnumWindows leaves the Game Bar out (it lies in a band of its own), FindWindowEx has it.
 public static List<IntPtr> BarWindows(){ var l=new List<IntPtr>(); IntPtr h=0; for(var i=0;i<4000&&(h=FindWindowExW(0,h,null,null))!=0;i++) if(Path.GetFileName(Native.GetProcessPath(Native.PidOf(h))??"").Contains("GameBar",StringComparison.OrdinalIgnoreCase))l.Add(h); return l; }
 public static string Bars(){ var l=BarWindows().Where(h=>{DwmGetWindowAttribute(h,14,out var c,4);return IsWindowVisible(h)&&c==0;}).Select(N).ToList(); return l.Count==0?"-":string.Join("+",l); }
 public static bool Open()=>Bars()!="-";
 public static void Pic(string n){ var f=Path.GetFullPath("pic.jpg"); try{File.Delete(f);}catch{} var ps="Add-Type -AssemblyName System.Windows.Forms,System.Drawing; $b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $i=New-Object System.Drawing.Bitmap $b.Width,$b.Height; [System.Drawing.Graphics]::FromImage($i).CopyFromScreen(0,0,0,0,$b.Size); $j=New-Object System.Drawing.Bitmap $i,800,([int](800*$b.Height/$b.Width)); $j.Save('"+f+"',[System.Drawing.Imaging.ImageFormat]::Jpeg)"; Process.Start(new ProcessStartInfo("powershell","-NoProfile -WindowStyle Hidden -Command \""+ps+"\""){UseShellExecute=false,CreateNoWindow=true})!.WaitForExit(20000); if(!File.Exists(f)){I("no picture");return;} var t=Convert.ToBase64String(File.ReadAllBytes(f)); for(var i=0;i<t.Length;i+=4000)Console.WriteLine($"T PIC {n} {t.Substring(i,Math.Min(4000,t.Length-i))}"); }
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
  void Shot(string n){ try{ Directory.CreateDirectory("shots"); var ps="Add-Type -AssemblyName System.Windows.Forms,System.Drawing; $b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $i=New-Object System.Drawing.Bitmap $b.Width,$b.Height; [System.Drawing.Graphics]::FromImage($i).CopyFromScreen(0,0,0,0,$b.Size); $i.Save('"+Path.GetFullPath("shots/"+n+".png")+"')"; Process.Start(new ProcessStartInfo("powershell","-NoProfile -Command \""+ps+"\""){UseShellExecute=false,CreateNoWindow=true})!.WaitForExit(20000);}catch(Exception e){I("shot "+e.Message);} }
  void Plain(string exe)=>Process.Start(new ProcessStartInfo("explorer.exe",exe){UseShellExecute=true});
  void AllBars(){ foreach(var h in BarWindows()){ DwmGetWindowAttribute(h,14,out var ck,4); Native.GetWindowRect(h,out var r); I($"   window {N(h)} visible {IsWindowVisible(h)} cloaked {ck} {r.Left},{r.Top},{r.Right},{r.Bottom}"); } }
  void Shut(){ for(var i=0;i<4&&Open();i++){ FseTest.Keys(0x5B,0x47); Thread.Sleep(1800);} Front(); }
  void Set(IXbox360Controller[] ps,Xbox360Button x,bool v){ foreach(var q in ps){ q.SetButtonState(x,v); q.SubmitReport(); } }
  void B(IXbox360Controller[] ps,Xbox360Button x,int n=1){ for(var i=0;i<n;i++){ Set(ps,x,true); Thread.Sleep(90); Set(ps,x,false); Thread.Sleep(450);} }
  void Tidy(){ foreach(var n in new[]{"wsl","WindowsTerminal","OpenConsole"})foreach(var q in Process.GetProcessesByName(n))try{q.Kill();}catch{} Front(); }
  void Nav(string tag,string what,IXbox360Controller[] ps){ Tidy(); FseTest.Keys(0x5B,0x47); Thread.Sleep(3500); I($"{tag} {what}: open {Open()}"); Pic(tag+what+"0"); B(ps,Xbox360Button.Right); Pic(tag+what+"1"); B(ps,Xbox360Button.Right); Pic(tag+what+"2"); B(ps,Xbox360Button.B,2); Thread.Sleep(700); I($"   closed by B: {!Open()}"); Shut();
   Tidy(); FseTest.Keys(0x5B,0x09); Thread.Sleep(2500); I("   task view: front "+N(Native.GetForegroundWindow())); Pic(tag+what+"3"); B(ps,Xbox360Button.Right); Pic(tag+what+"4"); B(ps,Xbox360Button.B); Thread.Sleep(1200); var f=N(Native.GetForegroundWindow()); I("   after B: front "+f); if(f.Contains("ShellHost")||f.Contains("XamlExplorer")||f.Contains("Multitasking")){FseTest.Keys(0x1B);Thread.Sleep(1000);} }
  void Nap(int ms)=>Thread.Sleep(ms);
  var slog=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Sidebar","log.txt"); var at=0;
  void SLog(string n){ try{ using var f=new StreamReader(new FileStream(slog,FileMode.Open,FileAccess.Read,FileShare.ReadWrite)); var ls=f.ReadToEnd().Split('\n'); I("---- "+n); foreach(var l in ls.Skip(at))if(l.Contains("[panel]")||l.Contains("[controller]")||l.Contains("ERROR"))I("   S "+l.Trim()); at=ls.Length-1; }catch(Exception e){I("log: "+e.Message);} }
  void Dbl(int gap){ Press(80); Nap(gap); Press(80); }
  foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{} for(var i=0;i<2;i++){Process.Start("notepad.exe");Nap(1500);} pad.Connect(); Nap(4000); FseTest.Keys(0x5B,0x47); Nap(9000); Shut();
  // Who has the controller open, and what taking it away does to Windows' own surfaces.
  var paths=DriverPad.AllPaths().ToList(); var everyone=Process.GetProcesses().Select(q=>(uint)q.Id).ToList();
  I("have the controller open: "+string.Join(", ",Handles.At(paths,everyone,false)));
  var sp=new[]{"explorer","ShellHost","GameBar","XboxGameBarWidgets","GameBarFTServer"}.SelectMany(Process.GetProcessesByName).ToList();
  for(var r=0;r<5;r++){ I("taken from: "+string.Join(", ",Handles.At(paths,sp.Select(q=>(uint)q.Id).ToList(),true))); Nap(1200); I("   again open: "+string.Join(", ",Handles.At(paths,sp.Select(q=>(uint)q.Id).ToList(),false))+"; ended: "+string.Join(", ",sp.Where(q=>q.HasExited).Select(q=>q.Id))); Press(90); Nap(2500); I("   the button opens the Game Bar: "+Open()); Shut(); }
  // The real Sidebar.
  void Side(string m,bool xbox){ Tidy(); SLog(m+": before");
   foreach(var gap in new[]{70,150,300}){ Do($"{m}: twice, {gap} between",()=>Dbl(gap),2500); if(gap==70)Pic(m+"open"); SLog("Sidebar"); Do($"{m}: twice again",()=>Dbl(gap),2500); SLog("Sidebar"); Tidy(); }
   Do($"{m}: once",()=>Press(90),3000); I($"   Game Bar open {Open()}"); SLog("Sidebar (nothing expected)"); B(new[]{pad},Xbox360Button.Right); Pic(m+"bar"); Shut();
   Do($"{m}: twice",()=>Dbl(150),2500); Do($"{m}: once while the panel is open",()=>Press(90),2500); I($"   Game Bar open {Open()}"); B(new[]{pad},Xbox360Button.Right); Pic(m+"both"); Do($"{m}: once more",()=>Press(90),2000); I($"   Game Bar open {Open()}"); SLog("Sidebar"); Do($"{m}: twice",()=>Dbl(150),2500); SLog("Sidebar"); Tidy(); }
  Process.Start(new ProcessStartInfo(Path.GetFullPath("out2\\Sidebar.exe")){UseShellExecute=true}); Nap(30000); Pic("start"); FseTest.Keys(0x1B); Nap(1500); Side("DESK",false);
  I("XBOX MODE "+FseTest.Enter()); Nap(3000); foreach(var q in Process.GetProcessesByName("WWAHost"))try{q.Kill();}catch{} Process.Start("notepad.exe"); Nap(6000); Side("XBOX",true);
  foreach(var q in Process.GetProcessesByName("Sidebar"))try{q.Kill();}catch{} Nap(1500); Tidy();
  // Desktop Mode over a program in Xbox mode: Sidebar has the focus, and the Game Bar must still open and be used.
  using(var w=new GameBarWatch()) using(var pf=new PadFocus{Always=true,Wanted=true,KeysPass=true,Game=()=>Native.PidOf(Native.GetForegroundWindow())}){ Nap(600); I($"Desktop Mode: Y {X(3)}/3"); Do("Desktop Mode: once",()=>Press(90),3000); I($"   Game Bar open {Open()}, told {GameBarWatch.Open}"); B(new[]{pad},Xbox360Button.Right); Pic("cursorbar"); I($"   open {Open()}"); Shut(); Nap(500); I($"   Y {X(3)}/3"); w.Twice+=()=>I("   TWICE"); Do("Desktop Mode: twice",()=>Dbl(150),2000); }
  on=false;
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
