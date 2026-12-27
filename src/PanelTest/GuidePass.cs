using System.Diagnostics; using System.IO; using System.Linq; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360; using Nefarius.Utilities.DeviceManagement.PnP;
namespace Sidebar;
/// The whole way with HidHide: the Xbox button of the hidden controller reaches the virtual one, also while the panel is out; nothing else does.
static class GuidePassTest {
 static void T(string n,bool v,string x="")=>Console.WriteLine($"T {(v?"ok ":"BAD")} guide: {n} {x}");
 static HashSet<string> Ids(){ var l=new HashSet<string>(StringComparer.OrdinalIgnoreCase); foreach(var (g,ig) in new[]{("EC87F1E3-C13B-4100-B5F7-8B84D54260CB",false),("4D1E55B2-F16F-11CF-88CB-001111000030",true)}) try{ for(var i=0;Devcon.FindByInterfaceGuid(new Guid(g),out PnPDevice d,i);i++)if(!ig||d.InstanceId.Contains("IG_"))l.Add(d.InstanceId); }catch(System.ComponentModel.Win32Exception w)when(w.NativeErrorCode==0){} return l; }
 public static void Run(){ try{ Directory.CreateDirectory(AppPaths.DataDir); var before=Ids(); using var c=new ViGEmClient(); var real=c.CreateXbox360Controller(); real.AutoSubmitReport=false; real.Connect(); Thread.Sleep(4000); var mine=Ids().Except(before,StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase); DriverPad.CountsAsReal=d=>mine.Contains(d.InstanceId);
  // An entry an earlier Sidebar left for Windows' own surfaces goes.
  var ex=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"); var hh=new Nefarius.Drivers.HidHide.HidHideControlService(); hh.AddApplicationPath(ex); File.WriteAllLines(Path.Combine(AppPaths.DataDir,"controller-hidden.txt"),new[]{"app:"+ex,"deactivate"});
  using var b=new ControllerBridge(); T("the old entry of explorer.exe is gone",!hh.ApplicationPaths.Any(p=>p.EndsWith("explorer.exe",StringComparison.OrdinalIgnoreCase)));
  void Set(Xbox360Button x,bool v){ real.SetButtonState(x,v); real.SubmitReport(); }
  int Slots(ushort bit){ var n=0; for(uint i=0;i<4;i++)if(Native.XInputGetStateWithGuide(i,out var s)==0&&(s.Gamepad.wButtons&bit)!=0)n++; return n; }
  var there=0; for(var i=0;i<200;i++){ there=0; for(uint k=0;k<4;k++)if(Native.XInputGetState(k,out _)==0)there++; if(there>=2)break; Thread.Sleep(100);} Thread.Sleep(3000); Console.WriteLine($"T     controllers to be seen by Sidebar {there}");
  // This program sees both (it is let through), so 2: real and virtual; 1: only the real one.
  foreach(var open in new[]{false,true,false}){ b.PanelOpen=open; Thread.Sleep(300); foreach(var (n,x,bit) in new[]{("Xbox",Xbox360Button.Guide,(ushort)0x0400),("A",Xbox360Button.A,(ushort)0x1000)}){ Set(x,true); Thread.Sleep(150); var on=Slots(bit); Set(x,false); Thread.Sleep(150); var off=Slots(bit); T($"panel {(open?"open":"closed")}: {n}",on==(open&&n=="A"?1:2)&&off==0,$"pressed on {on}, let go {off}"); } }
  Console.WriteLine("T     explorer runs: "+Process.GetProcessesByName("explorer").Length); foreach(var l in File.ReadAllLines(Path.Combine(AppPaths.DataDir,"log.txt")).Where(l=>l.Contains("[controller]")||l.Contains("ERROR")))Console.WriteLine("T     S "+l);
 }catch(Exception e){Console.WriteLine("T EXC guide "+e);} } }
