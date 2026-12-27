using System; using System.Diagnostics; using System.IO; using System.Linq; using System.Threading;
namespace Sidebar;
/// A stand-in for Steam: steam.exe runs, and each further one writes down what it was told and ends, some slower than others.
static class SteamOrder {
 static string F=>Path.Combine(Path.GetTempPath(),"steamtold.txt");
 public static void Told(string url){ var t=Environment.TickCount64; Thread.Sleep(new Random().Next(0,250)); for(var i=0;i<50;i++)try{File.AppendAllText(F,$"{url.Split('/').Last()} {Environment.TickCount64}\n");return;}catch{Thread.Sleep(5);} }
 public static void Run(){
  var exe=Path.Combine(AppContext.BaseDirectory,"steam.exe"); using var steam=Process.Start(exe,"stay")!; Thread.Sleep(1500);
  foreach(var old in new[]{true,false}){
   int wrong=0,shortPause=0,rounds=20; var sample=""; Action<bool> change; IDisposable d;
   if(old){var x=new OldSteamInput{SeesController=_=>true};change=x.PanelChanged;d=x;}else{var x=new SteamInput{SeesController=_=>true};change=x.PanelChanged;d=x;}
   Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam").SetValue("RunningAppID",1237950);
   for(var i=0;i<rounds;i++){ try{File.Delete(F);}catch{} change(true); Thread.Sleep(i%2==0?1200:150); change(false); Thread.Sleep(150); change(false); Thread.Sleep(3800);
    var l=File.Exists(F)?File.ReadAllLines(F).Select(q=>q.Split(' ')).ToArray():[]; var told=string.Join(" ",l.Select(q=>q[0])); if(told!="1157970 1237950 0")wrong++; var gap=l.Length>=2?long.Parse(l[^1][1])-long.Parse(l[^2][1]):-1; if(gap<400)shortPause++; if(i<6)sample+=$"[{told} | {gap} ms] "; }
   // quick back and forth: the last word must be "whatever is in front"
   var stuck=0; for(var i=0;i<8;i++){ try{File.Delete(F);}catch{} for(var k=0;k<4;k++){change(true);Thread.Sleep(130+60*k);change(false);Thread.Sleep(260);change(false);Thread.Sleep(100);} Thread.Sleep(4500); if(File.ReadAllLines(F).LastOrDefault()?.Split(' ')[0]!="0")stuck++; }
   Console.WriteLine($"T {(old?"before":"after ")} wrong order {wrong}/{rounds}, pause too short {shortPause}/{rounds}, quick back and forth ended wrong {stuck}/8  {sample}");
   d.Dispose(); }
  try{steam.Kill();}catch{} }}
