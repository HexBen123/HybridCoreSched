@echo off
rem Keep this file ASCII-only; the steps and messages are in HybridCoreSched-service.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0HybridCoreSched-service.ps1" -Uninstall
echo.
pause
