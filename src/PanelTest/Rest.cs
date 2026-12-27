using System; using System.Collections.Generic; using System.Linq; using System.Reflection; using System.Runtime.InteropServices; using System.Text.Json; using System.Threading.Tasks; using System.Windows;
namespace Sidebar;
/// The pointer rests where the panel comes: opening and closing must not touch the selection.
static class Rest {
 [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] static extern void mouse_event(uint f,int x,int y,uint d,IntPtr e);
 const string Ring="(()=>{const a=document.activeElement,c=getComputedStyle(a);return (a===document.body||c.outlineStyle==='none'||!a.matches(':focus-visible')?'none':'FRAME')+' '+a.tagName+'#'+a.id+'.'+a.className+' '+c.outline})()";
 public static async Task Run(){
  int bad=0; void T(string n,bool v,string x=""){if(!v)bad++;Console.WriteLine($"T {(v?"ok ":"BAD")} {n} {x}");}
  var p=new PanelWindow(); var ready=new TaskCompletionSource(); p.MessageReceived+=m=>{if(m.GetProperty("type").GetString()=="ready")ready.TrySetResult();};
  await p.InitializeAsync(); await Task.WhenAny(ready.Task,Task.Delay(20000)); T("page ready",ready.Task.IsCompleted); await Task.Delay(1500);
  var web=(Microsoft.Web.WebView2.Wpf.WebView2)typeof(PanelWindow).GetField("_web",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(p)!;
  async Task<string> Js(string s)=>await web.ExecuteScriptAsync(s);
  p.Send(new{type="state",hotkey="Insert",padShortcut="View + Y",refreshRate=240,settings=new{fpsLimitOn=true,fpsLimit="120"},status=new{}}); p.Send(new{type="components",items=new[]{new{id="rtss",found=true},new{id="shader",found=true},new{id="lossless",found=true}}});
  await Js("window.__f=[];window.__m=[];window.__lit=0;const hs=[];for(const sh of document.styleSheets)for(const r of sh.cssRules)if(r.selectorText&&r.selectorText.includes(':hover')){const sel=r.selectorText;hs.push(sel)}window.__hs=hs;window.__isLit=()=>[...document.querySelectorAll('*')].some(e=>e.matches(':hover')&&hs.some(h=>h.split(/,(?![^(]*\\))/).some(q=>q.includes(':hover')&&e.matches(q.trim()))));document.addEventListener('mousemove',e=>{window.__m.push([Math.round(e.clientX),Math.round(e.clientY),e.screenX,e.screenY].join());requestAnimationFrame(()=>{if(__isLit())window.__lit++})},true);{const o=paintFocus;let l=null;paintFocus=function(){o();if(l!==focusIndex){__f.push((l===null?'':l+'>')+focusIndex);l=focusIndex;}}}");
  int sw=(int)SystemParameters.PrimaryScreenWidth, sh=(int)SystemParameters.PrimaryScreenHeight; Console.WriteLine($"T screen {sw}x{sh} dpr {await Js("devicePixelRatio")} hover rules {await Js("__hs.length")}"); int lits=0,events=0;
  async Task<int> At()=>int.Parse(await Js("focusIndex"));
  foreach(var pg in new[]{"home","fps","overlay"}) foreach(var (dx,dy) in new[]{(60,.35),(150,.5),(250,.65),(380,.45)}) {
   await Js($"state.showSetup=false;openPage('{pg}');closedAt=null"); SetCursorPos(sw-dx,(int)(sh*dy)); await Task.Delay(150);
   for(var i=0;i<3;i++){
    await Js("__f.length=0;__m.length=0;__lit=0"); p.Open(IntPtr.Zero); await Task.Delay(700); var fo=await Js("__f.join(' ')"); var a=await At(); var mo=await Js("__m.length+': '+__m.slice(0,5).concat('..',__m.slice(-3)).join(' ')");
    T($"{pg} -{dx},{dy} open {i}: selection as it was",a==(i==0||pg=="home"?0:0),$"at {a} moves[{fo}] mouse {mo}");

    await Js("__f.length=0;__m.length=0"); p.Close(true); await Task.Delay(600); var b=await At(); T($"{pg} -{dx},{dy} close {i}: selection as it was",a==b&&await Js("__f.length")=="0",$"{a}>{b} moves[{await Js("__f.join(' ')")}] mouse {await Js("__m.length+': '+__m.slice(0,5).concat('..',__m.slice(-3)).join(' ')")}"); events+=int.Parse(await Js("__m.length")); var lit=int.Parse(await Js("__lit")); lits+=lit; T($"{pg} -{dx},{dy} {i}: nothing lights up under the pointer",lit==0,lit+"");
   }}
  // a real movement still chooses
  await Js("openPage('home');closedAt=null"); SetCursorPos(sw-200,40); await Js("__lit=0"); p.Open(IntPtr.Zero); await Task.Delay(900); for(var i=0;i<60;i++){mouse_event(1,0,6,0,0);await Task.Delay(12);} await Task.Delay(200); var r=await At(); T("a real movement chooses",r>0,r+" "+await Js("__m.slice(-4).join(' ')")); T("and lights up",await Js("__lit")!="0",await Js("__lit")); Console.WriteLine($"T TOTAL events {events}, lit {lits}");
  p.Close(true); await Task.Delay(400); Console.WriteLine("T DONE bad "+bad);
 }}
