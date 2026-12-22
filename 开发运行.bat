@echo off
setlocal
chcp 65001 >nul
rem Dev fast loop: incremental JIT build (seconds) + run. Local only, never publishes.
title yuSnip Dev Build + Run (Local Only)
set "yuSnipRoot=%~dp0"
cd /d "%yuSnipRoot%" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%yuSnipRoot%tools\DevRun.ps1" %*
if errorlevel 1 (
    echo.
    echo ========================================
    echo  Dev Build/Run FAILED! See messages above.
    echo  Press any key to close this window...
    echo ========================================
    pause >nul
    exit /b 1
)
exit /b 0
