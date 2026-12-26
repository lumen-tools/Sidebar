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
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint c);
  [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
  // Windows gives such a window a button in the taskbar: visible, without an owner, no tool window.
  public static bool InTaskbar(uint pid) {
    var found = false;
    EnumWindows((h, l) => { uint o; GetWindowThreadProcessId(h, out o); if (o == pid && IsWindowVisible(h) && GetWindow(h, 4) == IntPtr.Zero && (GetWindowLongW(h, -20) & 0x80) == 0) found = true; return true; }, IntPtr.Zero);
    return found;
  }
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
void main() { FragColor = vec4(params.RED, params.GREEN, (params.SourceSize.x < params.OutputSize.x * 0.75 ? 1.0 : 0.0) + texture(Source, vTexCoord).b * 0.0001, 1.0); }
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
# Moves the pixel size up and down while the shader runs.
function Set-PixelSizes($name) {
  for ($i = 1; $i -le 20; $i++) {
    $px = if ($i % 2) { 2.5 } else { 1 }
    [T]::Send($run.Id, "pixelsize $($px.ToString([Globalization.CultureInfo]::InvariantCulture))`nbilinear $($i % 2)"); Start-Sleep -Milliseconds 300
    if ($run.HasExited) { Crash; throw "WinGlass ended ($name, change $i, code $($run.ExitCode))" }
  }
  Write-Host "20 changes of the pixel size -> $name"
}
function Check($step, $r, $g, $b) {
  $c = Pixel $step
  if ($run.HasExited -or [math]::Abs($c.R - $r) -gt 15 -or [math]::Abs($c.G - $g) -gt 15 -or [math]::Abs($c.B - $b) -gt 15) { Crash; throw "wrong picture: $step, expected $r,$g,$b" }
}
# A shader of the library first.
$library = (Get-Content -Raw (Profile "a" "1" "")) -replace 'ShaderPath "[^"]*"', "ShaderCategory `"crt-vibe`"`r`nShaderName `"notexture-any-game`""
[IO.File]::WriteAllText("$data\l.sgp", $library)
$run = Start-Process $Exe -ArgumentList "-embedded `"$data`" -fullscreen `"$data\l.sgp`"" -PassThru; $null = $run.Handle
$since = [Diagnostics.Stopwatch]::StartNew()
while ($since.Elapsed.TotalSeconds -lt 12) { if ([T]::InTaskbar($run.Id)) { throw "WinGlass gets a taskbar button ($($since.ElapsedMilliseconds) ms after its start)" } }
Write-Host "panel after its start -> no taskbar button"
Set-PixelSizes "library"
$run.Kill(); Start-Sleep 2
$a = Profile "a" "1" 'Param-0-RED "1"'
$run = Start-Process $Exe -ArgumentList "-embedded `"$data`" -monitor `"$([Windows.Forms.Screen]::PrimaryScreen.DeviceName)`" -fullscreen `"$a`"" -PassThru; $null = $run.Handle
Start-Sleep 12
Check "RED 1 from the profile, GREEN 1 from the preset" 255 255 0
Set-PixelSizes "imported"
Start-Sleep 1; Check "the same after it" 255 255 0
[T]::Send($run.Id, "pixelsize 2.5`nbilinear 1"); Start-Sleep 2
Check "pixel size 2.5" 255 255 255
[T]::Send($run.Id, "param GREEN 0"); Start-Sleep 2
Check "GREEN 0 live" 255 0 255
# WinGlass's Input and Output menus, live, as Sidebar sends them: each keeps the picture, and all go back.
foreach ($change in "fliph 1", "flipv 1", "vertical 1", "vertical 0", "aspect 1.2", "aspect 1.33", "aspect 0", "aspect 1", "scale 150", "scale 50", "scale Free",
                    "crop 10 20 30 40", "crop 0 0 0 0", "area 5 5 100 100", "area 0 0 0 0", "dpi 1", "dpi 0", "cursor 1", "cursor 0", "fps 2", "fps 1", "fliph 0", "flipv 0") {
  [T]::Send($run.Id, $change); Start-Sleep -Milliseconds 700
  if ($run.HasExited) { Crash; throw "WinGlass ended: $change (code $($run.ExitCode))" }
}
Start-Sleep 1; Check "after every menu option" 255 0 255
[T]::Send($run.Id, "param #0-GREEN 1"); Start-Sleep 2; Check "GREEN 1 in pass 0" 255 255 255
[T]::Send($run.Id, "param #5-GREEN 0"); Start-Sleep 2; Check "no pass 5: unchanged" 255 255 255
[T]::Send($run.Id, "param GREEN 0"); Start-Sleep 1
$shot = "$dir\snapshot.png"; [T]::Send($run.Id, "snapshot $shot"); Start-Sleep 3
$png = New-Object Drawing.Bitmap $shot; $c = $png.GetPixel([int]($png.Width / 2), [int]($png.Height / 2)); Write-Host "snapshot -> $($png.Width)x$($png.Height) $($c.R),$($c.G),$($c.B)"; $png.Dispose()
if ($c.R -lt 240 -or $c.G -gt 15) { throw "wrong snapshot" }
$found = "$env:TEMP\devices.json"
$p = Start-Process $Exe -ArgumentList "-embedded `"$data`" -devices `"$found`"" -PassThru
if (!$p.WaitForExit(30000)) { $p.Kill(); throw "devices hangs" }
Write-Host "devices -> $([IO.File]::ReadAllText($found))"; $null = [IO.File]::ReadAllText($found) | ConvertFrom-Json
# Sidebar's panel lies over WinGlass: a changed pixel size or filter must not bring WinGlass in front of it.
$over = "$env:TEMP\panel.ps1"
@'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$f = New-Object Windows.Forms.Form
$f.FormBorderStyle = "None"; $f.StartPosition = "Manual"; $f.Location = "0,0"; $f.Size = "200,200"; $f.TopMost = $true; $f.BackColor = [Drawing.Color]::FromArgb(10, 200, 60)
[Windows.Forms.Application]::Run($f)
'@ | Set-Content -Encoding ascii $over
$panel = Start-Process powershell -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-WindowStyle','Hidden','-File',"`"$over`"" -PassThru
Start-Sleep 8
function Corner($step) {
  $bmp = New-Object Drawing.Bitmap 1, 1
  [Drawing.Graphics]::FromImage($bmp).CopyFromScreen(100, 100, 0, 0, $bmp.Size)
  $c = $bmp.GetPixel(0, 0); Write-Host "$step -> $($c.R),$($c.G),$($c.B)"
  if ([math]::Abs($c.G - 200) -gt 15 -or $c.R -gt 40) { throw "the panel is not in front: $step" }
}
Corner "panel over the shader"
[T]::Send($run.Id, "pixelsize 2.5`nbilinear 0"); Start-Sleep 2
Corner "panel after bilinear off"
[T]::Send($run.Id, "pixelsize 4`nbilinear 1"); Start-Sleep 2
Corner "panel after pixel size 4"
$panel.Kill()
$run.Kill(); $window.Kill()
Write-Host "imported shaders work"
