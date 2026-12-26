# Live Meter stays out of screen capture while Sidebar's shader covers the screen, and only then. Run by the build:
# test-shader.ps1 <LiveMeter.exe> <WinGlass.exe>
param([string]$Meter, [string]$Shader)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class L {
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string t);
  [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  public struct R { public int l, t, r, b; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] public static extern bool GetWindowDisplayAffinity(IntPtr h, out uint a);
}
"@
$data = Join-Path $env:TEMP "lm-wg"; New-Item -ItemType Directory -Force $data | Out-Null
$screen = [Windows.Forms.Screen]::PrimaryScreen.DeviceName
[IO.File]::WriteAllText("$data\s.sgp", "ProfileVersion `"1.1`"`r`nPixelSize `"1`"`r`nShaderCategory `"general`"`r`nShaderName `"none`"`r`nTransparent `"1`"`r`nCaptureDesktop `"$($screen.Replace('\','\\'))`"`r`n")
$lm = Start-Process $Meter -ArgumentList "--embedded" -PassThru; Start-Sleep 4
[L]::PostMessageW([L]::FindWindowW("SidebarLiveMeter", [NullString]::Value), 0x800A, [IntPtr]2, [IntPtr]::Zero) | Out-Null
function Check([uint32]$expected, $step) {
  Start-Sleep 3
  $a = [uint32]99; $w = [L]::FindWindowW("LiveMeterOverlay", [NullString]::Value)
  $lm.Refresh(); if ($lm.HasExited) { throw "Live Meter ended (code $($lm.ExitCode)): $step" }
  if ($w -eq [IntPtr]::Zero -or -not [L]::GetWindowDisplayAffinity($w, [ref]$a)) { throw "no Live Meter window: $step" }
  Write-Host "$step -> $a"; if ($a -ne $expected) { throw "wrong: $step, expected $expected" }
}
Check 0 "without the shader"
# Its three sizes, live: each larger than the one before.
$last = 0
foreach ($size in 0, 1, 2) {
  [L]::PostMessageW([L]::FindWindowW("SidebarLiveMeter", [NullString]::Value), 0x800B, [IntPtr]$size, [IntPtr]::Zero) | Out-Null; Start-Sleep 1
  $r = New-Object L+R; [L]::GetWindowRect([L]::FindWindowW("LiveMeterOverlay", [NullString]::Value), [ref]$r) | Out-Null
  Write-Host "size $($size + 1) -> $($r.r - $r.l) x $($r.b - $r.t)"; if ($r.b - $r.t -le $last) { throw "size $($size + 1) is not larger" }
  $last = $r.b - $r.t
}
$wg = Start-Process $Shader -ArgumentList "-embedded `"$data`" -monitor `"$screen`" -fullscreen `"$data\s.sgp`"" -PassThru; Start-Sleep 10
Check 0x11 "with the shader"
$wg.Kill(); $wg.WaitForExit()
Check 0 "after the shader"
$lm.Kill()
