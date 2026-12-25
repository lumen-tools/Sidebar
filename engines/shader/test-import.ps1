# Imports a shader file with the WinGlass just built, the way Sidebar does: -describe, then the shader over the screen
# with a parameter from the profile, then the profile loaded again. Run by the build: test-import.ps1 <WinGlass.exe>
param([string]$Exe)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class T {
  public delegate bool P(IntPtr h, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct C { public IntPtr d; public int n; public IntPtr p; }
  [DllImport("user32.dll")] static extern bool EnumWindows(P p, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint m, IntPtr w, ref C l, uint f, uint t, out IntPtr r);
  public static void Send(uint pid, string text) {
    var b = Encoding.UTF8.GetBytes(text); var m = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, m, b.Length);
    var c = new C { d = new IntPtr(0x53424152), n = b.Length, p = m };
    EnumWindows((h, l) => { uint o; GetWindowThreadProcessId(h, out o); IntPtr r; if (o == pid) SendMessageTimeoutW(h, 0x4A, IntPtr.Zero, ref c, 2, 5000, out r); return true; }, IntPtr.Zero);
  }
}
"@
$dir = Join-Path $env:TEMP "Shader Import ü"; New-Item -ItemType Directory -Force $dir | Out-Null
$data = Join-Path $env:TEMP "wg-data"
$slang = @'
#version 450
#pragma parameter RED "Red \"part\"" 0.0 0.0 1.0 0.1
#pragma parameter GREEN "Green part" 0.0 0.0 1.0 0.1
layout(push_constant) uniform Push { vec4 SourceSize; vec4 OriginalSize; vec4 OutputSize; uint FrameCount; float RED; float GREEN; } params;
layout(std140, set = 0, binding = 0) uniform UBO { mat4 MVP; } global;
#pragma stage vertex
layout(location = 0) in vec4 Position;
layout(location = 1) in vec2 TexCoord;
layout(location = 0) out vec2 vTexCoord;
void main() { gl_Position = global.MVP * Position; vTexCoord = TexCoord; }
#pragma stage fragment
layout(location = 0) in vec2 vTexCoord;
layout(location = 0) out vec4 FragColor;
layout(set = 0, binding = 2) uniform sampler2D Source;
void main() { FragColor = vec4(params.RED, params.GREEN, texture(Source, vTexCoord).b * 0.0001, 1.0); }
'@
[IO.File]::WriteAllText("$dir\own.slang", $slang)
[IO.File]::WriteAllText("$dir\own.slangp", "shaders = 1`nshader0 = own.slang`nfilter_linear0 = false`nGREEN = 1.0`n")
[IO.File]::WriteAllText("$dir\broken.slang", $slang.Replace("params.GREEN,", "params.NOTHING,"))
[IO.File]::WriteAllText("$dir\lost.slangp", "shaders = 1`nshader0 = nowhere/lost.slang`n")
function Describe($file) {
  $out = Join-Path $env:TEMP "described.json"; Remove-Item $out -ErrorAction Ignore
  $p = Start-Process $Exe -ArgumentList "-embedded `"$data`" -describe `"$dir\$file`" `"$out`"" -PassThru
  if (!$p.WaitForExit(120000)) { $p.Kill(); throw "describe $file hangs" }
  $text = [IO.File]::ReadAllText($out); Write-Host "$file -> $text"; $text | ConvertFrom-Json
}
$own = Describe "own.slangp"
if ($own.params.Count -ne 2 -or $own.params[0][1] -ne "RED" -or $own.params[1][5] -ne 1) { throw "wrong parameters" }
if ((Describe "own.slang").params[1][5] -ne 0) { throw "wrong default" }
if (!(Describe "broken.slang").error) { throw "no error for a broken shader" }
if (!(Describe "lost.slangp").missing) { throw "no error for a missing file" }

# The "game": over the whole screen WinGlass keeps itself out of screen capture, so the test could not see it there.
$game = "$env:TEMP\game.ps1"
@'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$f = New-Object Windows.Forms.Form
$f.Text = "SidebarTestGame"; $f.FormBorderStyle = "None"; $f.WindowState = "Maximized"; $f.BackColor = [Drawing.Color]::Blue
[Windows.Forms.Application]::Run($f)
'@ | Set-Content -Encoding ascii $game
$window = Start-Process powershell -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File',"`"$game`"" -PassThru
Start-Sleep 8

function Profile($name, $px, $extra) {
  $path = "$dir\own.slangp".Replace("\", "\\")
  [IO.File]::WriteAllText("$data\$name.sgp", "ProfileVersion `"1.1`"`r`nPixelSize `"$px`"`r`nBilinear `"0`"`r`nShaderPath `"$path`"`r`nCaptureWindow `"SidebarTestGame`"`r`nTransparent `"1`"`r`nFrameSkip `"1`"`r`n$extra`r`n")
  "$data\$name.sgp"
}
function Pixel($step) {
  $b = New-Object Drawing.Bitmap 1, 1
  $s = [Windows.Forms.Screen]::PrimaryScreen.Bounds
  [Drawing.Graphics]::FromImage($b).CopyFromScreen([int]($s.Width / 2), [int]($s.Height / 2), 0, 0, $b.Size)
  $c = $b.GetPixel(0, 0); Write-Host "$step -> $($c.R),$($c.G),$($c.B)"
  if (Test-Path "$data\import-error.txt") { Write-Host "import error -> $(Get-Content -Raw "$data\import-error.txt")" }
  if ($run) { $run.Refresh(); Write-Host "WinGlass -> exited $($run.HasExited), window $($run.MainWindowHandle) '$($run.MainWindowTitle)'" }
  $c
}
if ((Pixel "before").B -lt 240) { throw "the test window is not there" }
function Crash() {
  Get-WinEvent -FilterHashtable @{ LogName = "Application"; ProviderName = "Application Error"; StartTime = (Get-Date).AddMinutes(-5) } -ErrorAction SilentlyContinue |
    ForEach-Object { Write-Host "crash -> $($_.Message)" }
}
# Loads the profiles in turn, as moving the pixel size does, while the shader runs.
function Reload($name, $first, $second) {
  for ($i = 1; $i -le 10; $i++) {
    [T]::Send($run.Id, "profile $(if ($i % 2) { $second } else { $first })"); Start-Sleep -Milliseconds 1200
    if ($run.HasExited) { Crash; throw "WinGlass ended ($name, reload $i, code $($run.ExitCode))" }
  }
  Write-Host "10 reloads -> $name"
}
# A shader of the library first.
$library = (Get-Content -Raw (Profile "a" "1" "")) -replace 'ShaderPath "[^"]*"', "ShaderCategory `"crt-vibe`"`r`nShaderName `"notexture-any-game`""
[IO.File]::WriteAllText("$data\l1.sgp", $library); [IO.File]::WriteAllText("$data\l2.sgp", $library.Replace('PixelSize "1"', 'PixelSize "2"'))
$run = Start-Process $Exe -ArgumentList "-embedded `"$data`" -fullscreen `"$data\l1.sgp`"" -PassThru; $null = $run.Handle
Start-Sleep 12
Reload "library" "$data\l1.sgp" "$data\l2.sgp"
$run.Kill(); Start-Sleep 2
$a = Profile "a" "1" 'Param-0-RED "1"'
$run = Start-Process $Exe -ArgumentList "-embedded `"$data`" -fullscreen `"$a`"" -PassThru; $null = $run.Handle
Start-Sleep 12
$c = Pixel "RED 1, GREEN 1 from the preset"
if ($run.HasExited -or $c.R -lt 240 -or $c.G -lt 240 -or $c.B -gt 15) { Crash; throw "the imported shader is not on the screen" }
$b = Profile "b" "2" 'Param-0-GREEN "0"'
Reload "imported" $a $b
[T]::Send($run.Id, "profile $b"); Start-Sleep 3
$c = Pixel "loaded again: RED 0, GREEN 0, pixel size 2"
if ($run.HasExited -or $c.R -gt 15 -or $c.G -gt 15 -or $c.B -gt 15) { Crash; throw "the profile was not loaded again" }
[T]::Send($run.Id, "param RED 1"); Start-Sleep 2
$c = Pixel "RED 1 live"
if ($run.HasExited -or $c.R -lt 240 -or $c.G -gt 15) { Crash; throw "the parameter did not change live" }
$run.Kill(); $window.Kill()
Write-Host "imported shaders work"
