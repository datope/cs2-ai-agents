# Adds Metamod to gameinfo.gi (makes a backup first).
# CS2 client/server must be CLOSED, otherwise the file is locked.
# A CS2 update overwrites gameinfo.gi - just run this script again.
. "$PSScriptRoot\common.ps1"
$gi  = Join-Path $Csgo 'gameinfo.gi'
$bak = "$gi.bak-before-metamod"
$txt = [IO.File]::ReadAllText($gi)
if ($txt -match 'csgo/addons/metamod') { 'Metamod already present'; return }
if (-not (Test-Path $bak)) { Copy-Item $gi $bak }
$new = [regex]::Replace($txt, '(\r?\n)(\s*)(Game_LowViolence\s+csgo_lv[^\r\n]*)(\r?\n)', "`$1`$2`$3`$4`$2Game`t`t`t`tcsgo/addons/metamod`$4", 1)
if ($new -eq $txt) { throw 'Game_LowViolence line not found in gameinfo.gi' }
[IO.File]::WriteAllText($gi, $new, (New-Object Text.UTF8Encoding($false)))
"Metamod added to gameinfo.gi (backup: $bak)"
