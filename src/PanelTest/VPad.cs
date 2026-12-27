using System.Diagnostics; using System.IO; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360;
namespace Sidebar;
/// The virtual controller: half set up ones are replaced, never two at once, none left behind.
static class VPadTest {
 static int bad; static void T(string n,bool v,string x=""){ if(!v)bad++; Console.WriteLine($"T {(v?"ok ":"BAD")} {n} {x}"); }
 static string Child(){ var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" | ",o.Split('\n').Where(l=>l.StartsWith("READ")).Select(l=>l.Trim()[5..])); }
 static bool Until(Func<bool> f,int ms=4000){ for(var i=0;i<ms/50;i++){ if(f())return true; Thread.Sleep(50);} return f(); }
 public static void Run(){ try{
  var none=DriverPad.AllPaths().Count; int back=0; Action<IXbox360Controller> prep=p=>{p.AutoSubmitReport=false;p.FeedbackReceived+=(_,_)=>Interlocked.Increment(ref back);};
  void Works(string n,VirtualPad v,bool feedback){
   T(n+": one device only",Until(()=>DriverPad.AllPaths().Count==none+1),DriverPad.AllPaths().Count+"");
   var bits=0; for(var i=0;i<6;i++){ var on=i%2==0; v.Pad.SetButtonState(Xbox360Button.Up,on); v.Pad.SubmitReport(); Thread.Sleep(60); var up=0; for(uint k=0;k<4;k++) if(Native.XInputGetState(k,out var s)==0&&(s.Gamepad.wButtons&1)!=0)up++; if(up==(on?1:0))bits++; }
   T(n+": up counts once and is let go",bits==6,bits+"/6");
   if(feedback){ back=0; for(uint k=0;k<4;k++){ var r=new Native.XINPUT_VIBRATION{wLeftMotorSpeed=30000}; Native.XInputSetState(k,ref r);} T(n+": the signal comes back",Until(()=>back>0),back+""); } }
  var sw=Stopwatch.StartNew(); var a=VirtualPad.PlugIn(prep); T("at once",a.Proper&&a.Path!=null,sw.ElapsedMilliseconds+" ms"); Works("at once",a,true); a.Dispose(); T("gone",Until(()=>DriverPad.AllPaths().Count==none));
  VirtualPad.Half=i=>i<2; sw.Restart(); a=VirtualPad.PlugIn(prep); T("half twice, then ready",a.Proper&&a.Path!=null,sw.ElapsedMilliseconds+" ms"); Works("after two half ones",a,true); a.Dispose(); T("gone",Until(()=>DriverPad.AllPaths().Count==none),DriverPad.AllPaths().Count+"");
  VirtualPad.Half=_=>true; sw.Restart(); a=VirtualPad.PlugIn(prep); T("never ready: used as it is",!a.Proper&&a.Path!=null,sw.ElapsedMilliseconds+" ms"); Works("never ready",a,false); a.Dispose(); T("gone",Until(()=>DriverPad.AllPaths().Count==none));
  VirtualPad.Half=null; var b1=VirtualPad.PlugIn(prep); VirtualPad.Half=i=>i<1; var b2=VirtualPad.PlugIn(prep); T("two players: two devices",Until(()=>DriverPad.AllPaths().Count==none+2)); b2.Dispose(); T("the other one stays",Until(()=>DriverPad.AllPaths().Count==none+1)); Works("the other one",b1,true); b1.Dispose(); T("gone",Until(()=>DriverPad.AllPaths().Count==none));
  VirtualPad.Half=null; var fine=0; for(var i=0;i<25;i++){ a=VirtualPad.PlugIn(prep); if(a.Proper)fine++; for(uint k=0;k<4;k++){ var r=new Native.XINPUT_VIBRATION{wLeftMotorSpeed=(ushort)(i*1000)}; Native.XInputSetState(k,ref r);} a.Dispose(); } GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(1500); T("25 times in and out",fine==25&&Until(()=>DriverPad.AllPaths().Count==none),$"{fine}, left {DriverPad.AllPaths().Count-none}");
  Console.WriteLine("T DONE vpad bad "+bad);
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
