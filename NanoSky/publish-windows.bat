@echo off
powershell -ExecutionPolicy Bypass -File "%~dp0publish-windows.ps1" %*
pause
