using System.Diagnostics; using System.IO; using System.Linq; using System.Collections.Generic; using System.Runtime.InteropServices;
namespace Sidebar;
/// A program of its own that reads controllers with GameInput as a game does: which it finds, and how often a press of X arrives at each and altogether.
static unsafe class GiCount {
 [DllImport("gameinput.dll")] static extern int GameInputCreate(out IntPtr gi);
 static IntPtr V(IntPtr o,int n)=>(*(IntPtr**)o)[n];
 static readonly List<IntPtr> Devs=new(); static string seen="";
 [UnmanagedCallersOnly(CallConvs=new[]{typeof(System.Runtime.CompilerServices.CallConvStdcall)})] static void OnDevice(ulong token,IntPtr ctx,IntPtr dev,ulong ts,uint now,uint before){ var i=((delegate* unmanaged[Stdcall]<IntPtr,IntPtr>)V(dev,3))(dev); var id=i==0?"?":$"{*(ushort*)(i+4):X4}:{*(ushort*)(i+6):X4}"; lock(Devs){ if((now&1)!=0){ if(!Devs.Contains(dev)){((delegate* unmanaged[Stdcall]<IntPtr,uint>)V(dev,1))(dev);Devs.Add(dev);} }else Devs.Remove(dev); seen+=((now&1)!=0?" +":" -")+id; } }
 static bool X(IntPtr gi,IntPtr dev){ IntPtr r; if(((delegate* unmanaged[Stdcall]<IntPtr,uint,IntPtr,IntPtr*,int>)V(gi,4))(gi,0x40000,dev,&r)<0||r==0)return false; var s=stackalloc uint[7]; var ok=((delegate* unmanaged[Stdcall]<IntPtr,uint*,byte>)V(r,22))(r,s)!=0; ((delegate* unmanaged[Stdcall]<IntPtr,uint>)V(r,2))(r); return ok&&(s[0]&16)!=0; }
 public static void Run(string file,int seconds){ try{ var hr=GameInputCreate(out var gi); if(hr<0||gi==0){File.WriteAllText(file,$"GameInput 0x{hr:X8}");return;} ((delegate* unmanaged[Stdcall]<IntPtr,uint,void>)V(gi,21))(gi,0x40);
   ulong token; hr=((delegate* unmanaged[Stdcall]<IntPtr,IntPtr,uint,uint,uint,IntPtr,IntPtr,ulong*,int>)V(gi,9))(gi,0,0x40000,1,2,0,(IntPtr)(delegate* unmanaged[Stdcall]<ulong,IntPtr,IntPtr,ulong,uint,uint,void>)&OnDevice,&token);
   var n=new Dictionary<IntPtr,int>(); var was=new Dictionary<IntPtr,bool>(); var t=Stopwatch.StartNew(); var last="";
   while(t.Elapsed.TotalSeconds<seconds){ IntPtr[] all; string s; lock(Devs){all=Devs.Append(IntPtr.Zero).ToArray();s=seen;} foreach(var d in all){ var on=X(gi,d); if(on&&!was.GetValueOrDefault(d))n[d]=n.GetValueOrDefault(d)+1; was[d]=on; }
     var now=$"controllers {all.Length-1}, presses at each {string.Join("/",all.Take(all.Length-1).Select(d=>n.GetValueOrDefault(d)))}, altogether {n.GetValueOrDefault(IntPtr.Zero)}, came and went{s}, asked 0x{hr:X}"; if(now!=last)try{File.WriteAllText(file,now);last=now;}catch{} Thread.Sleep(3); } }catch(Exception e){ File.WriteAllText(file,"EXC "+e.Message); } }
}