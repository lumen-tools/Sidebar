using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using System.Windows; using Microsoft.Win32; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Which ways bring a controller to a program that is not in front, on the desktop and in Xbox mode?
static unsafe class GiTest {
 static void I(string s)=>Console.WriteLine("T     "+s);
 [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int a,out int v,int s);
 [DllImport("gameinput.dll")] static extern int GameInputCreate(out IntPtr gi);
 [StructLayout(LayoutKind.Sequential)] struct Pad{public uint Buttons;public float LT,RT,LX,LY,RX,RY;}
 static IntPtr V(IntPtr o,int i)=>(*(IntPtr**)o)[i];
 static bool Gi(IntPtr gi,out Pad pad){ pad=default; IntPtr r; if(((delegate* unmanaged[Stdcall]<IntPtr,uint,IntPtr,IntPtr*,int>)V(gi,4))(gi,0x40000,0,&r)<0)return false; Pad p; var ok=((delegate* unmanaged[Stdcall]<IntPtr,Pad*,byte>)V(r,22))(r,&p)!=0; ((delegate* unmanaged[Stdcall]<IntPtr,uint>)V(r,2))(r); pad=p; return ok; }
 // A program with the rights of the system: in the user's session, or as a service (session 0).
 [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr p,uint a,out IntPtr t);
 [DllImport("advapi32.dll",SetLastError=true)] static extern bool DuplicateTokenEx(IntPtr t,uint a,IntPtr s,int l,int k,out IntPtr n);
 [DllImport("advapi32.dll",SetLastError=true,CharSet=CharSet.Unicode)] static extern bool CreateProcessWithTokenW(IntPtr t,uint f,string? app,char[] cmd,uint c,IntPtr e,string? d,ref SI si,out PI pi);
 [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct SI{public int cb;public string? r,desk,title;public int x,y,w,h,cx,cy,fill,flags;public short show,cb2;public IntPtr r2,i,o,e;}
 [StructLayout(LayoutKind.Sequential)] struct PI{public IntPtr p,t;public int pid,tid;}
 static string AsSystem(string how,string file){ var exe=Path.Combine(AppContext.BaseDirectory,"GameA.exe"); var line=$"cmd /c \"\"{exe}\" gireader {how} > \"{file}\" 2>&1\"";
  if(how=="service"){ File.WriteAllText(@"C:\gi.cmd",$"\"{exe}\" gireader {how} > \"{file}\" 2>&1"); foreach(var a in new[]{"/create /f /tn gi /ru SYSTEM /sc once /st 00:00 /tr C:\\gi.cmd","/run /tn gi"}){ var q=Process.Start(new ProcessStartInfo("schtasks",a){UseShellExecute=false,RedirectStandardOutput=true})!; q.StandardOutput.ReadToEnd(); q.WaitForExit(); } return "started"; }
  Process.EnterDebugMode(); var me=Process.GetCurrentProcess().SessionId; var w=Process.GetProcessesByName("winlogon").First(z=>z.SessionId==me);
  if(!OpenProcessToken(w.Handle,0x000A|0x0001,out var t)||!DuplicateTokenEx(t,0x02000000,0,2,1,out var n))return "token "+Marshal.GetLastWin32Error();
  var si=new SI{cb=Marshal.SizeOf<SI>(),desk="winsta0\\default"}; return CreateProcessWithTokenW(n,0,null,(line+"\0").ToCharArray(),0x08000000,0,null,ref si,out _)?"started":"start "+Marshal.GetLastWin32Error(); }
 /// Another program, never in front: counts how often the A button goes down on each way.
 [DllImport("user32.dll")] static extern bool GetCursorPos(out P p); [StructLayout(LayoutKind.Sequential)] struct P{public int X,Y;}
 /// Sidebar's own Desktop Mode, as it is in the program.
 static void Cursor(bool focus){ DriverPad.CountsAsReal=_=>true; using var pf=focus?new PadFocus{KeysPass=true,Wanted=true,Game=()=>Native.PidOf(Native.GetForegroundWindow())}:null; using var c=new GamepadCursor(); c.On=true; var way=0L; GetCursorPos(out var was); var sw=Stopwatch.StartNew(); while(sw.ElapsedMilliseconds<12000){ Thread.Sleep(10); GetCursorPos(out var p); way+=Math.Abs(p.X-was.X)+Math.Abs(p.Y-was.Y); was=p; } var seen=PadSources.TakeSeen(); Console.WriteLine($"READ DESKTOP MODE (Xbox mode {XboxMode.Active}): the pointer moved {way} pixels; {seen}"); }
 public static void Reader(string how){ if(how.StartsWith("cursor")){Cursor(how=="cursorfocus");return;}
  RealPad.Always=true; HidPad.Always=true; DriverPad.CountsAsReal=_=>true;
  var hr=GameInputCreate(out var gi); if(how=="policy"&&hr>=0)((delegate* unmanaged[Stdcall]<IntPtr,uint,void>)V(gi,21))(gi,0x40);
  if(how=="frontlate")Thread.Sleep(7000); if(how.StartsWith("front")){ var rdy=new ManualResetEvent(false); var th=new Thread(()=>{ var w=new Window{Title="reader",Width=2,Height=2,Left=0,Top=0,WindowStyle=WindowStyle.None,ShowInTaskbar=false,Topmost=true}; w.Loaded+=(_,_)=>{ var h=new System.Windows.Interop.WindowInteropHelper(w).Handle; FseTest.Keys(0x12); SetForegroundWindow(h); w.Activate(); rdy.Set(); }; w.ShowDialog(); }){IsBackground=true}; th.SetApartmentState(ApartmentState.STA); th.Start(); rdy.WaitOne(); }
  PadFocus? focus=null; if(how=="focus")focus=new PadFocus{Always=true,Wanted=true,Game=()=>Native.PidOf(Native.GetForegroundWindow())};
  bool x0=false,g0=false,d0=false; int dr=0; int x=0,g=0,gany=0; var sw=Stopwatch.StartNew(); PadSources.Read();
  while(sw.ElapsedMilliseconds<12000){ PadSources.Read();
   var xd=false; for(uint k=0;k<4;k++)if(Native.XInputGetState(k,out var s)==0&&(s.Gamepad.wButtons&0x1000)!=0)xd=true; if(xd&&!x0)x++; x0=xd;
   var dd=false; for(uint k=0;k<4;k++)if(DriverPad.Read(k,out var q)==0&&(q.Gamepad.wButtons&0x1000)!=0)dd=true; if(dd&&!d0)dr++; d0=dd;
   if(hr>=0&&Gi(gi,out var p)){ gany++; var d=(p.Buttons&4)!=0; if(d&&!g0)g++; g0=d; } Thread.Sleep(4); }
  Console.WriteLine($"READ {how}: (user {Environment.UserName}, session {Process.GetCurrentProcess().SessionId}) A down driver {dr}, XInput {x}, GameInput {g} (readings {gany}); Sidebar's ways {PadSources.TakeSeen()}");
 }
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h,System.Text.StringBuilder s,int n); [DllImport("user32.dll")] static extern bool EnumWindows(EP p,IntPtr l); delegate bool EP(IntPtr h,IntPtr l); [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h); [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y); [DllImport("user32.dll")] static extern void mouse_event(uint f,int x,int y,int d,IntPtr e); [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
 [ComImport,Guid("37c994e7-432b-4834-a2f7-dce1f13b834b"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface ITip{ void Toggle(IntPtr h); }
 [ComImport,Guid("5752238B-24F0-495A-82F1-2FD593056796"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IPane{ [PreserveSig]int Advise(IntPtr w,IntPtr h,out int c); [PreserveSig]int AdviseHwnd(IntPtr w,IntPtr h,out int c); [PreserveSig]int Unadvise(int c); [PreserveSig]int Location(out R r); }
 [StructLayout(LayoutKind.Sequential)] struct R{public int L,T,Rt,B;}
 [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
 static R Keyboard(){ try{ var o=(IPane)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72"))!)!; o.Location(out var r); return r; }catch(Exception e){ I("pane "+e.Message); return default; } }
 static bool Out(R r)=>r.B-r.T>50;
 static void ShowKeyboard(){ try{ if(Out(Keyboard()))return; Process.Start(new ProcessStartInfo(@"C:\Program Files\Common Files\microsoft shared\ink\TabTip.exe"){UseShellExecute=true}); Thread.Sleep(2500); if(Out(Keyboard()))return; ((ITip)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("4ce576fa-83dc-4F88-951c-9d0782b4e376"))!)!).Toggle(GetDesktopWindow()); Thread.Sleep(2500); }catch(Exception e){I("keyboard "+e.Message);} }
 static string Title(IntPtr h){ var b=new System.Text.StringBuilder(300); GetWindowTextW(h,b,300); return b.ToString(); }
 static int Windows(string proc){ var n=0; EnumWindows((h,_)=>{ if(IsWindowVisible(h)&&Path.GetFileNameWithoutExtension(Native.GetProcessPath(Native.PidOf(h))??"").Equals(proc,StringComparison.OrdinalIgnoreCase))n++; return true; },0); return n; }
 static void Click(int x,int y){ SetCursorPos(x,y); Thread.Sleep(200); mouse_event(2,0,0,0,0); Thread.Sleep(60); mouse_event(4,0,0,0,0); }
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindowW(string c,string? n);
 /// Parts of Windows that never get the focus back.
 public static void Shell(){ var tray=FindWindowW("Shell_TrayWnd",null); Console.WriteLine($"T {(tray!=0&&Native.IsShellSurface(tray)?"ok ":"BAD")} shell: the taskbar counts"); FseTest.Keys(0x5B,0x53); Thread.Sleep(3500); var f=Native.GetForegroundWindow(); var n=Path.GetFileName(Native.GetProcessPath(Native.PidOf(f))??""); I("shell: in front "+n+" "+Native.IsShellSurface(f)); FseTest.Keys(0x1B); Thread.Sleep(800); FseTest.Keys(0x1B); Thread.Sleep(800); }
 public static void Run(){ try{
  using var c=new ViGEmClient(); IXbox360Controller? pad=null; GipPad? gip=null;
  void Set(bool a,short rx){ if(gip!=null)gip.Set(a,rx); if(pad!=null){pad.SetButtonState(Xbox360Button.A,a);pad.SetAxisValue(Xbox360Axis.RightThumbX,rx);pad.SubmitReport();} }
  void Round(string n,string how){ var sys=how is "system" or "service"; var file=$@"C:\gi-{Guid.NewGuid():N}.txt"; Process? p=null;
   if(sys)I(n+" "+how+": "+AsSystem(how,file)); else p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"gireader "+how){RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!; Thread.Sleep(5000);
   var fronts=new List<string>(); for(var i=0;i<20;i++){ var push=how.StartsWith("cursor"); Set(!push&&i%2==0,push?(short)(i%4<2?26000:-26000):(short)0); Thread.Sleep(200); var f=Native.GetForegroundWindow(); fronts.Add(f==0?"nobody":Path.GetFileName(Native.GetProcessPath(Native.PidOf(f))??"?")+" "+Native.ClassOf(f)); }
   string o; if(p!=null){o=p.StandardOutput.ReadToEnd(); p.WaitForExit();} else { Thread.Sleep(7000); try{using var fs=new StreamReader(new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite)); o=fs.ReadToEnd();}catch(Exception ex){o="READ "+ex.Message;} if(!o.Contains("READ"))o="READ nothing: "+o.Replace("\n"," "); } foreach(var l in o.Split('\n'))if(l.StartsWith("READ"))I(n+", "+l.Trim()[5..]); Set(false,0); I(n+": in front "+string.Join(", ",fronts.GroupBy(x=>x).Select(g=>g.Count()+"x "+g.Key))); }
  void Close(){ FseTest.Keys(0x1B); Thread.Sleep(1500); FseTest.Keys(0x1B); Thread.Sleep(1500); }
  void Search(){ FseTest.Keys(0x5B,0x53); Thread.Sleep(4000); }
  void Settings(){ Process.Start(new ProcessStartInfo("ms-settings:gaming-gamebar"){UseShellExecute=true}); Thread.Sleep(6000); }
  void Clean(){ foreach(var n in new[]{"WWAHost","SearchHost","StartMenuExperienceHost"})foreach(var q in Process.GetProcessesByName(n))try{q.Kill();}catch{} Thread.Sleep(2500); }
  RealPad.Always=true; HidPad.Always=true; DriverPad.CountsAsReal=_=>true; Process.EnterDebugMode();
  pad=c.CreateXbox360Controller(); pad.AutoSubmitReport=false; pad.Connect(); Thread.Sleep(4000); PadSources.Read(); Thread.Sleep(3000);
  string F(){ var f=Native.GetForegroundWindow(); return f==0?"nobody":Path.GetFileName(Native.GetProcessPath(Native.PidOf(f))??"?")+" "+Native.ClassOf(f); }
  bool Hits(string n){ PadSources.TakeSeen(); for(var i=0;i<5;i++){ Set(true,0); for(var j=0;j<20;j++){PadSources.Read();Thread.Sleep(5);} Set(false,0); for(var j=0;j<20;j++){PadSources.Read();Thread.Sleep(5);} } var t=PadSources.TakeSeen(); I($"{n}: {t} | in front {F()}"); return t.EndsWith("GameInput 0")==false; }
  int Kill(string n){ var k=0; foreach(var q in Process.GetProcessesByName(n))try{q.Kill();k++;}catch(Exception e){I("kill "+n+" "+e.Message);} return k; }
  void Suspects(string n){ foreach(var x in new[]{"WWAHost","SearchHost","StartMenuExperienceHost","TextInputHost","ShellExperienceHost","ShellHost","GameBar","GameBarFTServer","GameBarPresenceWriter","WidgetBoard","Widgets","WidgetService","XboxPcApp","XboxPcTray","LockApp","SystemSettings","ApplicationFrameHost","RuntimeBroker","explorer"}){ var k=Kill(x); if(k==0)continue; Thread.Sleep(3000); if(Hits($"{n}: {k}x {x} ended")){ I("=== "+n+": ALIVE AGAIN AFTER "+x); return; } } I("=== "+n+": nothing brought it back; running: "+string.Join(" ",Process.GetProcesses().Where(q=>q.SessionId==Process.GetCurrentProcess().SessionId).Select(q=>q.ProcessName).Distinct())); }
  int Cloaked(IntPtr h){ DwmGetWindowAttribute(h,14,out var v,4); return v; }
  Kill("WWAHost"); Thread.Sleep(2000); Process.Start("notepad.exe"); Thread.Sleep(5000); for(var i=0;i<5&&!F().Contains("otepad");i++){ foreach(var q in Process.GetProcessesByName("notepad"))if(q.MainWindowHandle!=0){FseTest.Keys(0x12);SetForegroundWindow(q.MainWindowHandle);} Thread.Sleep(1500); }
  { I("before: "+F()); var late=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"gireader frontlate"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true})!; new Thread(()=>FocusKeeper.Watch(late,"test",TimeSpan.FromSeconds(16))){IsBackground=true}.Start(); Thread.Sleep(2000); Search(); var seq=new List<string>(); for(var i=0;i<120;i++){ var f=F(); if(seq.Count==0||seq[^1]!=f)seq.Add(f); Thread.Sleep(60);} I("SEARCH, THEN A HELPER TAKES THE FOCUS (must not end at SearchHost): "+string.Join(" > ",seq)); late.WaitForExit(20000); FseTest.Keys(0x1B); Thread.Sleep(1500); }
  var on=FseTest.Enter(); Thread.Sleep(3000); I("XBOX MODE "+on); Hits("Xbox mode, control");
  void Front(string f,string a,string proc){ if(f!="")try{ Process.Start(new ProcessStartInfo(f,a){UseShellExecute=true}); }catch(Exception e){I(f+": "+e.Message);} Thread.Sleep(6000);
   for(var t=0;t<6&&!F().StartsWith(proc,StringComparison.OrdinalIgnoreCase);t++){ foreach(var q in Process.GetProcessesByName(proc))if(q.MainWindowHandle!=0){ FseTest.Keys(0x12); SetForegroundWindow(q.MainWindowHandle); } Thread.Sleep(1500); } }
  using(var k=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\TabletTip\1.7")){ k.SetValue("EnableDesktopModeAutoInvoke",1); k.SetValue("TouchKeyboardTapInvoke",2); k.SetValue("TipbandDesiredVisibility",1); }
  File.WriteAllText(@"C:\t.html","<title>page</title><body style='margin:0;font-size:30px'><input id=i style='position:fixed;left:0;top:0;width:100vw;height:35vh' oninput=\"T()\"><select id=s style='position:fixed;left:0;top:35vh;width:100vw;height:30vh' onchange=\"T()\"><option>one<option>two<option>three</select><button style='position:fixed;left:0;top:65vh;width:100vw;height:35vh' onclick=\"c++;T()\">click</button><script>c=0;function T(){document.title='typed['+i.value+'] chosen['+s.value+'] clicks['+c+']'}</script>");
  Kill("WWAHost"); Front("msedge.exe","--no-first-run --app=file:///C:/t.html","msedge");
  foreach(var how in new[]{"cursor","cursorfocus"}){ Front("","","msedge"); var w=Native.GetForegroundWindow(); I($"---- {how}, in front {F()}, {Title(w)}"); int X=GetSystemMetrics(0)/2,Y=GetSystemMetrics(1);
   var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"gireader "+how){RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!; Thread.Sleep(3500);
   Click(X,Y*25/100); Thread.Sleep(700); foreach(var k in new byte[]{0x41,0x42,0x43}){FseTest.Keys(k);} Thread.Sleep(300); I("after typing abc at once: "+Title(w)); Thread.Sleep(2200); FseTest.Keys(0x44); Thread.Sleep(80); FseTest.Keys(0x45); Thread.Sleep(400); I("after a pause and de: "+Title(w));
   Click(X,Y*80/100); Thread.Sleep(500); Click(X,Y*80/100); Thread.Sleep(500); I("after two clicks on the button: "+Title(w)); var n0=Windows("msedge"); Click(X,Y*50/100); Thread.Sleep(1200); I($"menu: windows of the browser {n0} -> {Windows("msedge")} (one more = the menu stays open), in front {F()}"); FseTest.Keys(0x28); FseTest.Keys(0x0D); Thread.Sleep(600); I("menu with keys: "+Title(w));
   var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); Thread.Sleep(500); FseTest.Keys(0x46); Thread.Sleep(500); I("afterwards: "+Title(w));
   Front("","","msedge"); Round("XBOX MODE, page",how); }
  // The on-screen keyboard of Windows, clicked with the mouse: without Sidebar's focus and with it.
  foreach(var how in new[]{"cursor","cursorfocus"}){ Front("","","msedge"); var w=Native.GetForegroundWindow(); int W=GetSystemMetrics(0),H=GetSystemMetrics(1); Click(W/2,H*20/100); Thread.Sleep(800); ShowKeyboard(); var r=Keyboard(); I($"==== on-screen keyboard, {how}: at {r.L},{r.T},{r.Rt},{r.B} of {W}x{H}, in front {F()}"); if(!Out(r)){ FseTest.Shot("kb"); continue; }
   var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"gireader "+how){RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!; Thread.Sleep(4000); I($"after 4 s: keyboard still out {Out(Keyboard())}, in front {F()}, {Title(w)}");
   for(var i=0;i<4;i++){ Click(r.L+(r.Rt-r.L)*(20+i*10)/100,r.T+(r.B-r.T)*45/100); Thread.Sleep(400); for(var j=0;j<4;j++){Set(true,0);Thread.Sleep(90);Set(false,0);Thread.Sleep(90);} } I("16 presses of A, each 0.4 to 1.1 s after a key of the on-screen keyboard (XInput = came past the block)"); Thread.Sleep(400); I($"four keys clicked: {Title(w)}, keyboard out {Out(Keyboard())}, in front {F()}"); var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); foreach(var l in o.Split('\n'))if(l.StartsWith("READ"))I(l.Trim()); Thread.Sleep(500); }
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
