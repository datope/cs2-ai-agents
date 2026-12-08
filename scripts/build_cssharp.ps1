# Builds native CounterStrikeSharp (Metamod plugin) from vendor\src\CounterStrikeSharp with MSVC Build Tools.
# Output: vendor\src\CounterStrikeSharp\build\Release\counterstrikesharp.dll
. "$PSScriptRoot\common.ps1"
$src   = Join-Path $Root 'vendor\src\CounterStrikeSharp'
$bt    = 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools'
$cmake = Join-Path $bt 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$devcmd = Join-Path $bt 'Common7\Tools\VsDevCmd.bat'

$build = Join-Path $src 'build'
New-Item -ItemType Directory -Force $build | Out-Null
$bat = Join-Path $build '_build.bat'
@"
@echo off
call "$devcmd" -arch=x64 -host_arch=x64 >nul
cd /d "$build"
"$cmake" -DCMAKE_BUILD_TYPE=Release .. || exit /b 1
"$cmake" --build . --config Release -- /m || exit /b 1
"@ | Set-Content $bat -Encoding ascii
cmd /c "`"$bat`""
if ($LASTEXITCODE -ne 0) { throw "CSSharp native build failed ($LASTEXITCODE)" }
Get-ChildItem (Join-Path $build 'Release') -Filter *.dll | Select-Object Name, Length
