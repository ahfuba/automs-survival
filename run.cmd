@echo off
rem Lets "run" work even when PowerShell blocks scripts. See run.ps1 for options.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" %*
