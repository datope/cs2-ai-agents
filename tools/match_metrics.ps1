# Quick health metrics of the running match since a given time (HH:mm:ss). ASCII-only file.
# Usage: powershell -File tools\match_metrics.ps1 -Since 22:11:57
param([string]$Since = '00:00:00')
$r = Split-Path $PSScriptRoot -Parent
$log = "$r\logs\ds_now.out"
$lines = Get-Content $log -Encoding UTF8 | Where-Object { $_ -match '^\d\d:\d\d:\d\d ' -and $_.Substring(0, 8) -ge $Since }

function Count-Of($pattern) { ($lines | Where-Object { $_ -match $pattern }).Count }
"=== since $Since ($($lines.Count) timestamped lines)"
"rounds planned (T/CT):    " + (Count-Of 'AiTeamHost\) PLAN r') + " / " + (Count-Of 'AiTeamHostCT\) PLAN r')
"nade orders:              " + (Count-Of ' NADE ')
"nade thrown / failed:     " + (Count-Of '\[evt\] nade_thrown') + " / " + (Count-Of '\[evt\] nade_failed')
"combat no-fire logs:      " + (Count-Of '\[combat\]')
"tick errors:              " + (Count-Of 'Tick b\d|\[EROR\]')
"bomb planted / defused:   " + (Count-Of '\[evt\] bomb_planted|bomb_planted') + " / " + (Count-Of 'bomb_defused')
"auto_defuse:              " + (Count-Of 'auto_defuse')
"buys:"
$lines | Where-Object { $_ -match 'BUY b\d' } | Select-Object -Last 10 | ForEach-Object { '   ' + ($_ -replace '.*\(plugin:(\S+)\) BUY ', '$1 ') }
"nade failures (reason):"
$lines | Where-Object { $_ -match '\[evt\] nade_failed' } | ForEach-Object { ($_ -replace '.*nade_failed by=\S+ node=\S*: ', '') -replace '\d+', 'N' } | Group-Object | Sort-Object Count -Descending | Select-Object -First 5 | ForEach-Object { "   $($_.Count)x $($_.Name)" }
"combat reasons:"
$lines | Where-Object { $_ -match '\[combat\]' } | ForEach-Object { ($_ -replace '.*: (\S+).*', '$1') } | Group-Object | Sort-Object Count -Descending | Select-Object -First 5 | ForEach-Object { "   $($_.Count)x $($_.Name)" }

# radio + agents
$radio = Get-Content "$r\logs\radio.jsonl" -Encoding UTF8 -Tail 800 | ForEach-Object { try { $_ | ConvertFrom-Json } catch {} } |
  Where-Object { [DateTimeOffset]::FromUnixTimeSeconds([int64]$_.ts).ToLocalTime().ToString('HH:mm:ss') -ge $Since }
"radio messages T / CT:    " + ($radio | Where-Object side -eq 'T').Count + " / " + ($radio | Where-Object side -eq 'CT').Count
foreach ($s in 'T', 'CT') {
  $calls = 0; $lat = @(); $arr = 0
  foreach ($i in 1..5) {
    $f = "$r\logs\agent_$($s)_b$i.err"
    if (-not (Test-Path $f)) { continue }
    $a = Get-Content $f -Encoding UTF8 | Where-Object { $_ -match '^\d{4}-\d\d-\d\d (\d\d:\d\d:\d\d)' -and $matches[1] -ge $Since }
    $ag = $a | Where-Object { $_ -match 'AGENT b\d\[' }
    $calls += $ag.Count
    $arr += ($ag | Where-Object { $_ -match '\[arrived\]' }).Count
    $lat += $ag | ForEach-Object { if ($_ -match '\((\d+)ms\)') { [int]$matches[1] } }
  }
  $avg = if ($lat.Count) { [int](($lat | Measure-Object -Average).Average) } else { 0 }
  "agents $s : calls=$calls (arrived=$arr) avg latency=${avg}ms"
}
