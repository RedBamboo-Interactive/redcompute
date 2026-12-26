@echo off
setlocal
rem Started from PowerShell 7, Windows PowerShell inherits its module path and loses Get-FileHash. Unset, it builds its own.
set "PSModulePath="
powershell -ExecutionPolicy Bypass -File "%~dp0rebuild.ps1" %*
