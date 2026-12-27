using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using System.Windows; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Which ways bring a controller to a program that is not in front, on the desktop and in Xbox mode?
static unsafe class GiTest {
 static void I(string s)=>Console.WriteLine("T     "+s);
 [DllImport("gameinput.dll")] static extern int GameInputCreate(out IntPtr gi);
 [StructLayout(LayoutKind.Sequential)] struct Pad{public uint Buttons;public float LT,RT,LX,LY,RX,RY;}
 static IntPtr V(IntPtr o,int i)=>(*(IntPtr**)o)[i];
 static bool Gi(IntPtr gi,out Pad pad){ pad=default; IntPtr r; if(((delegate* unmanaged[Stdcall]<IntPtr,uint,IntPtr,IntPtr*,int>)V(gi,4))(gi,0x40000,0,&r)<0)return false; Pad p; var ok=((delegate* unmanaged[Stdcall]<IntPtr,Pad*,byte>)V(r,22))(r,&p)!=0; ((delegate* unmanaged[Stdcall]<IntPtr,uint>)V(r,2))(r); pad=p; return ok; }
 /// Another program, never in front: counts how often the A button goes down on each way.
 public static void Reader(){
  RealPad.Always=true; HidPad.Always=true; DriverPad.CountsAsReal=_=>true;
  var hr=GameInputCreate(out var gi); Console.WriteLine($"READ gameinput create 0x{hr:X8}");
  bool x0=false,g0=false; int x=0,g=0,gany=0; var sw=Stopwatch.StartNew(); PadSources.Read();
  while(sw.ElapsedMilliseconds<12000){ PadSources.Read();
   var xd=false; for(uint k=0;k<4;k++)if(Native.XInputGetState(k,out var s)==0&&(s.Gamepad.wButtons&0x1000)!=0)xd=true; if(xd&&!x0)x++; x0=xd;
   if(hr>=0&&Gi(gi,out var p)){ gany++; var d=(p.Buttons&4)!=0; if(d&&!g0)g++; g0=d; } Thread.Sleep(4); }
  Console.WriteLine($"READ Xbox mode {XboxMode.Active}: A down XInput {x}, GameInput {g} (readings {gany}); Sidebar's ways {PadSources.TakeSeen()}");
 }
 public static void Run(){ try{
  using var c=new ViGEmClient(); var pad=c.CreateXbox360Controller(); pad.AutoSubmitReport=false; pad.Connect(); Thread.Sleep(4000);
  void Round(string n){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"gireader"){RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!; Thread.Sleep(5000);
   var fronts=new HashSet<string>(); for(var i=0;i<20;i++){ pad.SetButtonState(Xbox360Button.A,i%2==0); pad.SubmitReport(); Thread.Sleep(200); var f=Native.GetForegroundWindow(); fronts.Add((f==0?"nobody":Path.GetFileName(Native.GetProcessPath(Native.PidOf(f))??"?"))+(Native.PidOf(f)==p.Id?" THE READER":"")); }
   var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); foreach(var l in o.Split('\n'))if(l.StartsWith("READ"))I(n+": "+l.Trim()[5..]); I(n+": pressed 10 times, in front: "+string.Join(", ",fronts)); }
  void Window(string n){ var ok=new ManualResetEvent(false); Window? w=null; var t=new Thread(()=>{ w=new Window{Title="front",WindowState=WindowState.Maximized,Topmost=true}; w.Loaded+=(_,_)=>{w.Activate();ok.Set();}; w.ShowDialog(); }); t.SetApartmentState(ApartmentState.STA); t.Start(); ok.WaitOne(); Thread.Sleep(1500); Round(n+", another window in front"); w!.Dispatcher.Invoke(w.Close); }
  Round("desktop"); Window("desktop");
  I("XBOX MODE "+FseTest.Enter()); Thread.Sleep(3000);
  Round("Xbox mode"); Window("Xbox mode"); Round("Xbox mode again");
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
