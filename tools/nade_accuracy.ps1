# Accuracy test of "throw at a place" mode: throws at known distances from the flat calibration spot and compares with the real
# detonation point. Needs the server + plugin running (brain optional), bot b1 alive, bot_stop 1 / bot_dont_shoot 1 recommended.
param([string]$Bot = 'b1')
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$py = Join-Path $root '.venv\Scripts\python.exe'
$log = Join-Path $root 'logs\ds_now.out'
$sx = -2204; $sy = -728; $sz = 125

function Dev($cmds) { & $py -X utf8 -I tools\devcon.py @cmds | Out-Null }
function NadeLines { (Get-Content $log -Encoding UTF8 | Select-String '\[(nade|ai)\] .*(error=|failed)|nade_failed|\[nade\]').Count }

$plan = @(
  @('smoke','full',600), @('smoke','full',900), @('smoke','full',1200), @('smoke','full',1500),
  @('smoke','mid',400), @('smoke','mid',600), @('smoke','mid',800),
  @('smoke','short',150), @('smoke','short',200),
  @('flash','full',600), @('flash','full',800), @('flash','full',1000),
  @('molly','full',500), @('molly','full',800), @('molly','full',1100),
  @('he','full',600), @('he','full',900)
)
foreach ($t in $plan) {
  $type, $power, $dist = $t
  $before = (Get-Content $log -Encoding UTF8 | Select-String '\[nade\] ').Count
  Dev @("css_ainadept $Bot $type $($sx + $dist) $sy $power $sx $sy $sz")
  $deadline = (Get-Date).AddSeconds(60)
  while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    if ((Get-Content $log -Encoding UTF8 | Select-String '\[nade\] ').Count -gt $before) { break }
  }
  "{0,-5} {1,-5} {2,5}u" -f $type, $power, $dist
  Start-Sleep -Seconds 1
}
'--- results'
Get-Content $log -Encoding UTF8 | Select-String '\[nade\] ' | ForEach-Object { $_.Line -replace '^\d\d:\d\d:\d\d \[INFO\] \(plugin:AiTeamHost\) ','' }
