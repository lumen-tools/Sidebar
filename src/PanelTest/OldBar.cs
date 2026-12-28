using System.Diagnostics; using System.IO; using Nefarius.Drivers.HidHide; using Nefarius.ViGEm.Client;
namespace Sidebar;
/// The program's own bridge with a stand-in for the Game Bar: ended once if it ran before the controller was hidden, at the start and after an update; a newer one is left alone.
static class OldBar {
 static void T(string n,bool ok,string x=""){Console.WriteLine($"T {(ok?"ok ":"BAD")} oldbar: {n} {x}");Console.Out.Flush();}
 static Process Bar(){var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameBar.exe"),"stay"){UseShellExecute=false})!;Thread.Sleep(1500);return p;}
 static bool Wait(Func<bool> f,int ms){var sw=Stopwatch.StartNew();while(sw.ElapsedMilliseconds<ms){if(f())return true;Thread.Sleep(50);}return f();}
 public static void Run(){ try{ VirtualPad.Tries=1; VirtualPad.AppearMs=3000; Directory.CreateDirectory(AppPaths.DataDir); DriverPad.CountsAsReal=d=>SonyPad.Kind(d.InstanceId)>0; using var c=new ViGEmClient(); var pad=c.CreateDualShock4Controller(); pad.Connect(); Thread.Sleep(4000); using var w=new GameBarWatch();
  var old=Bar(); var b=new ControllerBridge(); T("start: the one from before is ended",Wait(()=>old.HasExited,25000));
  var newer=Bar(); Thread.Sleep(12000); T("a newer one is left alone",!newer.HasExited);
  // an update: what was hidden stays so, as with the built-in controller of a handheld (here a made up entry stands for it)
  const string made=@"USB\VID_1234&PID_5678\TEST"; ControllerBridge.StayHiddenForUpdate(); b.Dispose(); Thread.Sleep(3000); T("update: still running in between",!newer.HasExited);
  var hh=new HidHideControlService(); hh.AddBlockedInstanceId(made); var state=Directory.GetFiles(AppPaths.DataDir).FirstOrDefault(f=>{try{return File.ReadAllLines(f).Any(l=>SonyPad.Kind(l)>0)&&!f.Contains("playstation")&&!f.EndsWith("log.txt");}catch{return false;}}); Console.WriteLine("T     state file "+state); if(state!=null)File.AppendAllLines(state,new[]{made});
  b=new ControllerBridge(); T("update: the one from before is ended",Wait(()=>newer.HasExited,25000));
  var last=Bar(); Thread.Sleep(12000); T("after the update a newer one is left alone",!last.HasExited); b.Dispose(); try{hh.RemoveBlockedInstanceId(made);}catch{} last.Kill(); pad.Disconnect(); T("done",true);
 }catch(Exception e){Console.WriteLine("T EXC oldbar "+e.ToString().Replace("\n"," | "));} } }
