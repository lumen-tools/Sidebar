using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Does another program that reads controllers (Steam, Explorer) take the first slot from the virtual controller again?
static class SlotTest {
 static void I(string s)=>Console.WriteLine("T "+s);
 public static void Poll(){ var end=Environment.TickCount64+120000; while(Environment.TickCount64<end){ for(uint k=0;k<4;k++)Native.XInputGetState(k,out _); Thread.Sleep(8);} }
 static Process Poller(string exe){ File.Copy(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),Path.Combine(AppContext.BaseDirectory,exe),true); return Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,exe),"slotpoll"){UseShellExecute=false})!; }
 static string New(){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" ",o.Split('\n').Where(l=>l.StartsWith("READ")&&!l.Contains("sony")).Select(l=>{var q=l.Trim().Split(' ');return q[^1]=="22222"?"VIRTUAL":q[^1]=="11111"?"real":"-";})); }
 static int Led(string path){ var m=typeof(DriverPad).GetMethod("Open",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!; using var h=(SafeFileHandle?)m.Invoke(null,new object[]{path}); if(h==null)return -9; var v=(ushort)typeof(DriverPad).GetMethod("VersionOf",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{h})!; return (int)typeof(DriverPad).GetMethod("PlaceOf",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{h,v})!+1; }
 public static void Run(){ try{ var res=new Dictionary<string,int[]>();
  using var rc=new ViGEmClient();
  foreach(var pollers in new[]{1,3}) foreach(var c in new[]{"half, then again","at once"}) for(var round=0;round<6;round++) foreach(var keep in new[]{false,true}){
   var ps=new List<Process>(); for(var i=0;i<pollers;i++)ps.Add(Poller($"Poll{i}.exe")); Thread.Sleep(900);
   string? id=null; DriverPad.CountsAsReal=d=>d.InstanceId==id; var b0=DriverPad.AllPaths();
   var r=rc.CreateXbox360Controller(); r.AutoSubmitReport=false; var t=new Thread(()=>{try{r.Connect();}catch{}}); t.Start(); string? rp=null; for(var i=0;i<400&&rp==null;i++){rp=DriverPad.AllPaths().Except(b0).FirstOrDefault();Thread.Sleep(5);} id=PnPDevice.GetDeviceByInterfaceId(rp!).InstanceId; DriverPad.LookNow();
   for(var i=0;i<400&&DriverPad.Read(0,out _)!=0;i++)Thread.Sleep(5);
   VirtualPad.Half=c.StartsWith("half")?i=>i<1:null;
   var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false); var ok=DriverPad.GivePlace(v.Path!,0); t.Join(); v.Pad.SetAxisValue(Xbox360Axis.LeftThumbX,22222); v.Pad.SubmitReport();
   var back=0; var leds=new List<string>(); for(var i=0;i<16;i++){ var l=Led(v.Path!)+""; if(leds.Count==0||leds[^1]!=l)leds.Add(l); if(keep&&DriverPad.KeepPlace(v.Path!,0))back++; Thread.Sleep(250);} leds.Add("end "+Led(v.Path!));
   // The game starts now, and cannot see the real one (hidden on the user's PC, unplugged here).
   foreach(var p in ps)try{p.Kill();p.WaitForExit();}catch{} r.Disconnect(); Thread.Sleep(700); var a=New(); var good=a.StartsWith("VIRTUAL");
   var k=keep?"NEW":"OLD (571)"; if(!res.TryGetValue(k,out var n))res[k]=n=new int[2]; n[1]++; if(good)n[0]++;
   I($"{k}, {pollers} readers, {c}, {round}: light {string.Join(" > ",leds)}, put back {back}x; new game [{a}]{(good?"":"   <== FIRST SLOT EMPTY")}");
   v.Dispose(); Thread.Sleep(900); }
  foreach(var kv in res)I($"DONE {kv.Key}: first slot right {kv.Value[0]} of {kv.Value[1]}");
 }catch(Exception e){I("EXC "+e);} } }
