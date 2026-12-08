# Shared paths. Dot-source: . "$PSScriptRoot\common.ps1"
$ErrorActionPreference = 'Stop'
$Root   = Split-Path $PSScriptRoot -Parent
$CsGame = if ($env:CS2_GAME_DIR) { $env:CS2_GAME_DIR } else { 'C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game' }
$Csgo   = Join-Path $CsGame 'csgo'
$venvPy = Join-Path $Root '.venv\Scripts\python.exe'
$Python = if (Test-Path $venvPy) { $venvPy } else { 'python' }
