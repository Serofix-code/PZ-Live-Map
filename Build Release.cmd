@echo off
setlocal
cd /d "%~dp0"

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "native\Build-Native.ps1"
if errorlevel 1 goto :failed

dotnet restore "src\PZLiveMap\PZLiveMap.csproj"
if errorlevel 1 goto :failed
dotnet publish "src\PZLiveMap\PZLiveMap.csproj" -c Release -r win-x64 --self-contained false -o "build"
if errorlevel 1 goto :failed
copy /y "native\THIRD-PARTY-NOTICES.md" "build\THIRD-PARTY-NOTICES.md" >nul
echo.
echo Build complete: %~dp0build\PZLiveMap.exe
pause
exit /b 0

:failed
echo.
echo Build failed.
pause
exit /b 1
