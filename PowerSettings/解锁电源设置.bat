@echo off
rem Keep this file ASCII-only: cmd.exe misreads Chinese text in UTF-8 batch files even after chcp 65001.
rem The messages are printed by HybridCoreSched-power.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0HybridCoreSched-power.ps1" -Unlock
echo.
pause
