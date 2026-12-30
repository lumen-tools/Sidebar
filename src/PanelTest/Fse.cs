using System.Diagnostics; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32;
namespace Sidebar;
/// Can this Windows be brought into Xbox mode without a restart?
static class FseTest {
 [StructLayout(LayoutKind.Sequential)] struct Update{public uint Id,Priority,State,StateOptions;public uint Variant,PayloadKind,Payload,Operation;}
 [DllImport("ntdll.dll")] static extern int RtlSetFeatureConfigurations(ref ulong stamp,uint type,Update[] u,int count);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr LoadLibraryW(string n); [DllImport("kernel32.dll",CharSet=CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr m,string n);
 [DllImport("user32.dll")] static extern void keybd_event(byte v,byte s,uint f,IntPtr e);
 static void I(string s)=>Console.WriteLine("T     "+s);
  [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int SetFn();
 [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
 public static void Shot(string n){ try{ Directory.CreateDirectory(@"C:\shots"); var q=Process.Start(new ProcessStartInfo("powershell",$"-NoProfile -Command \"Add-Type -A System.Drawing;$b=New-Object Drawing.Bitmap {GetSystemMetrics(0)},{GetSystemMetrics(1)};$g=[Drawing.Graphics]::FromImage($b);$g.CopyFromScreen(0,0,0,0,$b.Size);$b.Save('C:\\shots\\{n}.png')\""){UseShellExecute=false,CreateNoWindow=true}); q!.WaitForExit(8000); }catch(Exception e){I("shot "+e.Message);} }
 public static void Down(byte b)=>keybd_event(b,0,0,0); public static void Up(byte b)=>keybd_event(b,0,2,0);
 public static void Keys(params byte[] k){ foreach(var b in k){keybd_event(b,0,0,0);Thread.Sleep(60);} foreach(var b in Enumerable.Reverse(k)){keybd_event(b,0,2,0);Thread.Sleep(60);} }
 public static void Prepare(){
  using(var v=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")!) I($"Windows {v.GetValue("CurrentBuild")}.{v.GetValue("UBR")} {v.GetValue("EditionID")}");
  var u=new uint[]{52580392,50902630,59765208}.Select(i=>new Update{Id=i,Priority=8,State=2,Operation=3}).ToArray();
  foreach(var type in new uint[]{1,0}){ ulong stamp=0; I($"features type {type}: 0x{RtlSetFeatureConfigurations(ref stamp,type,u,u.Length):X8}"); }
  using(var k=Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\OEM")) k.SetValue("DeviceForm",46,RegistryValueKind.DWord);
  var apps=Process.Start(new ProcessStartInfo("powershell","-NoProfile -Command \"Get-AppxPackage | Where-Object { $_.Name -match 'Xbox|Gaming' } | ForEach-Object { $_.Name + ' ' + $_.Version + ' ' + $_.PackageFamilyName }\""){RedirectStandardOutput=true,UseShellExecute=false})!; foreach(var l in apps.StandardOutput.ReadToEnd().Split('\n'))if(l.Trim().Length>0)I("app "+l.Trim());
  foreach(var p in Process.GetProcessesByName("WWAHost"))try{p.Kill();}catch{}
  using(var g=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GamingConfiguration")){ g.SetValue("GamingHomeApp","Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App"); }
  foreach(var p in Process.GetProcessesByName("explorer"))try{p.Kill();}catch{} Thread.Sleep(4000); if(Process.GetProcessesByName("explorer").Length==0)Process.Start("explorer.exe"); Thread.Sleep(9000);
 }
 public static bool Leave(){ for(var i=0;i<4&&XboxMode.Active;i++){ Keys(0x5B,0x7A); Thread.Sleep(5000); for(var j=0;j<4&&XboxMode.Active;j++){ var f=Path.GetFileName(Native.GetProcessPath(Native.PidOf(Native.GetForegroundWindow()))??""); I($"leaving {i}.{j}: active {XboxMode.Active}, in front {f}"); if(f!="GameBar.exe")break; Shot($"leave{i}{j}"); if(j>0)Keys(0x28); Keys(0x0D); Thread.Sleep(4000); } } return !XboxMode.Active; }
 public static bool Enter(){
  using(var v=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")!) I($"Windows {v.GetValue("CurrentBuild")}.{v.GetValue("UBR")} {v.GetValue("EditionID")}");
  var u=new uint[]{52580392,50902630,59765208}.Select(i=>new Update{Id=i,Priority=8,State=2,Operation=3}).ToArray();
  foreach(var type in new uint[]{1,0}){ ulong stamp=0; I($"features type {type}: 0x{RtlSetFeatureConfigurations(ref stamp,type,u,u.Length):X8}"); }
  using(var k=Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\OEM")) k.SetValue("DeviceForm",46,RegistryValueKind.DWord);
  var apps=Process.Start(new ProcessStartInfo("powershell","-NoProfile -Command \"Get-AppxPackage | Where-Object { $_.Name -match 'Xbox|Gaming' } | ForEach-Object { $_.Name + ' ' + $_.Version + ' ' + $_.PackageFamilyName }\""){RedirectStandardOutput=true,UseShellExecute=false})!; foreach(var l in apps.StandardOutput.ReadToEnd().Split('\n'))if(l.Trim().Length>0)I("app "+l.Trim());
  foreach(var p in Process.GetProcessesByName("WWAHost"))try{p.Kill();}catch{}
  using(var g=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GamingConfiguration")){ g.SetValue("GamingHomeApp","Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App"); }
  var dll=LoadLibraryW("api-ms-win-gaming-experience-l1-1-0.dll"); I($"dll {dll!=0}; "+string.Join(" ",new[]{"IsGamingFullScreenExperienceActive","SetGamingFullScreenExperience","TrySetGamingFullScreenExperience","EnterGamingFullScreenExperience","RegisterGamingFullScreenExperienceChangeNotification"}.Select(n=>n+"="+(GetProcAddress(dll,n)!=0))));
  bool Is()=>XboxMode.Active; I("active before: "+Is());
  foreach(var p in Process.GetProcessesByName("explorer"))try{p.Kill();}catch{} Thread.Sleep(4000); if(Process.GetProcessesByName("explorer").Length==0)Process.Start("explorer.exe"); Thread.Sleep(9000); I("explorer "+Process.GetProcessesByName("explorer").Length);
  if(GetProcAddress(dll,"SetGamingFullScreenExperience") is var set&&set!=0){ var fn=Marshal.GetDelegateForFunctionPointer<SetFn>(set); var t=new Thread(()=>I($"SetGamingFullScreenExperience: 0x{fn():X8}")){IsBackground=true}; t.Start();
   for(var j=0;j<40&&!Is();j++){ Thread.Sleep(1000); if(j is 5 or 10 or 15&&Path.GetFileName(Native.GetProcessPath(Native.PidOf(Native.GetForegroundWindow()))??"")=="GameBar.exe")Keys(0x0D); if(j%8==4){ Shot("set"+j); var f0=Native.GetForegroundWindow(); I($"{j}s: active {Is()}, call ended {!t.IsAlive}, in front {Path.GetFileName(Native.GetProcessPath(Native.PidOf(f0))??"")} {Native.ClassOf(f0)}"); if(!t.IsAlive&&j>8)break; } } }
  for(var i=0;i<2&&!Is();i++){ Keys(0x5B,0x7A); Thread.Sleep(6000); Shot("f11-"+i); var f=Native.GetForegroundWindow(); I($"Windows+F11: active {Is()}, in front {Path.GetFileName(Native.GetProcessPath(Native.PidOf(f))??"")} {Native.ClassOf(f)}"); if(!Is()&&i==1){Keys(0x0D);Thread.Sleep(3000);I("Enter: active "+Is());} }
  return Is();
 }
}
