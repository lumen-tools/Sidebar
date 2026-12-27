using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Does another program that reads controllers (Steam, Explorer) take the first slot from the virtual controller again?
static class SlotTest {
 static void I(string s)=>Console.WriteLine("T "+s);
 public static void Poll(){ var end=Environment.TickCount64+120000; while(Environment.TickCount64<end){ for(uint k=0;k<4;k++)Native.XInputGetState(k,out _); Thread.Sleep(8);} }
 static Process Poller(string exe){ File.Copy(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),Path.Combine(AppContext.BaseDirectory,exe),true); return Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,exe),"slotpoll"){UseShellExecute=false})!; }
 static string New(){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" ",o.Split('\n').Where(l=>l.StartsWith("READ")&&!l.Contains("sony")).Select(l=>{var q=l.Trim().Split(' ');return q[^1]=="22222"?"VIRTUAL":q[^1]=="11111"?"real":"-";})); }
 public static void Run(){ try{
  using var rc=new ViGEmClient();
  foreach(var c in new[]{"nobody reads","one reads since before the real one came","one reads since before the virtual one came","one starts after the virtual one"}) for(var round=0;round<3;round++){
   Process? p=null; if(c.Contains("before the real"))p=Poller("PollA.exe"); Thread.Sleep(800);
   var r=rc.CreateXbox360Controller(); r.AutoSubmitReport=false; var b0=DriverPad.AllPaths(); r.Connect(); string? rp=null; for(var i=0;i<60&&rp==null;i++){rp=DriverPad.AllPaths().Except(b0).FirstOrDefault();Thread.Sleep(50);} var id=PnPDevice.GetDeviceByInterfaceId(rp!).InstanceId; DriverPad.CountsAsReal=d=>d.InstanceId==id; DriverPad.LookNow(); r.SetAxisValue(Xbox360Axis.LeftThumbX,11111); r.SubmitReport();
   for(var i=0;i<60&&DriverPad.Read(0,out _)!=0;i++)Thread.Sleep(50); Thread.Sleep(600);
   if(c.Contains("before the virtual"))p=Poller("PollB.exe"); Thread.Sleep(1200);
   var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false); var ok=DriverPad.GivePlace(v.Path!,0); v.Pad.SetAxisValue(Xbox360Axis.LeftThumbX,22222); v.Pad.SubmitReport(); var a=New();
   if(c.Contains("starts after"))p=Poller("PollC.exe"); Thread.Sleep(3500); var z=New();
   I($"{c}, round {round}: set {ok}; a new game sees [{a}], 3.5 s later [{z}]{(z.StartsWith("VIRTUAL")?"":"   <== the first slot is LOST")}");
   v.Dispose(); r.Disconnect(); try{p?.Kill();p?.WaitForExit();}catch{} Thread.Sleep(1200); }
  I("DONE slots");
 }catch(Exception e){I("EXC "+e);} } }
