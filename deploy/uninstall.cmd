@echo off
rem Double-click launcher for UninstallCore.ps1 — see install.cmd for why this wrapper exists.
setlocal
echo Uninstalling Glenley Core...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0UninstallCore.ps1" %*
echo.
if errorlevel 1 (
    echo Uninstall FAILED - see the message above.
) else (
    echo Done.
)
pause
