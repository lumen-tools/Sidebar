using System.Runtime.InteropServices; using System.Windows.Forms; using Sidebar;
namespace Sidebar { static class Log { public static void Info(string s)=>Console.WriteLine("LOG "+s); public static void Error(string s,Exception? e=null)=>Console.WriteLine("ERR "+s+e); public static void Once(string k,string s)=>Info(s);} }
static class P {
 [DllImport("user32.dll")] static extern void keybd_event(byte vk,byte scan,uint flags,IntPtr extra);
 static void D(byte k){keybd_event(k,0,0,0);Thread.Sleep(60);} static void U(byte k){keybd_event(k,0,2,0);Thread.Sleep(60);}
 [STAThread] static int Main(){
  var f=new Form{Text="keys",TopMost=true}; var t=new TextBox{Dock=DockStyle.Fill}; f.Controls.Add(t); var fired=0; uint[]? got=null; var caps=0; var ok=true;
  var s=new PanelShortcut(KeyChord.Default); s.Pressed+=()=>Interlocked.Increment(ref fired); s.Captured+=k=>{got=k;caps++;};
  string Text()=>(string)f.Invoke(()=>t.Text);
  void Check(string n,int want,string text){Thread.Sleep(150);var x=Text();var good=fired==want&&x==text;ok&=good;Console.WriteLine($"{(good?"ok ":"BAD")} {n}: fired {fired} (want {want}), text '{x}' (want '{text}')");}
  f.Shown+=(_,_)=>{f.Activate();t.Focus();new Thread(()=>{Thread.Sleep(1500);
   D(65);U(65);D(80);U(80);Check("typing",0,"ap");
   D(45);D(45);D(45);U(45);Check("Insert held",1,"ap"); D(45);U(45);Check("Insert again",2,"ap");
   f.Invoke(()=>Clipboard.SetText("xy")); D(16);D(45);U(45);U(16);Check("Shift+Insert pastes",2,"apxy");
   fired=1;f.Invoke(()=>{t.Text="apap";});
   s.Capture(true);D(17);D(79);U(79);U(17);Thread.Sleep(200);ok&=got is{Length:2}&&got[0]==17&&got[1]==79;Console.WriteLine("captured "+string.Join("+",got??[]));
   s.Capture(true);D(65);U(65);Thread.Sleep(200);ok&=got is{Length:0};Console.WriteLine("single A refused "+(got?.Length));
   s.Capture(true);D(27);U(27);Thread.Sleep(200);ok&=got is null&&caps==3;Console.WriteLine("Esc cancels "+(got is null)+" "+caps);
   Check("captures type nothing",1,"apap"); s.Keys=[17,79];D(17);D(79);U(79);U(17);Check("the new one",2,"apap"); D(45);U(45);Check("Insert is a normal key again",2,"apap");
   f.Invoke(f.Close);}){IsBackground=true}.Start();};
  Application.Run(f); s.Dispose(); Console.WriteLine(ok?"KEYS PASS":"KEYS FAIL"); return ok?0:1; } }
