@echo off
rem Double-click launcher for Core.ps1 — Windows opens .ps1 files in Notepad by default
rem and blocks direct execution, so this is the actual "click to install" entry point.
setlocal
echo Installing Glenley Core...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Core.ps1" %*
echo.
if errorlevel 1 (
    echo Install FAILED - see the message above.
) else (
    echo Done.
)
pause
