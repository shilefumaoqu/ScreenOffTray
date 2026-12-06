@echo off
chcp 65001 >nul
setlocal
where.exe pwsh.exe >nul 2>&1
if errorlevel 1 (
    echo PowerShell 7 is required. Add pwsh.exe to PATH.
    pause
    exit /b 1
)
pwsh.exe -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0build.ps1"
set "SCREENOFF_BUILD_EXIT=%ERRORLEVEL%"
if not "%SCREENOFF_BUILD_EXIT%"=="0" echo Build failed. See the build log.
pause
exit /b %SCREENOFF_BUILD_EXIT%
