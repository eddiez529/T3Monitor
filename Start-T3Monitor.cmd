@echo off
setlocal
powershell.exe -NoProfile -WindowStyle Hidden -File "%~dp0Launch-T3Monitor.ps1"
exit /b %errorlevel%
