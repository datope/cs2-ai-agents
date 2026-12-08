param([string]$Map = 'de_dust2', [string]$Rcon = 'aipass', [int]$Port = 27016, [switch]$KeepMetamod)  # 27015/tcp is taken by AppleMobileDeviceService
# Dedicated CS2 server on Dust 2 (sv_lan, -insecure). Console log: game\csgo\console.log
# Metamod is enabled in gameinfo.gi only for the server start, then the original file is restored so the CS2 CLIENT can still launch.
. "$PSScriptRoot\common.ps1"
$cs2 = Get-CimInstance Win32_Process -Filter "Name='cs2.exe'"
if ($cs2 | Where-Object { $_.CommandLine -notmatch '-dedicated' }) {
    throw 'CS2 client is running and locks gameinfo.gi - close it, start the server, then launch the client'
}
if ($cs2 | Where-Object { $_.CommandLine -match '-dedicated' }) {
    throw 'a dedicated server is already running - stop it first (Get-Process cs2 | Stop-Process)'
}
& "$PSScriptRoot\gameinfo.ps1" -Mode server
$exe = Join-Path $CsGame 'bin\win64\cs2.exe'
$p = Start-Process $exe -WorkingDirectory (Split-Path $exe) -PassThru -RedirectStandardOutput "$Root\logs\ds_now.out" -RedirectStandardError "$Root\logs\ds_now.err" -ArgumentList @(
  '-dedicated','-insecure','-allow_third_party_software','-condebug','-usercon',
  '+exec','ai.cfg','+map',$Map,'-port',"$Port",'+rcon_password',$Rcon)
if (-not $KeepMetamod) {
    # wait until CSSharp finished loading, then give the client its original gameinfo.gi back
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline -and -not $p.HasExited) {
        Start-Sleep 2
        if (Select-String -Path "$Root\logs\ds_now.err" -Pattern 'CounterStrikeSharp.API Loaded Successfully' -Quiet -ErrorAction SilentlyContinue) { break }
    }
    Start-Sleep 5
    & "$PSScriptRoot\gameinfo.ps1" -Mode client
}
"server pid $($p.Id) on port $Port; log: logs\ds_now.out"
