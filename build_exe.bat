@echo off
setlocal
cd /d "%~dp0"
where pwsh.exe >nul 2>&1
if errorlevel 1 (
    powershell.exe -NoProfile -File ".\build.ps1" %*
) else (
    pwsh.exe -NoProfile -File ".\build.ps1" %*
)
exit /b %errorlevel%
