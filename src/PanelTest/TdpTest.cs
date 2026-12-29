using System.Reflection;
namespace Sidebar;
/// A stand-in for Lenovo's firmware: other limits on battery than plugged in, which it reports only after a moment.
static class TdpTest {
 sealed class Dev : TdpEngine.IDevice {
  public byte Line {get;set;}=1; public (int,int) Ac=(5,40), Dc=(5,33); public int Late=1500; public bool Broken, Throws, OwnBack; long _at; byte _shown=1; public int Mode=2; public readonly Dictionary<int,int> W=new(){[0x0102FF00]=25,[0x0101FF00]=28,[0x0103FF00]=30}; public int Over, Reads;
  public void Plug(byte l){Line=l;_at=Environment.TickCount64; if(OwnBack)foreach(var k in W.Keys.ToList())W[k]=20;}
  byte Now(){ if(_shown!=Line&&Environment.TickCount64-_at>=Late)_shown=Line; return _shown; }
  public Dictionary<int,(int Min,int Max)> Ranges(){ Reads++; if(Throws)throw new Exception("no answer"); if(Broken)return new(); var r=Now()==1?Ac:Dc; return W.Keys.ToDictionary(k=>k,k=>(r.Item1,k==0x0103FF00?r.Item2+13:k==0x0101FF00?r.Item2+3:r.Item2)); }
  public int? Call(string m,params (string Name,int Value)[] v){ lock(W){ switch(m){ case "GetSmartFanMode":return Mode; case "SetSmartFanMode":Mode=v[0].Value;return null; case "GetFeatureValue":return W[v[0].Value]; case "SetFeatureValue": var max=Ranges().TryGetValue(v[0].Value,out var r)?r.Max:99; Reads--; if(v[1].Value>max){Over++;return null;} W[v[0].Value]=v[1].Value; return null; } return null; } }
  public int S{get{lock(W)return W[0x0102FF00];}} }
 static void T(string n,bool ok,string x=""){Console.WriteLine($"T {(ok?"ok ":"BAD")} tdp: {n} {x}");Console.Out.Flush();}
 static bool Till(Func<bool> f,int ms=9000){for(var t=Environment.TickCount64;Environment.TickCount64-t<ms;Thread.Sleep(50))if(f())return true;return f();}
 static void Power(TdpEngine e)=>typeof(TdpEngine).GetMethod("OnPower",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(e,new object?[]{null,new Microsoft.Win32.PowerModeChangedEventArgs(Microsoft.Win32.PowerModes.StatusChange)});
 public static void Run(){ foreach(var (name,ac,dc) in new[]{("40/33",(5,40),(5,33)),("35/25",(7,35),(7,25)),("30/30",(5,30),(5,30))}){ try{ var d=new Dev{Ac=ac,Dc=dc}; TdpEngine.Fake=d; var e=new TdpEngine(); var ui=0; e.StatusChanged+=()=>ui++; var s=new PanelSettings{TdpOn=true,TdpWatts=ac.Item2.ToString()}; string X()=>$"[{name}] {d.S} W, slider {e.Supported?.Min}-{e.Supported?.Max}, mode {d.Mode}, status '{e.Status}'";
   e.Apply(null,s); T("plugged in: full limit",Till(()=>d.S==ac.Item2&&e.Supported?.Max==ac.Item2),X()); Thread.Sleep(1500); var u=ui;
   d.Plug(0); T("on battery: lowered, slider ends there",Till(()=>d.S==dc.Item2&&e.Supported!.Max==dc.Item2),X()); var t0=Environment.TickCount64; T("the panel is told within a second",ac==dc||Till(()=>ui>u,1000),(Environment.TickCount64-t0)+" ms later"); T("the user's value stays saved",s.TdpWatts==ac.Item2.ToString()); Thread.Sleep(3000); T("stays there, nothing refused",d.S==dc.Item2&&e.Status=="",X());
   d.Plug(1); T("plugged in again: the own value is back",Till(()=>d.S==ac.Item2&&e.Supported!.Max==ac.Item2),X());
   s.TdpWatts="15"; e.Apply(null,s); Till(()=>d.S==15); d.OwnBack=true; d.Plug(0); T("a lower value stays as it is on battery",Till(()=>e.Supported!.Max==dc.Item2&&d.S==15),X()); d.Plug(1); T("and plugged in",Till(()=>e.Supported!.Max==ac.Item2&&d.S==15),X()); d.OwnBack=false;
   s.TdpWatts=ac.Item2.ToString(); e.Apply(null,s); Till(()=>d.S==ac.Item2); d.Broken=true; d.Plug(0); Thread.Sleep(2500); T("no answer at first: goes on as before",e.Supported!.Max==ac.Item2&&e.Supported.Ok,X()); d.Broken=false; d.Throws=true; Thread.Sleep(1500); d.Throws=false; T("then lowered",Till(()=>d.S==dc.Item2),X());
   for(var i=0;i<5;i++){d.Plug((byte)(i%2==0?1:0));Thread.Sleep(400);} T("plugged in and out quickly: ends right",Till(()=>d.S==ac.Item2&&e.Supported.Max==ac.Item2),X());
   s.TdpOn=false; e.Apply(null,s); T("off: as before",Till(()=>d.Mode==2),X()); d.Plug(0); Power(e); T("off, on battery: only the slider changes",Till(()=>e.Supported.Max==dc.Item2)&&d.Mode==2,X()); s.TdpOn=true; e.Apply(null,s); T("switched on while on battery: at most what it takes",Till(()=>d.S==dc.Item2&&d.Mode==255),X()); e.Dispose(); T("ended: the device's own mode is back",d.Mode==2,X());
   // Sidebar started on battery
   d=new Dev{Ac=ac,Dc=dc,Late=0}; d.Plug(0); d.Ranges(); TdpEngine.Fake=d; e=new TdpEngine(); e.Apply(null,s); T("started on battery: lowered",Till(()=>d.S==dc.Item2),X()); T("never asked for too much there",d.Over==0,d.Over.ToString()); d.Plug(1); T("then plugged in: full",Till(()=>d.S==ac.Item2),X());
   if(name=="40/33"){ Thread.Sleep(31000); var r=d.Reads; Thread.Sleep(5000); T("the limits are not asked for all the time",d.Reads-r<=1,(d.Reads-r).ToString()); e.Look(); T("but when the panel opens",Till(()=>d.Reads>r,1500)); } e.Dispose();
  }catch(Exception x){Console.WriteLine("T EXC tdp "+x.ToString().Replace("\n"," | "));} } }
}
