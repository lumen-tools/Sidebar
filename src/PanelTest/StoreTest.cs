using System.IO; using System.Linq; using System.Text.Json;
namespace Sidebar;
/// Profiles of earlier versions, the shader's default input and the suggested file name.
static class StoreTest {
 static void T(string n,bool ok,string x=""){Console.WriteLine($"T {(ok?"ok ":"BAD")} store: {n} {x}");Console.Out.Flush();}
 public static void Run(){ Directory.CreateDirectory(AppPaths.DataDir); var f=Path.Combine(AppPaths.DataDir,"profiles.json"); try{
  ProfileStore With(string json){ File.WriteAllText(f,json); return new ProfileStore(); }
  File.Delete(f); var s=new ProfileStore(); T("new installation: Game",s.Effective(null).ShaderScope=="game"&&ShaderProfile.Clone(s.Effective(null))&&ShaderProfile.Scale(s.Effective(null))=="Free");
  foreach(var v in new[]{9,10}){ s=With("{\"Version\":"+v+",\"Global\":{\"Shader\":false,\"ShaderScope\":\"global\",\"ShaderScale\":\"150\",\"ShaderMode\":\"glass\",\"ShaderPixelSize\":\"2\",\"FpsLimit\":\"40\"},\"Games\":{\"on.exe\":{\"UsePerGame\":true,\"Settings\":{\"Shader\":true,\"ShaderScope\":\"global\",\"ShaderScale\":\"150\"}},\"off.exe\":{\"UsePerGame\":true,\"Settings\":{\"Shader\":false,\"ShaderScope\":\"global\"}},\"game.exe\":{\"UsePerGame\":true,\"Settings\":{\"Shader\":true,\"ShaderScope\":\"game\",\"ShaderScale\":\"200\"}}}}");
   var g=s.Effective(null); T($"version {v}, shader off: Game",g.ShaderScope=="game"&&g.ShaderScale==""&&g.ShaderMode==""&&g.ShaderPixelSize=="2"&&g.FpsLimit=="40",$"{g.ShaderScope} '{g.ShaderScale}' '{g.ShaderMode}' {g.ShaderPixelSize} {g.FpsLimit}");
   T($"version {v}, game with the shader on keeps Desktop",s.Effective("on.exe") is {ShaderScope:"global",ShaderScale:"150",Shader:true}); T($"version {v}, game with the shader off: Game",s.Effective("off.exe").ShaderScope=="game"); T($"version {v}, game with Game unchanged",s.Effective("game.exe") is {ShaderScope:"game",ShaderScale:"200",Shader:true});
   T($"version {v}, saved as 11",JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("Version").GetInt32()==11); s.TrySet(null,"shaderScope",JsonDocument.Parse("\"global\"").RootElement); T($"version {v}, Desktop chosen stays after a restart",new ProfileStore().Effective(null).ShaderScope=="global"); s.ResetAll(); T($"version {v}, reset: Game",new ProfileStore().Effective(null).ShaderScope=="game"); }
  foreach(var (id,px,want) in new[]{("retro-crisis/1080p-Flat/RC GDV-NTSC - PS2 - Dirty","2","retro-crisis-ps2-dirty-2x"),("crt/newpixie-crt","3","newpixie-crt-3x"),("lola-retro/systems-flat/playstation-2","2.5","lola-retro-playstation-2-2.5x"),("Imported/C:\\Shaders\\My CRT.slangp","1","my-crt-1x")}){ var got=ShaderProfile.FileName(new PanelSettings{ShaderPreset=id,ShaderPixelSize=px}); T("name of "+id,got==want,got); }
 } finally { try{File.Delete(f);}catch{} } }
}
