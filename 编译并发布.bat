@echo off
setlocal
chcp 65001 >nul
rem Online release publish: GitHub + Website dual packages (Setup.exe + Portable.zip) + Changelog.
title yuSnip Online Release Publish (GitHub + Website Dual Packages + Changelog)
set "yuSnipRoot=%~dp0"
cd /d "%yuSnipRoot%" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%yuSnipRoot%tools\PublishAll.ps1" %*
if errorlevel 1 (
    echo Release failed. Review the messages above.
    if /i "%~1"=="-CheckOnly" exit /b 1
    pause
    exit /b 1
)
if /i "%~1"=="-CheckOnly" exit /b 0
echo Release workflow finished.
timeout /t 3 >nul 2>&1
exit /b 0
