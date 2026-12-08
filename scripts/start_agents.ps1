# Starts 10 independent "brain" processes - one per bot. Each is its own uvicorn: own memory, own LLM requests, own voice.
#   T  (DeepSeek): b1..b5 -> ports 8771..8775
#   CT (Grok 4.5 low fast via Cursor): b1..b5 -> ports 8781..8785
# Usage: scripts\start_agents.ps1 [-Only T|CT|both] [-VoiceOut game|local|both]
# NOTE: keep this file ASCII-only (Windows PowerShell 5.1 reads BOM-less UTF-8 as ANSI).
param([ValidateSet('T','CT','both')][string]$Only = 'both', [string]$VoiceOut = 'game')
. "$PSScriptRoot\common.ps1"
Set-Location $Root
New-Item -ItemType Directory -Force "$Root\logs" | Out-Null

$teams = @(
  @{ Side = 'T';  Provider = 'deepseek'; Profile = 'deepseek'; Base = 8771 },
  @{ Side = 'CT'; Provider = 'cursor';   Profile = 'grok';     Base = 8781 }
) | Where-Object { $Only -eq 'both' -or $_.Side -eq $Only }

$env:VOICE = 'on'; $env:VOICE_OUT = $VoiceOut
$env:AUTOPLAN = '0'          # plugin team brains wait for captain_plan; never self-plan
foreach ($t in $teams) {
  for ($i = 1; $i -le 5; $i++) {
    $port = $t.Base + $i - 1
    $busy = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
    if ($busy) { "port $port busy (already running?) - skip $($t.Side)/b$i"; continue }
    $env:AGENT_ID = "b$i"; $env:TEAM_SIDE = $t.Side; $env:PROVIDER = $t.Provider; $env:TEAM_PROFILE = $t.Profile
    Start-Process -FilePath $Python -ArgumentList '-m','uvicorn','brain.main:app','--host','127.0.0.1','--port',"$port" `
      -WorkingDirectory $Root -WindowStyle Hidden `
      -RedirectStandardOutput "$Root\logs\agent_$($t.Side)_b$i.out" -RedirectStandardError "$Root\logs\agent_$($t.Side)_b$i.err"
  }
}
Remove-Item Env:AGENT_ID, Env:TEAM_SIDE, Env:PROVIDER, Env:TEAM_PROFILE -ErrorAction SilentlyContinue
$env:VOICE_OUT = $null

# wait until all are ready
$deadline = (Get-Date).AddSeconds(60)
foreach ($t in $teams) {
  for ($i = 1; $i -le 5; $i++) {
    $port = $t.Base + $i - 1; $ok = $false
    while ((Get-Date) -lt $deadline -and -not $ok) {
      try { $h = Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 2; $ok = $true; "{0}/b{1} :{2} {3} ok" -f $t.Side, $i, $port, $h.provider }
      catch { Start-Sleep 1 }
    }
    if (-not $ok) { "{0}/b{1} :{2} NOT RESPONDING - see logs\agent_{0}_b{1}.err" -f $t.Side, $i, $port }
  }
}
