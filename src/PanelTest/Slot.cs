using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Does another program that reads controllers (Steam, Explorer) take the first slot from the virtual controller again?
static class SlotTest {
 static void I(string s)=>Console.WriteLine("T "+s);
 public static void Poll(){ var end=Environment.TickCount64+120000; while(Environment.TickCount64<end){ for(uint k=0;k<4;k++)Native.XInputGetState(k,out _); Thread.Sleep(8);} }
 static Process Poller(string exe){ File.Copy(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),Path.Combine(AppContext.BaseDirectory,exe),true); return Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,exe),"slotpoll"){UseShellExecute=false})!; }
 static string New(){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" ",o.Split('\n').Where(l=>l.StartsWith("READ")&&!l.Contains("sony")).Select(l=>{var q=l.Trim().Split(' ');return q[^1]=="22222"?"VIRTUAL":q[^1]=="11111"?"real":"-";})); }
 static int Led(string path){ var m=typeof(DriverPad).GetMethod("Open",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!; using var h=(SafeFileHandle?)m.Invoke(null,new object[]{path}); if(h==null)return -9; var v=(ushort)typeof(DriverPad).GetMethod("VersionOf",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{h})!; return (int)typeof(DriverPad).GetMethod("PlaceOf",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{h,v})!+1; }
 public static void Run(){ try{ var lost=0; var runs=0;
  using var rc=new ViGEmClient();
  foreach(var pollers in new[]{0,1,3}) foreach(var c in new[]{"at once","half, then again","busy Windows"}) for(var round=0;round<4;round++){
   var ps=new List<Process>(); for(var i=0;i<pollers;i++)ps.Add(Poller($"Poll{i}.exe")); if(pollers>0)Thread.Sleep(900);
   string? id=null; DriverPad.CountsAsReal=d=>d.InstanceId==id; var b0=DriverPad.AllPaths();
   var r=rc.CreateXbox360Controller(); r.AutoSubmitReport=false; var t=new Thread(()=>{try{r.Connect();}catch{}}); t.Start(); string? rp=null; for(var i=0;i<400&&rp==null;i++){rp=DriverPad.AllPaths().Except(b0).FirstOrDefault();Thread.Sleep(5);} id=PnPDevice.GetDeviceByInterfaceId(rp!).InstanceId; DriverPad.LookNow();
   for(var i=0;i<400&&DriverPad.Read(0,out _)!=0;i++)Thread.Sleep(5);
   VirtualPad.Half=c.StartsWith("half")?i=>i<1:null; var stop=false; var busy=new List<Thread>(); if(c.StartsWith("busy"))for(var i=0;i<Environment.ProcessorCount*2;i++){var b=new Thread(()=>{while(!Volatile.Read(ref stop))Thread.SpinWait(5000);}){IsBackground=true,Priority=ThreadPriority.AboveNormal};b.Start();busy.Add(b);}
   var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false); var ok=DriverPad.GivePlace(v.Path!,0); var l0=Led(v.Path!);
   t.Join(); r.SetAxisValue(Xbox360Axis.LeftThumbX,11111); r.SubmitReport(); v.Pad.SetAxisValue(Xbox360Axis.LeftThumbX,22222); v.Pad.SubmitReport();
   var leds=new List<string>(); for(var i=0;i<30;i++){ leds.Add(Led(v.Path!)+"/"+Led(rp!)); Thread.Sleep(100);} var a=New(); Thread.Sleep(2500); stop=true; var z=New(); runs++; var bad=!z.StartsWith("VIRTUAL")||!a.StartsWith("VIRTUAL"); if(bad)lost++;
   var short_=new List<string>(); foreach(var l in leds)if(short_.Count==0||short_[^1]!=l)short_.Add(l);
   I($"{pollers} readers, {c}, {round}: set {ok}, light virtual/real {string.Join(" > ",short_)}; new game [{a}] later [{z}]{(bad?"   <== LOST":"")}");
   v.Dispose(); r.Disconnect(); foreach(var p in ps)try{p.Kill();p.WaitForExit();}catch{} Thread.Sleep(1000); }
  I($"DONE slots: lost {lost} of {runs}");
 }catch(Exception e){I("EXC "+e);} } }
