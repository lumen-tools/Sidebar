# Waits for the parts of ONE Sidebar setup in this folder, checks them, installs them once and starts Sidebar. Then it ends.
param([int]$Hours = 6, [int]$Every = 15)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$out = Join-Path $here 'ergebnis.txt'
$name = 'Sidebar-Setup-2.5.2.exe'
function Say($t) { $l = (Get-Date -Format 'HH:mm:ss') + ' ' + $t; Write-Host $l; Add-Content -LiteralPath $out -Value $l -Encoding UTF8 }
$work = $null
try {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    Say "wartet, admin=$admin"
    if (-not $admin) { throw 'keine Administratorrechte' }
    Write-Host ''; Write-Host '  Alles gut. Du kannst jetzt gehen. Dieses Fenster bitte offen lassen.' -ForegroundColor Green; Write-Host ''
    # Only while this window is open: the device does not go to sleep by itself.
    $k = Add-Type -Name Awake -Namespace W -PassThru -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);'
    [void]$k::SetThreadExecutionState([uint32]2147483649)
    $done = Join-Path $here 'fertig.txt'
    $end = (Get-Date).AddHours($Hours)
    while (-not (Test-Path -LiteralPath $done)) {
        if ((Get-Date) -gt $end) { throw 'kein Setup gekommen, Zeit abgelaufen' }
        Start-Sleep -Seconds $Every
    }
    Start-Sleep -Seconds 3
    $want = (Get-Content -LiteralPath $done -Raw).Trim().ToLower()
    if ($want -notmatch '^[0-9a-f]{64}$') { throw 'fertig.txt enthaelt keine Pruefsumme' }
    # Put together where only administrators can write, so that what was checked is what is started.
    $work = Join-Path $env:ProgramFiles ('SidebarUpdate-' + [guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory $work)
    $exe = Join-Path $work $name
    $parts = @(Get-ChildItem -LiteralPath $here -Filter "$name.*" | Where-Object { $_.Name -match '\.exe\.\d{3}$' } | Sort-Object Name)
    $to = [IO.File]::Create($exe)
    try { foreach ($p in $parts) { $from = [IO.File]::OpenRead($p.FullName); try { $from.CopyTo($to) } finally { $from.Dispose() } } } finally { $to.Dispose() }
    $is = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLower()
    if ($is -ne $want) { throw "Pruefsumme falsch ($($parts.Count) Teile): $is" }
    Say "Pruefsumme stimmt, $($parts.Count) Teile, installiert"
    $p = Start-Process -FilePath $exe -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=`"$here\setup-log.txt`"" -PassThru
    $null = $p.Handle
    if (-not $p.WaitForExit(1200000)) { throw 'Setup nach 20 Minuten nicht fertig' }
    Say "Setup beendet, Code $($p.ExitCode)"
    if ($p.ExitCode -ne 0) { throw 'Setup nicht erfolgreich' }
    $app = Join-Path $env:ProgramFiles 'Sidebar'
    Say ('Version ' + (Get-Item -LiteralPath "$app\Sidebar.exe").VersionInfo.ProductVersion)
    Start-Process -FilePath "$app\SidebarStart.exe" -WorkingDirectory $app
    Start-Sleep -Seconds 40
    Say ('Sidebar laeuft: ' + [bool](Get-Process Sidebar -ErrorAction SilentlyContinue))
    Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -match 'VID_1A86&PID_E310|IG_0' } | ForEach-Object { Say "$($_.Status) $($_.InstanceId)" }
    Say 'FERTIG'
}
catch { Say "FEHLER: $_" }
finally { if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue } }
