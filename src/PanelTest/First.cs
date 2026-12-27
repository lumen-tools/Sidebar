using System.Diagnostics; using System.Reflection; using Nefarius.Utilities.DeviceManagement.PnP; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets; using Nefarius.ViGEm.Client.Targets.Xbox360; using Microsoft.Win32.SafeHandles;
namespace Sidebar;
/// The first real controller is number 1 once no virtual one is there: whatever number it had, over many updates, with two players.
static class FirstTest {
 static int bad; static void T(string n,bool v,string x=""){ if(!v)bad++; Console.WriteLine($"T {(v?"ok ":"BAD")} first: {n} {x}"); }
 const BindingFlags F=BindingFlags.NonPublic|BindingFlags.Static; static MethodInfo M(string n)=>typeof(DriverPad).GetMethod(n,F)!;
 static int Led(string path){ using var h=(SafeFileHandle?)M("Open").Invoke(null,new object[]{path}); if(h==null)return -9; var v=(ushort)M("VersionOf").Invoke(null,new object[]{h})!; return (int)M("PlaceOf").Invoke(null,new object[]{h,v})!+1; }
 static void Lit(string path,int number){ using var h=(SafeFileHandle?)M("Open").Invoke(null,new object[]{path}); M("Light").Invoke(null,new object[]{h!,number-1}); }
 static readonly HashSet<string> Real=new();
 static (IXbox360Controller,string) Plug(ViGEmClient c){ var b=DriverPad.AllPaths(); var r=c.CreateXbox360Controller(); r.AutoSubmitReport=false; r.Connect(); string? p=null; for(var i=0;i<600&&p==null;i++){p=DriverPad.AllPaths().Except(b).FirstOrDefault();Thread.Sleep(5);} Thread.Sleep(900); Real.Add(PnPDevice.GetDeviceByInterfaceId(p!).InstanceId); return (r,p!); }
 /// As a new Sidebar: everything is looked for again.
 static int Anew(int n){ for(var k=0;k<4;k++)DriverPad.LetGo(k); Thread.Sleep(1700); DriverPad.LookNow(); for(var i=0;i<600&&DriverPad.Count<n;i++){DriverPad.Read(0,out _);Thread.Sleep(10);} for(var k=0;k<4;k++)if(DriverPad.Read((uint)k,out _)==0)return k; return -1; }
 static string Slots(){ var p=Process.Start(new ProcessStartInfo(System.IO.Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"padreader"){RedirectStandardOutput=true,UseShellExecute=false})!; var o=p.StandardOutput.ReadToEnd(); p.WaitForExit(); return string.Join(" ",o.Split('\n').Where(l=>l.StartsWith("READ")&&!l.Contains("sony")).Select(l=>l.Trim().Split(' ')[^1])); }
 public static void Run(){ try{ DriverPad.CountsAsReal=d=>Real.Contains(d.InstanceId); using var c=new ViGEmClient(); var (a,pa)=Plug(c); a.SetAxisValue(Xbox360Axis.LeftThumbX,11111); a.SubmitReport();
  foreach(var n in new[]{1,2,3,4}){ Lit(pa,n); Anew(1); DriverPad.FirstPlaces(); var led=Led(pa); T($"alone, was number {n}",led==1,$"now {led}, a new program sees [{Slots()}]"); }
  Lit(pa,1); for(var u=1;u<=6;u++){ var place=Anew(1); using(var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false)){ DriverPad.GiveSlot(v.Path!,DriverPad.FreeSlot([]),place); T($"update {u}: the virtual one is number 1",Led(v.Path!)==1,$"real {Led(pa)}, Sidebar's place {place+1}"); } Thread.Sleep(900); DriverPad.FirstPlaces(); var led=Led(pa); T($"update {u}: afterwards the real one is number 1",led==1,"now "+led); }
  var (b,pb)=Plug(c); b.SetAxisValue(Xbox360Axis.LeftThumbX,22222); b.SubmitReport(); Lit(pa,2); Lit(pb,4); Anew(2); DriverPad.FirstPlaces(); T("two players",Led(pa)==1&&Led(pb)==2,$"{Led(pa)} {Led(pb)}, a new program sees [{Slots()}]"); DriverPad.FirstPlaces([0]); T("a virtual one keeps number 1",Led(pa)==2&&Led(pb)==3,$"{Led(pa)} {Led(pb)}"); DriverPad.FirstPlaces();
  b.Disconnect(); a.Disconnect(); Thread.Sleep(1500); Console.WriteLine("T DONE first, bad "+bad);
 }catch(Exception e){Console.WriteLine("T EXC "+e);} } }
