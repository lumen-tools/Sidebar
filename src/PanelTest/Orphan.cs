using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; using Nefarius.Utilities.DeviceManagement.PnP;
namespace Sidebar;
/// ViGEmBus itself: what stays in Windows when the connection is closed before the virtual controller is there.
static class OrphanTest {
 static readonly Guid Bus=new("96E42B22-F5E9-42F8-B043-ED0F932F014F");
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern SafeFileHandle CreateFileW(string n,uint a,uint s,IntPtr p,uint c,uint f,IntPtr t);
 [DllImport("kernel32.dll",SetLastError=true)] static extern bool DeviceIoControl(SafeFileHandle d,uint c,byte[] i,int n,byte[]? o,int m,out int g,IntPtr v);
 static void I(string s){Console.WriteLine("T "+s);Console.Out.Flush();}
 static SafeFileHandle Open(){ Devcon.FindByInterfaceGuid(Bus,out string path,out _,0); return CreateFileW(path,0xC0000000,3,IntPtr.Zero,3,0x80,IntPtr.Zero); }
 static bool Plug(SafeFileHandle h,uint serial){ var b=new byte[16]; BitConverter.GetBytes(16u).CopyTo(b,0); BitConverter.GetBytes(serial).CopyTo(b,4); return DeviceIoControl(h,0x2AA004,b,16,null,0,out _,IntPtr.Zero); }
 static int N()=>DriverPad.AllPaths().Count;
 static uint _serial=1;
 public static void Run(){ try{
  I("before: "+N());
  foreach(var ms in new[]{0,0,5,20,50,100,250,1000}){ var before=N(); uint s=_serial; var h=Open(); while(!Plug(h,s)&&s<16)s++; Thread.Sleep(ms); var there=N()-before; h.Dispose(); Thread.Sleep(4000); var left=N()-before; I($"closed {ms} ms after plugging in (it was {(there>0?"there":"NOT there yet")}): {left} left behind{(left>0?"   <== GHOST":"")}"); }
  var ghosts=N(); I($"ghosts now: {ghosts}");
  for(var i=0;i<8;i++){ var before=DriverPad.AllPaths(); uint s=1; var h=Open(); while(!Plug(h,s)&&s<16)s++; var sw=Stopwatch.StartNew(); while(sw.ElapsedMilliseconds<15000&&!DriverPad.AllPaths().Except(before).Any())Thread.Sleep(10); var t=sw.ElapsedMilliseconds; h.Dispose(); Thread.Sleep(3000); var left=N()-before.Count; I($"NEW closed only when it is there ({t} ms): {left} left behind{(left>0?"   <== GHOST":"")}"); }
  // Cleaning up what an earlier build left: the bus itself switched off and on.
  if(N()>0){ Devcon.FindByInterfaceGuid(Bus,out PnPDevice bus,0); I("bus "+bus.InstanceId); bus.Disable(); Thread.Sleep(1500); var off=N(); bus.Enable(); Thread.Sleep(3000); I($"bus switched off and on: {off} while off, {N()} after"); var h=Open(); I("bus answers: "+Plug(h,1)); Thread.Sleep(2000); I("a new one: "+N()); h.Dispose(); Thread.Sleep(2500); I("DONE orphans, left at the end: "+N()); }
 }catch(Exception e){I("EXC "+e);} } }
