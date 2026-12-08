# Starts the Python brain (FastAPI + WebSocket) on 127.0.0.1:8765
. "$PSScriptRoot\common.ps1"
Set-Location $Root
& $Python -m uvicorn brain.main:app --host 127.0.0.1 --port 8765
