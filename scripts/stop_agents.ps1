# Stops all bot brain processes (uvicorn brain.main:app) and their voice workers.
Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'brain\.main:app|voice_worker' } | ForEach-Object {
  Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
}
"agents stopped"
