# Экспорт физической коллизии карты CS2 в GLB (для collision.py).
#   powershell -File tools\export_physics.ps1
#   powershell -File tools\export_physics.ps1 -Map de_dust2
# Нужен Source2Viewer-CLI (скачается при первом запуске, ~67 МБ).
param(
  [string]$Map = 'de_dust2',
  [string]$Game = ''
)

$vrfVersion = '21.2'
$root = Split-Path $PSScriptRoot -Parent
$vrfDir = Join-Path $PSScriptRoot 'vrf'
$cli = Join-Path $vrfDir 'Source2Viewer-CLI.exe'

if (-not (Test-Path $cli)) {
  New-Item -ItemType Directory -Force -Path $vrfDir | Out-Null
  $zip = Join-Path $vrfDir 'cli.zip'
  $url = "https://github.com/ValveResourceFormat/ValveResourceFormat/releases/download/$vrfVersion/cli-windows-x64.zip"
  Write-Output "скачиваю Source2Viewer-CLI $vrfVersion..."
  Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing -TimeoutSec 300
  Expand-Archive -Path $zip -DestinationPath $vrfDir -Force
  Remove-Item $zip -Force
}

if (-not $Game) {
  $candidates = @(
    'C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive',
    'C:\Program Files\Steam\steamapps\common\Counter-Strike Global Offensive',
    'D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive'
  )
  $Game = $candidates | Where-Object { Test-Path (Join-Path $_ 'game\csgo') } | Select-Object -First 1
}
if (-not $Game) { Write-Output 'не нашёл установку CS2 (укажи -Game)'; exit 1 }

$vpk = Join-Path $Game "game\csgo\maps\$Map.vpk"
if (-not (Test-Path $vpk)) { Write-Output "нет $vpk"; exit 1 }

$outDir = Join-Path $root "data\maps\$Map\physics"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$out = Join-Path $outDir 'world_physics.glb'

& $cli -i $vpk -f "maps/$Map/world_physics.vmdl_c" -o $out --gltf_export_format glb --quiet
if ($LASTEXITCODE -ne 0) { Write-Output "CLI вернул $LASTEXITCODE"; exit $LASTEXITCODE }
$phys = Join-Path $outDir 'world_physics_physics.glb'
if (-not (Test-Path $phys)) { Write-Output 'GLB физики не появился'; exit 1 }
Write-Output "готово: $phys ($([math]::Round((Get-Item $phys).Length/1MB,1)) МБ)"
