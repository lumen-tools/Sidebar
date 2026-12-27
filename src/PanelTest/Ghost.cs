using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Nefarius.ViGEm.Client; using Nefarius.ViGEm.Client.Targets;
namespace Sidebar;
/// How a program that finds controllers with SDL (Steam does) sees the virtual one come: old way (half, then anew at once) and new way.
static class GhostTest {
 [DllImport("SDL3.dll")] static extern byte SDL_Init(uint f); [DllImport("SDL3.dll")] static extern void SDL_UpdateJoysticks(); [DllImport("SDL3.dll")] static extern IntPtr SDL_GetJoysticks(out int n);
 [DllImport("SDL3.dll")] static extern IntPtr SDL_OpenJoystick(uint id); [DllImport("SDL3.dll")] static extern byte SDL_JoystickConnected(IntPtr j); [DllImport("SDL3.dll")] static extern int SDL_GetJoystickPlayerIndex(IntPtr j); [DllImport("SDL3.dll")] static extern byte SDL_SetHint(string a,string b); [DllImport("SDL3.dll")] static extern void SDL_PumpEvents(); [DllImport("SDL3.dll")] static extern IntPtr SDL_GetError();
 static void I(string s)=>Console.WriteLine("T "+s);
 /// Like Steam: looks once a second, opens what is new, keeps it until SDL says that it is gone.
 public static void Watch(){ SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS","1"); SDL_SetHint("SDL_JOYSTICK_THREAD","1"); if(SDL_Init(0x2200)==0){Console.WriteLine("W SDL "+Marshal.PtrToStringUTF8(SDL_GetError()));return;} var open=new SortedDictionary<uint,IntPtr>(); var sw=Stopwatch.StartNew(); Console.WriteLine("W ready");
  while(sw.ElapsedMilliseconds<600000){ SDL_PumpEvents(); SDL_UpdateJoysticks(); var p=SDL_GetJoysticks(out var n); var ids=new List<uint>(); for(var i=0;i<n;i++)ids.Add((uint)Marshal.ReadInt32(p,i*4));
   foreach(var id in ids)if(!open.ContainsKey(id)){var j=SDL_OpenJoystick(id); Console.WriteLine($"W {sw.ElapsedMilliseconds} found {id} {(j==IntPtr.Zero?"NOT OPENED "+Marshal.PtrToStringUTF8(SDL_GetError()):"player "+SDL_GetJoystickPlayerIndex(j))}"); if(j!=IntPtr.Zero)open[id]=j;}
   foreach(var k in open.ToList())if(SDL_JoystickConnected(k.Value)==0){Console.WriteLine($"W {sw.ElapsedMilliseconds} gone {k.Key}");open.Remove(k.Key);} Console.WriteLine($"W now {open.Count} [{string.Join(",",open.Keys)}]"); Console.Out.Flush(); Thread.Sleep(1000);} }
 public static void Run(){ try{ var res=new SortedDictionary<string,int[]>();
  foreach(var c in new[]{"571-573: half, anew after 0.3 s","new: once","new: half all the same, anew after 4 s"}) for(var round=0;round<6;round++){
   var p=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"GameA.exe"),"sdlwatch"){RedirectStandardOutput=true,UseShellExecute=false})!; var lines=new List<string>(); p.OutputDataReceived+=(_,e)=>{if(e.Data!=null)lock(lines)lines.Add(e.Data);}; p.BeginOutputReadLine(); Thread.Sleep(2500+round*170);
   VirtualPad.PauseMs=c.StartsWith("571")?300:4000; VirtualPad.Half=null;
   if(c!="new: once"){ var cl=new ViGEmClient(); var h=cl.CreateXbox360Controller(); h.Connect(); Thread.Sleep(1000); cl.Dispose(); Thread.Sleep(VirtualPad.PauseMs); }
   var v=VirtualPad.PlugIn(q=>q.AutoSubmitReport=false); Thread.Sleep(4500); List<string> l; lock(lines)l=lines.ToList(); var now=l.LastOrDefault(x=>x.StartsWith("W now"))??"none"; var n=now.StartsWith("W now ")?int.Parse(now.Split(' ')[2]):-1;
   if(!res.TryGetValue(c,out var r))res[c]=r=new int[2]; r[1]++; if(n==1)r[0]++; I($"{c}, {round}: {string.Join(" | ",l.Where(x=>!x.StartsWith("W now")).Select(x=>x[2..]))} | {now[2..]}{(n==1?"":"   <== NOT EXACTLY ONE")}");
   v.Dispose(); p.Kill(); p.WaitForExit(); Thread.Sleep(800); }
  foreach(var k in res)I($"DONE ghost, {k.Key}: exactly one controller {k.Value[0]} of {k.Value[1]}");
 }catch(Exception e){I("EXC "+e);} } }
