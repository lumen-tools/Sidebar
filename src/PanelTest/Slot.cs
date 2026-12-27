using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Does another program that reads controllers (Steam, Explorer) take the first slot from the virtual controller again?
static class SlotTest {
 static void I(string s)=>Console.WriteLine("T "+s);
 public static void Poll(){ var end=Environment.TickCount64+120000; while(Environment.TickCount64<end){ for(uint k=0;k<4;k++)Native.XInputGetState(k,out _); Thread.Sleep(8);} }
 static Process Poller(string exe){ File.Copy(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),Path.Combine(AppContext.BaseDirectory,exe),true); return Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,exe),"slotpoll"){UseShellExecute=false})!; }
 static string New(){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" ",o.Split('\n').Where(l=>l.StartsWith("READ")&&!l.Contains("sony")).Select(l=>{var q=l.Trim().Split(' ');return q[^1]=="22222"?"VIRTUAL":q[^1]=="11111"?"real":"-";})); }
 static int Led(string path){ var m=typeof(DriverPad).GetMethod("Open",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!; using var h=(SafeFileHandle?)m.Invoke(null,new object[]{path}); if(h==null)return -9; var v=(ushort)typeof(DriverPad).GetMethod("VersionOf",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{h})!; return (int)typeof(DriverPad).GetMethod("PlaceOf",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{h,v})!+1; }
 static void Lit(string path,int slot){ var f=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static; using var h=(SafeFileHandle?)typeof(DriverPad).GetMethod("Open",f)!.Invoke(null,new object[]{path}); typeof(DriverPad).GetMethod("Light",f)!.Invoke(null,new object[]{h!,slot}); }
 public static void Run(){ try{ var res=new SortedDictionary<string,int[]>();
  using var rc=new ViGEmClient();
  foreach(var number in new[]{1,2,3}) foreach(var pollers in new[]{0,2}) for(var round=0;round<4;round++) foreach(var fix in new[]{false,true}){
   var ps=new List<Process>(); for(var i=0;i<pollers;i++)ps.Add(Poller($"Poll{i}.exe")); Thread.Sleep(700);
   string? id=null; DriverPad.CountsAsReal=d=>d.InstanceId==id; var b0=DriverPad.AllPaths();
   var r=rc.CreateXbox360Controller(); r.AutoSubmitReport=false; r.Connect(); string? rp=null; for(var i=0;i<400&&rp==null;i++){rp=DriverPad.AllPaths().Except(b0).FirstOrDefault();Thread.Sleep(5);}
   Thread.Sleep(900); Lit(rp!,number-1); id=PnPDevice.GetDeviceByInterfaceId(rp!).InstanceId; DriverPad.LookNow();
   var place=-1; for(var i=0;i<400&&place<0;i++){ for(uint k=0;k<4;k++)if(DriverPad.Read(k,out _)==0)place=(int)k; Thread.Sleep(5);}
   VirtualPad.Half=i=>i<1; var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false);
   var slot=fix?DriverPad.FreeSlot([]):place; var ok=DriverPad.GiveSlot(v.Path!,slot,place); v.Pad.SetAxisValue(Xbox360Axis.LeftThumbX,22222); v.Pad.SubmitReport();
   var back=0; for(var i=0;i<12;i++){ if(DriverPad.KeepSlot(v.Path!,slot,place))back++; Thread.Sleep(250);} 
   foreach(var p in ps)try{p.Kill();p.WaitForExit();}catch{} r.Disconnect(); Thread.Sleep(700); var a=New(); var good=a.StartsWith("VIRTUAL");
   var key=(fix?"NEW":"572")+$" real one is number {number}"; if(!res.TryGetValue(key,out var n))res[key]=n=new int[2]; n[1]++; if(good)n[0]++;
   I($"{key}, {pollers} readers, {round}: Sidebar's place {place+1}, set {ok}, put back {back}x; new game [{a}]{(good?"":"   <== FIRST SLOT EMPTY")}");
   v.Dispose(); Thread.Sleep(800); }
  // Two players: each its own slot, and the first one free again after unplugging.
  VirtualPad.Half=null; I("free slots: "+string.Join(" ",DriverPad.FreeSlot([]),DriverPad.FreeSlot([0]),DriverPad.FreeSlot([1]),DriverPad.FreeSlot([0,1]))+" (wanted 0 1 0 2)");
  foreach(var kv in res)I($"DONE {kv.Key}: first slot right {kv.Value[0]} of {kv.Value[1]}");
 }catch(Exception e){I("EXC "+e);} } }
