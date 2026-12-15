@echo off
cd /d "%~dp0"
dotnet run --project tests/Tests -- --all
if errorlevel 1 pause
