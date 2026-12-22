@echo off
setlocal
title yuSnip Local Release Build (No Publish)
set "yuSnipRoot=%~dp0"
cd /d "%yuSnipRoot%" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%yuSnipRoot%tools\LocalReleaseBuild.ps1" %*
if errorlevel 1 (
    echo Local release build failed. Review the messages above.
    pause
    exit /b 1
)
echo Local release build finished (no publish).
timeout /t 3 >nul
exit /b 0
