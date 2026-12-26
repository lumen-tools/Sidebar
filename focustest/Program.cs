using System.Diagnostics; using System.Windows.Forms; using Sidebar;
namespace Sidebar { static class Log { public static void Info(string s)=>Console.WriteLine("LOG "+s); public static void Error(string s,Exception e)=>Console.WriteLine("ERR "+s+e); public static void Once(string k,string s)=>Info(s);} }
static class P {
 static void Force(IntPtr h){ var f=Native.GetForegroundWindow(); var t=f==IntPtr.Zero?0:Native.GetWindowThreadProcessId(f,out _); var o=Native.GetCurrentThreadId();
  if(t!=0&&t!=o)Native.AttachThreadInput(o,t,true); Native.SetForegroundWindow(h); Native.BringWindowToTop(h); if(t!=0&&t!=o)Native.AttachThreadInput(o,t,false);}
 static void Win(string title,int delay,bool again){ var f=new Form{Text=title,Width=600,Height=400}; var n=0; var t=new System.Windows.Forms.Timer{Interval=delay};
  f.Shown+=(_,_)=>{ if(!again) Force(f.Handle); };
  if(again){ f.Opacity=0; f.ShowInTaskbar=false; }
  t.Tick+=(_,_)=>{ if(again&&n++<2){ f.Opacity=1; Force(f.Handle); t.Interval=500; } else t.Stop(); }; t.Start(); Application.Run(f);}
 [STAThread] static int Main(string[] a){
  if(a.Length>0&&a[0]=="es"){Win("es",1000,false);return 0;}
  if(a.Length>0&&a[0]=="helper"){Thread.Sleep(2500);Win("helper",200,true);return 0;}
  var exe=Environment.ProcessPath!; var ok=true;
  foreach(var fix in new[]{false,true}){
   var es=Process.Start(exe,"es"); Thread.Sleep(2500); Console.WriteLine($"start: es in front {Native.PidOf(Native.GetForegroundWindow())==es.Id}");
   var h=Process.Start(exe,"helper"); if(fix) new Thread(()=>FocusKeeper.Watch(h,"hwinfo",TimeSpan.FromSeconds(30))){IsBackground=true}.Start();
   Thread.Sleep(6500); var p=Native.PidOf(Native.GetForegroundWindow());
   Console.WriteLine($"fix={fix}: es={p==es.Id} helper={p==h.Id}"); ok&= fix? p==es.Id : p==h.Id; h.Kill(); es.Kill(); Thread.Sleep(800);}
  Console.WriteLine(ok?"PASS":"FAIL"); return ok?0:1; } }
