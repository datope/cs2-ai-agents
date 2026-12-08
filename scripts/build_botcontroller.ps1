# Builds native BotController (Windows) from vendor\src\CS2-Bot-Controller.
# Prerequisite: ISource2Server patch applied to src\core\cs2_sdk\libraries\s2sdk
#   (git apply vendor\src\CounterStrikeSharp\patches\hl2sdk-cs2.patch) - needed for CS2 1.42.0.1+.
# Output: vendor\src\CS2-Bot-Controller\build\package\addons\BotController\bin\win64\BotController.dll
. "$PSScriptRoot\common.ps1"
$src    = Join-Path $Root 'vendor\src\CS2-Bot-Controller'
$bt     = 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools'
$cmake  = Join-Path $bt 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$devcmd = Join-Path $bt 'Common7\Tools\VsDevCmd.bat'
$build  = Join-Path $src 'build'
New-Item -ItemType Directory -Force $build | Out-Null
$bat = Join-Path $build '_build.bat'
@"
@echo off
call "$devcmd" -arch=x64 -host_arch=x64 >nul
"$cmake" -B "$build" -G "Visual Studio 18 2026" -A x64 -S "$src" || exit /b 1
"$cmake" --build "$build" --config Release || exit /b 1
"@ | Set-Content $bat -Encoding ascii
cmd /c "`"$bat`""
if ($LASTEXITCODE -ne 0) { throw "BotController build failed ($LASTEXITCODE)" }
Get-ChildItem (Join-Path $build 'package') -Recurse -Filter *.dll | Select-Object FullName, Length
