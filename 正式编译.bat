@echo off
setlocal
chcp 65001 >nul
rem Local formal release build (installer + portable). Offline only - NEVER publishes.
title yuSnip Local Release Build (Offline Only - No Publish)
set "yuSnipRoot=%~dp0"
cd /d "%yuSnipRoot%" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%yuSnipRoot%tools\LocalReleaseBuild.ps1" %*
if errorlevel 1 (
    echo Local build failed. Review the messages above.
    pause
    exit /b 1
)
echo Local build complete (offline only, nothing published).
timeout /t 3 >nul 2>&1
exit /b 0
