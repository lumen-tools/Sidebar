using System.Buffers.Binary; using System.Collections.Concurrent; using System.Diagnostics; using System.IO; using System.Net; using System.Net.Sockets; using System.Text;
namespace Sidebar;
/// For tests: an Xbox Series controller on a USB cable (GIP), made in software and plugged in through USB/IP, so Windows' own xboxgip driver runs it.
/// How it announces itself: GP2040-CE (MIT, Open Stick Community).
sealed class GipPad : IDisposable {
 static void I(string s)=>Console.WriteLine("T     "+s);
 static byte[] H(string s)=>Convert.FromHexString(s.Replace(" ",""));
 readonly byte[] Dev=H("12 01 0002 FF47D0 40 5E04 120B 0905 01 02 03 01"), Cfg;
 static readonly byte[] Cfg1=H("09 02 2000 01 01 00 A0 FA 09 04 00 00 02 FF47D0 00 07 05 81 03 4000 04 07 05 01 03 4000 04");
 static readonly byte[] Compat=H("28000000 0001 0400 01 00000000000000 00 01 5847495031300000 0000000000000000 000000000000");
 static readonly byte[] Cfg3=H("09 02 4900 03 01 00 A0 FA 09 04 00 00 02 FF47D0 00 07 05 01 03 4000 04 07 05 81 03 4000 04 09 04 01 00 00 FF47D0 00 09 04 01 01 02 FF47D0 00 07 05 02 01 E400 01 07 05 82 01 4000 01 09 04 02 00 00 FF47D0 00");
 readonly byte[] Hello=H("7EED828BEC970000 5E04 120B 0100 0200 0000 0000 0100 0100 0100 0100");
 static readonly byte[] Meta=H("10000100000000000000000000 00B400".Replace(" ","")+"750016001B001C002200270044000000000000000000010100020000050102030407040104050A011A0057696E646F77732E58626F782E496E7075742E47616D6570616403"+"56FF7697FD9B8145AD45B645BBA526D6"+"2C402E08DF07E145A5ABA3127AF197B5"+"E71FF3B88673E940A9F82F21263ACFB7"+"02"+"1700200E00010010000000000000000000000000000000"+"1700093C00010008000000000000000000000000000000");
 readonly TcpListener _l=new(IPAddress.Loopback,3240); NetworkStream? _s; readonly object _g=new(); readonly Queue<uint> _in=new(); readonly Queue<byte[]> _out=new(); byte _seq=1; volatile bool _run=true,_asked,_on; public readonly ConcurrentQueue<string> Heard=new(); byte[] _state=new byte[14];
 readonly bool _x; byte[] _r=new byte[20]; public void Set360(ushort b){ _r=new byte[20]; _r[1]=0x14; _r[2]=(byte)b; _r[3]=(byte)(b>>8); Send(_r.ToArray()); }
 readonly bool _once; readonly int _vid,_pid,_speed; public int Reads,Told;
 public GipPad(int vid=0x045E,int pid=0x0B12,bool three=false,int speed=2,bool once=false,bool x360=false){ _x=x360; if(x360)Array.Copy(H("12 01 0002 FFFFFF 08 5E04 8E02 1401 01 02 03 01"),Dev,18); _once=once; _vid=vid;_pid=pid;_speed=speed; Cfg=x360?H("09 02 3100 01 01 00 80 FA 09 04 00 00 02 FF5D01 00 11 21 00 01 01 25 81 14 00 00 00 00 13 01 08 00 00 07 05 81 03 2000 04 07 05 01 03 2000 08"):three?Cfg3:Cfg1; foreach(var (b,o) in new[]{(Dev,8),(Hello,8)}){ b[o]=(byte)vid;b[o+1]=(byte)(vid>>8);b[o+2]=(byte)pid;b[o+3]=(byte)(pid>>8);} _l.Start(); new Thread(Serve){IsBackground=true}.Start(); }
 static void Fill(NetworkStream s,byte[] b)=>s.ReadExactly(b);
 static void W32(byte[] b,int o,uint v)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o),v); static void W16(byte[] b,int o,ushort v)=>BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o),v); static uint R32(byte[] b,int o)=>BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
 byte[] Info(){ var b=new byte[312]; Encoding.ASCII.GetBytes("/sys/devices/test/usb1/1-1").CopyTo(b,0); Encoding.ASCII.GetBytes("1-1").CopyTo(b,256); W32(b,288,1); W32(b,292,2); W32(b,296,(uint)_speed); W16(b,300,(ushort)_vid); W16(b,302,(ushort)_pid); W16(b,304,0x0509); b[306]=0xFF;b[307]=(byte)(_x?0xFF:0x47);b[308]=(byte)(_x?0xFF:0xD0);b[309]=1;b[310]=1;b[311]=Cfg[4]; return b; }
 void Serve(){ while(_run)try{ var c=_l.AcceptTcpClient(); c.NoDelay=true; var s=c.GetStream(); var h=new byte[8]; Fill(s,h); var code=(h[2]<<8)|h[3];
   if(code==0x8005){ var r=new byte[12]; r[0]=1;r[1]=0x11;r[3]=5; W32(r,8,1); s.Write(r); s.Write(Info()); s.Write(_x?new byte[]{0xFF,0x5D,1,0}:new byte[]{0xFF,0x47,0xD0,0}); s.Flush(); c.Close(); continue; }
   if(code==0x8003){ Fill(s,new byte[32]); var r=new byte[8]; r[0]=1;r[1]=0x11;r[3]=3; s.Write(r.Concat(Info()).ToArray()); _s=s; new Thread(()=>{try{Urbs(s);}catch(Exception e){ if(_run)Heard.Enqueue("ended: "+e.Message);} }){IsBackground=true}.Start(); }
  }catch(Exception e){ if(_run)Heard.Enqueue("serve: "+e.Message); } }
 void Ret(uint seq,int status,byte[]? data,int length){ var b=new byte[48+(data?.Length??0)]; W32(b,0,3);W32(b,4,seq);W32(b,20,unchecked((uint)status));W32(b,24,(uint)length); W32(b,32,0); data?.CopyTo(b,48); lock(_g)_s!.Write(b); }
 void Urbs(NetworkStream s){ var h=new byte[48]; while(_run){ Fill(s,h); uint cmd=R32(h,0),seq=R32(h,4),dir=R32(h,12),ep=R32(h,16); int len=(int)R32(h,24);
   if(cmd==2){ var un=R32(h,20); bool was; lock(_g){ was=_in.Contains(un); if(was){var k=_in.Where(x=>x!=un).ToArray(); _in.Clear(); foreach(var x in k)_in.Enqueue(x);} } var b=new byte[48]; W32(b,0,4);W32(b,4,seq);W32(b,20,was?unchecked((uint)-104):0); lock(_g)s.Write(b); continue; }
   var data=dir==0&&len>0?new byte[len]:null; if(data!=null)Fill(s,data);
   if(ep==0)Control(seq,h.AsSpan(40,8).ToArray(),dir,len); else if(dir==1){ Reads++; if((ep&15)!=1){ continue; } lock(_g)_in.Enqueue(seq); if(!_on){_on=true; Heard.Enqueue("reads from the controller, "+len); if(!_x)new Thread(Announce){IsBackground=true}.Start();} Pump(); } else { Ret(seq,0,null,len); Packet(data!); } } }
 void Control(uint seq,byte[] q,uint dir,int len){ byte[]? a=null; var ok=true; int value=q[2]|q[3]<<8,index=q[4]|q[5]<<8;
   if(q[0]==0x80&&q[1]==6)a=(value>>8) switch{1=>Dev,2=>Cfg,3=>(value&255) switch{0=>new byte[]{4,3,9,4},1=>Str("Microsoft"),2=>Str("Controller"),3=>Str("3039373130383031323334"),0xEE when !_x=>H("12 03 4D00530046005400310030003000 20 00"),_=>null},_=>null};
   else if(q[0]==0xC0&&q[1]==0x20&&index==4)a=Compat; else if((q[0]&0x80)!=0&&q[1]==0)a=new byte[2]; else if(q[1]==9||q[1]==11||q[1]==1||q[1]==3){ Heard.Enqueue("set "+Convert.ToHexString(q)); } else ok=false;
   if(dir==1&&a==null)ok=false; if(!ok){ Heard.Enqueue("no answer to "+Convert.ToHexString(q)); Ret(seq,-32,null,0); return; } if(a!=null&&a.Length>len)a=a[..len]; Ret(seq,0,dir==1?a:null,dir==1?a!.Length:len); }
 static byte[] Str(string s){ var b=Encoding.Unicode.GetBytes(s); return new[]{(byte)(b.Length+2),(byte)3}.Concat(b).ToArray(); }
 void Announce(){ while(_run&&!_asked){ Send(Pack(2,0x20,Hello)); Thread.Sleep(500); while(_once&&_run&&!_asked)Thread.Sleep(100);} while(_run){ Thread.Sleep(8000); Send(Pack(3,0x20,new byte[]{0x80,0,0,0})); } }
 byte Seq(){ var v=_seq++; if(_seq==0)_seq=1; return v; }
 byte[] Pack(byte cmd,byte flags,byte[] d)=>new[]{cmd,flags,Seq(),(byte)d.Length}.Concat(d).ToArray();
 void Send(byte[] p){ if(!_run)return; try{ lock(_g)_out.Enqueue(p); Pump(); }catch(Exception e){ if(_run)Heard.Enqueue("send: "+e.Message);} }
 void Pump(){ lock(_g)while(_in.Count>0&&_out.Count>0){ var p=_out.Dequeue(); Ret(_in.Dequeue(),0,p,p.Length); } }
 void Packet(byte[] p){ Told++; if(_x)return; if(p.Length<4)return; Heard.Enqueue($"{p[0]:X2}/{p[1]:X2} {Convert.ToHexString(p.AsSpan(3,Math.Min(8,p.Length-3)))}");
   if((p[1]&0x10)!=0){ var got=(p[3]&0x7F); Send(new byte[]{1,0x20,p[2],9,0,p[0],0x20,(byte)got,0,0,0,0,0}); }
   if(p[0]==4){ _asked=true; var sent=0; var n=0; while(true){ var left=Meta.Length-sent; var take=Math.Min(left,0x3A); var first=n==0; var ack=take>0&&(first||(n+1)%5==0||left<=0x3A); var at=first?Meta.Length:sent; var small=take!=0&&at<0x80; var b=new List<byte>{4,(byte)(0xA0|(first?0x40:0)|(ack?0x10:0)),p[2],(byte)(take|(small?0x80:0)),(byte)(small?0:(at&0x7F)|0x80),(byte)(small?at:at>>7)}; b.AddRange(Meta.Skip(sent).Take(take)); Send(b.ToArray()); sent+=take; n++; if(take==0)break; } } }
 public void Set(bool a,short rx){ _state=new byte[14]; if(a)_state[0]=0x10; BinaryPrimitives.WriteInt16LittleEndian(_state.AsSpan(10),rx); Send(Pack(0x20,0,_state)); }
 static string Cmd(string f,string a){ var p=Process.Start(new ProcessStartInfo(f,a){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true})!; var o=p.StandardOutput.ReadToEndAsync(); var e=p.StandardError.ReadToEndAsync(); if(!p.WaitForExit(25000)){p.Kill();return "timeout";} return (o.Result+" "+e.Result).Replace("\r"," ").Replace("\n"," ").Trim()+" ("+p.ExitCode+")"; }
 public bool Plug(){ var exe=@"C:\Program Files\USBip\usbip.exe"; if(!File.Exists(exe)){I("usbip is not there");return false;} I("usbip attach: "+Cmd(exe,"attach -r 127.0.0.1 -b 1-1")); Thread.Sleep(7000);
   I("devices: "+Cmd("powershell","-NoProfile -Command \"Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -match 'PID_"+_pid.ToString("X4")+"' } | ForEach-Object { '['+$_.Status+' '+$_.Class+' '+$_.FriendlyName+' '+$_.InstanceId+' '+$_.Service+' '+$_.Problem+']' }\"")); foreach(var c in Heard.Take(60).Chunk(8))I("Windows said: "+string.Join(" | ",c)); return DriverPad.AllPaths().Count>0; }
 public static void Try(){ DriverPad.CountsAsReal=_=>true; foreach(var (n,v,p,t,sp,o) in new[]{("series, no security",0x045E,0x0B12,false,2,false),("one s, no security",0x045E,0x02EA,false,2,true)}.Concat(Array.Empty<(string,int,int,bool,int,bool)>())) try{ Go(n,v,p,t,sp,o); }catch(Exception e){I("EXC "+e.Message);} }
 static void Go(string n,int v,int p,bool t,int sp,bool o){ foreach(var _ in new[]{0,1}.Take(1))try{ //("series",0x045E,0x0B12,false,2,false),("series three interfaces",0x045E,0x0B12,true,2,false),("series three interfaces, hello once",0x045E,0x0B12,true,2,true),("one s three interfaces, hello once",0x045E,0x02EA,true,2,true)})try{
   I("---- "+n); using var g=new GipPad(v,p,t,sp,o); var ok=g.Plug(); I($"there {ok}, Windows read {g.Reads} times, told it {g.Told} things"); if(ok){ var hits=0; for(var i=0;i<10;i++){ g.Set(true,0); Thread.Sleep(100); for(uint k=0;k<4;k++)if(Native.XInputGetState(k,out var s)==0&&(s.Gamepad.wButtons&0x1000)!=0){hits++;break;} g.Set(false,0); Thread.Sleep(100);} I("A came through "+hits+"/10"); }
  }catch(Exception e){I("EXC "+e.Message);} }
 public void Dispose(){ I("usbip detach: "+Cmd(@"C:\Program Files\USBip\usbip.exe","detach -p 1")); _run=false; try{_l.Stop();_s?.Close();}catch{} }
}
