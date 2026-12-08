# After the dedicated server is up (scripts\start_server.ps1) and the 10 agents are running (scripts\start_agents.ps1):
# exactly 10 bots (5 DeepSeek T + 5 Grok CT), warmup off, round restart.
# (ai.cfg is executed before the map's own game-mode cfg, which resets bot_quota to 1 - so this is set at runtime.)
. "$PSScriptRoot\common.ps1"
Set-Location $Root
$dc = { param($c) & $Python -X utf8 -I tools\devcon.py @c | Out-Null }
& $dc @('css_plugins reload AiTeamHost', 'css_plugins reload AiTeamHostCT')
Start-Sleep 8
& $dc @('sv_alltalk 1', 'sv_full_alltalk 1', 'sv_talk_enemy_dead 1', 'sv_talk_enemy_living 1', 'mp_forcecamera 0', 'mp_freezetime 15')
& $dc @('bot_kick', 'bot_quota_mode normal', 'bot_quota 10', 'mp_warmup_end')
Start-Sleep 12
& $dc @('mp_restartgame 1')
'match started: 5 DS (T) vs 5 Grok (CT)'

