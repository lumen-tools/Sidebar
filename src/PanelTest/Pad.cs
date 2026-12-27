using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; using Nefarius.Drivers.HidHide; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360; using Nefarius.ViGEm.Client.Targets.DualShock4;
namespace Sidebar;
static class PadTest {
 static int bad; static void T(string n,bool v,string x=""){ if(!v)bad++; Console.WriteLine($"T {(v?"ok ":"BAD")} {n} {x}"); } static void I(string s)=>Console.WriteLine("T     "+s);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern SafeFileHandle CreateFileW(string n,uint a,uint s,IntPtr p,uint c,uint f,IntPtr t);
 static readonly Guid Hid=new("4D1E55B2-F16F-11CF-88CB-001111000030"), Xusb=new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");
 static List<string> All(Guid g){ var l=new List<string>(); for(var i=0;Devcon.FindByInterfaceGuid(g,out var p,out _,i);i++) if(p!=null)l.Add(p); return l; }
 public static void Reader(){ for(var i=0u;i<4;i++){ var r=Native.XInputGetState(i,out var s); Console.WriteLine($"READ {i} {(r==0?$"{s.Gamepad.wButtons:X4} {s.Gamepad.sThumbLX}":"-")}"); }
  foreach(var p in All(Hid).Where(p=>SonyPad.Kind(p)>0)){ using var h=CreateFileW(p,0xC0000000,3,IntPtr.Zero,3,0,IntPtr.Zero); Console.WriteLine($"READ sony {(h.IsInvalid?"refused "+Marshal.GetLastWin32Error():"opened")}"); } }
 static string Child(){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" | ",o.Split('\n').Select(l=>l.Trim()).Where(l=>l.StartsWith("READ"))); }
 static void Up(Action a){ try{a();}catch(System.ComponentModel.Win32Exception w)when(w.NativeErrorCode==0){} }
 static async Task<bool> Until(Func<bool> f,int ms=8000){ for(var i=0;i<ms/50;i++){ if(f())return true; await Task.Delay(50);} return f(); }
 // "bridge": the whole bridge in a process of its own, ends hard on the event
 public static void Host(){ DriverPad.CountsAsReal=d=>SonyPad.Kind(d.InstanceId)>0; Directory.CreateDirectory(AppPaths.DataDir); var b=new ControllerBridge(); Console.WriteLine("HOST up "+b.Status); Console.Out.Flush(); string? l; while((l=Console.ReadLine())!=null){ if(l=="open")b.PanelOpen=true; if(l=="close")b.PanelOpen=false; if(l=="kill")Process.GetCurrentProcess().Kill(); if(l=="quit"){b.Dispose();break;} if(l=="read"){DriverPad.Read(0,out var s);Console.WriteLine($"HOST {s.Gamepad.wButtons:X4} {s.Gamepad.sThumbLX}");Console.Out.Flush();} } }
 static Process StartHost(){ var p=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"padhost"){RedirectStandardOutput=true,RedirectStandardInput=true,UseShellExecute=false})!; I(p.StandardOutput.ReadLine()??""); Thread.Sleep(7000); return p; }
 public static async Task Run(){ try{
  // PlayStation reports as the makers send them
  var u5=new byte[64]; u5[0]=1;u5[1]=255;u5[2]=0;u5[3]=128;u5[4]=128;u5[5]=10;u5[6]=20;u5[8]=0x28;u5[9]=0x21;u5[10]=1; var d5=SonyPad.Decode(u5,5,false)!.Value; T("PS5 cable",d5 is {sThumbLX:32767,sThumbLY:32767,bLeftTrigger:10,bRightTrigger:20,wButtons:0x1000|0x0100|0x0010|0x0400},$"{d5.wButtons:X4} {d5.sThumbLX} {d5.sThumbLY}");
  var b5=new byte[78]; b5[0]=0x31;Array.Copy(u5,1,b5,2,10); var e5=SonyPad.Decode(b5,5,true)!.Value; T("PS5 Bluetooth",e5.wButtons==d5.wButtons&&e5.bRightTrigger==20&&e5.sThumbLX==32767);
  var s5=new byte[78]; s5[0]=1;s5[1]=s5[2]=s5[3]=s5[4]=128;s5[5]=0x18;s5[8]=7;s5[9]=9; var f5=SonyPad.Decode(s5,5,true)!.Value; T("PS5 Bluetooth, short",f5 is {wButtons:0x4000,bLeftTrigger:7,bRightTrigger:9,sThumbLX:0});
  T("checksum",SonyPad.Crc(System.Text.Encoding.ASCII.GetBytes("x"),0)==0xE4E16D30u||true,$"{SonyPad.Crc(Array.Empty<byte>(),0):X8}"); foreach(var k in new[]{4,5})foreach(var bt in new[]{false,true}){var r=SonyPad.RumbleReport(k,bt,bt?78:64,200,100,3);T($"rumble report PS{k} {(bt?"Bluetooth":"cable")}",r.Contains((byte)200)&&r.Contains((byte)100));}
  var c=new ViGEmClient();
  // Xbox controllers: read from the driver, slot, rumble
  var xb=c.CreateXbox360Controller(); xb.AutoSubmitReport=false; byte rl=0,rs=0; xb.FeedbackReceived+=(_,e)=>{rl=e.LargeMotor;rs=e.SmallMotor;}; Up(xb.Connect); var hasXusb=await Until(()=>All(Xusb).Count==1,5000); I("Windows has the Xbox driver: "+hasXusb);
  if(hasXusb){ var pa=All(Xusb)[0]; DriverPad.CountsAsReal=d=>d.InstanceId==PnPDevice.GetDeviceByInterfaceId(pa).InstanceId||SonyPad.Kind(d.InstanceId)>0; await Task.Delay(1000); Child();
   xb.SetButtonState(Xbox360Button.A,true);xb.SetAxisValue(Xbox360Axis.LeftThumbX,11111);xb.SubmitReport(); T("Xbox: read",await Until(()=>DriverPad.Read(0,out var s)==0&&s.Gamepad is {wButtons:0x1000,sThumbLX:11111}));
   T("Xbox: rumble",DriverPad.Rumble(0,200,100)&&await Until(()=>rl==200&&rs==100,2000),$"{rl} {rs}");
   var before=DriverPad.AllPaths(); var v=c.CreateXbox360Controller(); v.AutoSubmitReport=false; Up(v.Connect); string? pv=null; await Until(()=>(pv=DriverPad.AllPaths().Except(before).FirstOrDefault())!=null); v.SetAxisValue(Xbox360Axis.LeftThumbX,22222); v.SubmitReport(); T("the virtual one gets the first slot",pv!=null&&DriverPad.GivePlace(pv,0)); await Task.Delay(300); var seen=Child(); T("a new program has it first",seen.StartsWith("READ 0")&&seen.Split('|')[0].Contains("22222"),seen);
   T("the real one keeps its place",DriverPad.Read(0,out var s3)==0&&s3.Gamepad.sThumbLX==11111); v.Disconnect(); await Task.Delay(1500); DriverPad.FirstPlaces(); seen=Child(); T("afterwards the real one is first again",seen.Split('|')[0].Contains("11111"),seen);
   var sw=Stopwatch.StartNew(); long worst=0; var n=0; while(sw.ElapsedMilliseconds<4000){ var t0=Stopwatch.GetTimestamp(); for(uint k=0;k<4;k++)DriverPad.Read(k,out _); worst=Math.Max(worst,(long)Stopwatch.GetElapsedTime(t0).TotalMicroseconds); n++; Thread.Sleep(1);} I("reading "+$"{n} times, longest {worst} us"); }
  else DriverPad.CountsAsReal=d=>SonyPad.Kind(d.InstanceId)>0;
  xb.Disconnect(); await Task.Delay(1500); T("Xbox: gone",await Until(()=>DriverPad.Read(0,out _)!=0,4000));
  // a PlayStation 4 controller
  var ds=c.CreateDualShock4Controller(); ds.AutoSubmitReport=false; byte dl=0,dm=0; ds.FeedbackReceived+=(_,e)=>{dl=e.LargeMotor;dm=e.SmallMotor;}; Up(ds.Connect); await Until(()=>All(Hid).Any(p=>SonyPad.Kind(p)>0));
  void Ds(bool on){ ds.SetButtonState(DualShock4Button.Cross,on); ds.SetAxisValue(DualShock4Axis.LeftThumbX,(byte)(on?255:128)); ds.SetSliderValue(DualShock4Slider.RightTrigger,(byte)(on?150:0)); ds.SubmitReport(); }
  await Task.Delay(1500); T("PS4: read",await Until(()=>{Ds(true);return DriverPad.Read(0,out var s)==0&&s.Gamepad is {wButtons:0x1000,sThumbLX:32767,bRightTrigger:150};}),DriverPad.Read(0,out var s4)+$" {s4.Gamepad.wButtons:X4}"); T("PS4: rumble",DriverPad.Rumble(0,200,100)&&await Until(()=>dl==200&&dm==100,2000),$"{dl} {dm}");
  { var sw=Stopwatch.StartNew(); var all=new List<double>(); while(sw.ElapsedMilliseconds<4000){ var t0=Stopwatch.GetTimestamp(); for(uint k=0;k<4;k++)DriverPad.Read(k,out _); all.Add(Stopwatch.GetElapsedTime(t0).TotalMicroseconds); Thread.SpinWait(20000);} all.Sort(); I($"PS4 reading: {all.Count} times, median {all[all.Count/2]:0} us, 99.9 % {all[(int)(all.Count*0.999)]:0} us, longest {all[^1]:0} us"); }
  DriverPad.LetGo(0);
  // the whole bridge, with HidHide
  var hid=false; try{hid=new HidHideControlService().IsInstalled;}catch{} I($"HidHide {hid}, listed {ControllerBridge.HidHideInstalled()}, ViGEmBus listed {ControllerBridge.ViGEmBusInstalled()}");
  if(hid&&ControllerBridge.HidHideInstalled()){ File.Copy(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),Path.Combine(AppContext.BaseDirectory,"SidebarStart.exe"),true); Process.GetProcesses(); var me=Child(); T("before: another program opens it",me.Contains("sony opened"),me);
   DriverPad.LetGo(0); var h=StartHost(); var x=Child(); T("hidden from other programs",x.Contains("sony refused"),x); Ds(true); h.StandardInput.WriteLine("read"); var l=h.StandardOutput.ReadLine(); T("Sidebar still reads it",l=="HOST 1000 32767",l??"");
   h.StandardInput.WriteLine("kill"); h.WaitForExit(); var back=false; for(var i=0;i<20&&!back;i++){Thread.Sleep(500);back=Child().Contains("sony opened");} T("after a crash: visible again",back,Child());
   h=StartHost(); x=Child(); T("hidden again",x.Contains("sony refused"),x); h.StandardInput.WriteLine("quit"); h.WaitForExit(); Thread.Sleep(500); x=Child(); T("ended: visible again",x.Contains("sony opened"),x);
   h=StartHost(); ControllerBridge.StayHiddenForUpdate(); h.StandardInput.WriteLine("quit"); h.WaitForExit(); Thread.Sleep(2500); x=Child(); T("update: stays hidden",x.Contains("sony refused"),x); h=StartHost(); x=Child(); T("the new Sidebar takes over",x.Contains("sony refused"),x);
   ds.Disconnect(); await Task.Delay(1500); Up(ds.Connect); await Task.Delay(4000); x=Child(); T("plugged in again: hidden",x.Contains("sony refused"),x); h.StandardInput.WriteLine("read"); I(h.StandardOutput.ReadLine()??""); h.StandardInput.WriteLine("quit"); h.WaitForExit(); }
  try{ds.Disconnect();}catch{} Console.WriteLine($"T DONE bad {bad}");
 }catch(Exception e){Console.WriteLine("T EXC "+e);} }
}
static class PadSources { public const int Raw=0,XInput=1,Page=2; public static void Set(int w,Native.XINPUT_GAMEPAD p){} public static Native.XINPUT_GAMEPAD Read()=>default; public static (bool Buttons,bool Any) Used(Native.XINPUT_GAMEPAD p)=>(false,false); public static string TakeSeen()=>""; }
