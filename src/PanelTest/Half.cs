using System.Diagnostics; using Nefarius.Utilities.DeviceManagement.PnP;
namespace Sidebar;
/// The program's own code. On the Windows without an Xbox driver every virtual controller is really half set up; on the other one it is made to count as half.
static class HalfTest {
 static void I(string s){Console.WriteLine("T "+s);Console.Out.Flush();}
 static int Nodes(){ var p=Process.Start(new ProcessStartInfo("pnputil.exe","/enum-devices /connected"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return o.Split('\n').Count(l=>l.Contains("VID_045E&PID_028E",StringComparison.OrdinalIgnoreCase)); }
 public static void Run(){ try{ var none=Nodes(); I("devices before: "+none); var bad=0; VirtualPad.AppearMs=3000;
  for(var i=0;i<6;i++){ VirtualPad.Half=n=>n<i%3; var sw=Stopwatch.StartNew(); var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false); var t=sw.ElapsedMilliseconds; Thread.Sleep(1500); var there=Nodes()-none; v.Dispose(); Thread.Sleep(3500); var left=Nodes()-none; if(there!=1||left!=0)bad++; I($"{i%3} half ones first: proper {v.Proper}, {t} ms, devices while plugged in {there}, after unplugging {left}{(there!=1||left!=0?"   <== BAD":"")}"); }
  I("DONE half, bad "+bad);
 }catch(Exception e){I("EXC "+e);} } }
