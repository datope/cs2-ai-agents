# Builds AiTeamHost (команда T, DeepSeek) и AiTeamHostCT (команда CT, Claude) и копирует их в CounterStrikeSharp.
# Два независимых экземпляра плагина; у каждого 5 соединений с процессами-мозгами ботов (порты 8771-8775 и 8781-8785).
# Safe while the server runs (then: css_plugins reload AiTeamHost; css_plugins reload AiTeamHostCT).
. "$PSScriptRoot\common.ps1"
$proj = "$Root\plugin\AiTeamHost\AiTeamHost.csproj"

dotnet build $proj -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'build failed (T)' }
dotnet build $proj -c Release --nologo -v q -p:AssemblyName=AiTeamHostCT '-p:DefineConstants=CT_BUILD' '-p:OutputPath=bin_ct\' '-p:IntermediateOutputPath=obj_ct\'
if ($LASTEXITCODE -ne 0) { throw 'build failed (CT)' }

function Install-Plugin($name, $dllDir, $settings) {
  $dst = Join-Path $Csgo "addons\counterstrikesharp\plugins\$name"
  New-Item -ItemType Directory -Force $dst | Out-Null
  Copy-Item "$dllDir\$name.dll" $dst -Force
  Copy-Item "$dllDir\$name.pdb" $dst -Force -ErrorAction SilentlyContinue
  $cfgDir = Join-Path $Csgo "addons\counterstrikesharp\configs\plugins\$name"
  New-Item -ItemType Directory -Force $cfgDir | Out-Null
  $cfg = Join-Path $cfgDir "$name.json"
  $obj = [ordered]@{ ConfigVersion = 1; ProjectRoot = $Root }
  if (Test-Path $cfg) {
    $old = Get-Content $cfg -Raw | ConvertFrom-Json
    foreach ($p in $old.PSObject.Properties) { $obj[$p.Name] = $p.Value }
  }
  foreach ($k in $settings.Keys) {
    if ($k -in 'BotNames','Avatar','AvatarLead' -and $obj.Contains($k)) { continue }
    $obj[$k] = $settings[$k]
  }
  ($obj | ConvertTo-Json -Depth 4) | Set-Content $cfg -Encoding utf8
  "deployed -> $dst"
}

Install-Plugin 'AiTeamHost'   "$Root\plugin\AiTeamHost\bin"    @{ AiSide = 'T';  BrainBasePort = 8771; VoiceTag = '1'; LockSide = $false;
                                                                  BotNames = @('DS Liang','DS Li','DS Wang','DS Zhang','DS Liu');
                                                                  Avatar = 'deepseek.png'; AvatarLead = 'deepseek_red.png' }
Install-Plugin 'AiTeamHostCT' "$Root\plugin\AiTeamHost\bin_ct" @{ AiSide = 'CT'; BrainBasePort = 8781; VoiceTag = '2'; LockSide = $false;
                                                                  BotNames = @('XAI Elon','XAI Igor','XAI Tony','XAI Greg','XAI Toby');
                                                                  Avatar = 'grok.png'; AvatarLead = 'grok_red.png' }
