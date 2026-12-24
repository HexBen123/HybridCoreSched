@echo off
rem Keep this file ASCII-only: cmd.exe misreads Chinese text in UTF-8 batch files even after chcp 65001.
rem The steps and messages are in HybridCoreSched-service.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0HybridCoreSched-service.ps1"
echo.
pause
