# Читает лог выделенного сервера (logs\ds_now.out), который пишут ДВА процесса в РАЗНЫХ кодировках:
# консоль движка и плагина — CP866, строки мозга ([DECIDE], [RADIO]) — UTF-8. Обычный Get-Content даёт кракозябры.
# Файл при этом занят сервером, поэтому открываем с FileShare.ReadWrite.
#
#   powershell -File tools\ds_log.ps1                        # последние 60 строк
#   powershell -File tools\ds_log.ps1 -Tail 200 -Grep combat  # фильтр по подстроке
#   powershell -File tools\ds_log.ps1 -All                    # весь файл
param(
  [string]$Path = "$PSScriptRoot\..\logs\ds_now.out",
  [int]$Tail = 60,
  [string]$Grep = '',
  [switch]$All
)

$full = (Resolve-Path $Path).Path
$fs = [System.IO.File]::Open($full, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
try {
  $ms = New-Object System.IO.MemoryStream
  $fs.CopyTo($ms)
  $bytes = $ms.ToArray()
} finally { $fs.Dispose() }

$cp866 = [System.Text.Encoding]::GetEncoding(866)
$utf8 = New-Object System.Text.UTF8Encoding($false, $true)
$lines = New-Object System.Collections.Generic.List[string]
$start = 0
for ($i = 0; $i -lt $bytes.Length; $i++) {
  if ($bytes[$i] -ne 10) { continue }
  $len = $i - $start
  if ($len -le 0) { $start = $i + 1; continue }
  $seg = New-Object byte[] $len
  [Array]::Copy($bytes, $start, $seg, 0, $len)
  $start = $i + 1
  if ($seg[$len - 1] -eq 13) { $len--; if ($len -le 0) { continue }; $seg = $seg[0..($len - 1)] }
  $txt = $null
  try { $txt = $utf8.GetString($seg) } catch { $txt = $cp866.GetString($seg) }
  # строки движка без кириллицы читаются одинаково; для остальных CP866-декод даёт осмысленный текст
  if ($txt -match '[\u0400-\u04FF]' -and $txt.GetType() -eq [string] -and $txt.Contains([char]0xFFFD)) { $txt = $cp866.GetString($seg) }
  if ($Grep -and $txt -notmatch $Grep) { continue }
  $lines.Add($txt)
}
if ($All) { $lines } else { $lines | Select-Object -Last $Tail }
