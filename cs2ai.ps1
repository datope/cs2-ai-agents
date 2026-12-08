# PowerShell-обёртка для консольного управления CS2 AI (.\cs2ai.ps1 start --t deepseek --ct gpt)
. "$PSScriptRoot\scripts\common.ps1"
& $Python -X utf8 "$Root\cs2ai.py" @args
exit $LASTEXITCODE
