@echo off
cd /d "%~dp0"
if exist "bin\Release\net7.0-windows\OmenTrackpadGuard.exe" (
    start "" "bin\Release\net7.0-windows\OmenTrackpadGuard.exe"
) else (
    dotnet run -c Release
)
