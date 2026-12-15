@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\OpenBrowser.ps1" -Background
dotnet run --project src\Web\Web.csproj
pause
