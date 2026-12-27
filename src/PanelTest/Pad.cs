using System.Diagnostics; using System.Runtime.InteropServices; using Nefarius.Drivers.HidHide; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// Two virtual controllers: A plays the real one, B is Sidebar's.
static class PadTest {
 static void T(string n,bool v,string x="")=>Console.WriteLine($"T {(v?"ok ":"BAD")} {n} {x}"); static void I(string s)=>Console.WriteLine("T     "+s);
 public static void Reader(){ for(var i=0u;i<4;i++){ var r=Native.XInputGetState(i,out var s); Console.WriteLine($"READ {i} {(r==0?$"{s.Gamepad.wButtons:X4} {s.Gamepad.sThumbLX}":"-")}"); } }
 static string Child(){ var p=Process.Start(new ProcessStartInfo(System.IO.Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" | ",o.Split('\n').Select(l=>l.Trim()).Where(l=>l.StartsWith("READ"))); }
 static IXbox360Controller Plug(ViGEmClient c,out string path){ var before=All(); var p=c.CreateXbox360Controller(); p.AutoSubmitReport=false; try{p.Connect();}catch(System.ComponentModel.Win32Exception w)when(w.NativeErrorCode==0){} path=""; for(var i=0;i<100&&path=="";i++){Thread.Sleep(100);path=All().Except(before).FirstOrDefault()??"";} Thread.Sleep(1500); return p; }
 static List<string> All(){ var l=new List<string>(); for(var i=0;Devcon.FindByInterfaceGuid(new Guid("EC87F1E3-C13B-4100-B5F7-8B84D54260CB"),out var path,out _,i);i++) if(path!=null)l.Add(path); return l; }
 public static void Run(){ try{
  var c=new ViGEmClient(); var a=Plug(c,out var pa); I("A "+pa); T("A plugged in",pa!="");
  DriverPad.CountsAsReal=d=>pa!=""&&d.InstanceId==PnPDevice.GetDeviceByInterfaceId(pa).InstanceId;
  void Press(IXbox360Controller p,bool on,short x){p.SetButtonState(Xbox360Button.A,on);p.SetButtonState(Xbox360Button.Guide,on);p.SetSliderValue(Xbox360Slider.LeftTrigger,(byte)(on?200:0));p.SetSliderValue(Xbox360Slider.RightTrigger,(byte)(on?100:0));p.SetAxisValue(Xbox360Axis.LeftThumbX,x);p.SetAxisValue(Xbox360Axis.RightThumbY,(short)-x);p.SubmitReport();Thread.Sleep(80);}
  I("child sees A: "+Child()); Press(a,true,12345);
  var ok=0; for(uint i=0;i<4;i++) if(DriverPad.Read(i,out var s)==0){ ok++; I($"driver slot {i}: {s.Gamepad.wButtons:X4} lt {s.Gamepad.bLeftTrigger} rt {s.Gamepad.bRightTrigger} lx {s.Gamepad.sThumbLX} ry {s.Gamepad.sThumbRY} packet {s.dwPacketNumber}"); T("driver: everything arrives",s.Gamepad is {wButtons:0x1400,bLeftTrigger:200,bRightTrigger:100,sThumbLX:12345,sThumbRY:-12345}); } T("driver: one controller",ok==1,ok.ToString());
  var hh=new HidHideControlService(); var hidhide=false; try{hidhide=hh.IsInstalled;}catch{} I($"HidHide installed {hidhide}"); if(hidhide&&pa!=""){ hh.AddApplicationPath(Environment.ProcessPath!); var d=PnPDevice.GetDeviceByInterfaceId(pa); var ids=new List<string>{d.InstanceId}; if(d.GetProperty<string>(DevicePropertyKey.Device_Parent) is {Length:>0} par&&par.StartsWith("USB"))ids.Add(par); for(var i=0;Devcon.FindByInterfaceGuid(new Guid("4D1E55B2-F16F-11CF-88CB-001111000030"),out PnPDevice h,i);i++) if(h.InstanceId.Contains("IG_"))ids.Add(h.InstanceId); foreach(var id in ids.Distinct()){I("hide "+id);hh.AddBlockedInstanceId(id);} hh.IsActive=true; Thread.Sleep(500);
   var seen=Child(); I("child after hiding: "+seen); T("hidden from another program",!seen.Contains("3039")&&!seen.Contains("12345"),seen); }
  Press(a,true,11111); T("driver still reads it",DriverPad.Read(0,out var s2)==0&&s2.Gamepad.sThumbLX==11111,s2.Gamepad.sThumbLX.ToString());
  var b=Plug(c,out var pb); I("B "+pb); Press(b,true,22222); I("child with A and B: "+Child()); T("swapped",DriverPad.SwapPlaces(pb,1,0)); Thread.Sleep(300); for(var k=0;k<2;k++){ var seen2=Child(); I("child after the swap: "+seen2); T("B is the first one",seen2.StartsWith("READ 0")&&seen2.Split('|')[0].Contains("22222"),""); }
  a.Disconnect(); Thread.Sleep(2500); T("driver: gone",DriverPad.Read(0,out _)!=0); b.Disconnect(); if(hidhide){foreach(var id in hh.BlockedInstanceIds.ToList())hh.RemoveBlockedInstanceId(id);hh.IsActive=false;}
 }catch(Exception e){Console.WriteLine("T EXC "+e);} }
}
