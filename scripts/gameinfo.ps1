param([Parameter(Mandatory)][ValidateSet('server','client')][string]$Mode)
# gameinfo.gi is shared by the CS2 client and the dedicated server.
#   server : Metamod line present  (needed ONLY while the dedicated server starts up)
#   client : original file         (the Metamod stub server.dll breaks the CS2 client:
#            "Unable to create interface Source2ServerConfig001 from server")
# The file is locked while any cs2.exe that started with it is still *starting*; switch right after start is fine.
# A CS2 update rewrites gameinfo.gi -> just run this again.
. "$PSScriptRoot\common.ps1"
$gi  = Join-Path $Csgo 'gameinfo.gi'
$bak = "$gi.bak-before-metamod"
if (-not (Test-Path $bak)) {
    $orig = [IO.File]::ReadAllText($gi)
    if ($orig -match 'csgo/addons/metamod') { throw 'no clean backup and gameinfo.gi already patched - verify files via Steam' }
    Copy-Item $gi $bak
}
if ($Mode -eq 'client') {
    Copy-Item $bak $gi -Force
    'gameinfo.gi = original (client mode)'
    return
}
$txt = [IO.File]::ReadAllText($bak)
$new = [regex]::Replace($txt, '(\r?\n)(\s*)(Game_LowViolence\s+csgo_lv[^\r\n]*)(\r?\n)', "`$1`$2`$3`$4`$2Game`t`t`t`tcsgo/addons/metamod`$4", 1)
if ($new -eq $txt) { throw 'Game_LowViolence line not found in gameinfo.gi' }
[IO.File]::WriteAllText($gi, $new, (New-Object Text.UTF8Encoding($false)))
'gameinfo.gi = Metamod enabled (server mode)'
