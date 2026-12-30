@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup\build-setup.ps1"
if errorlevel 1 (
    echo Build failed.
    pause
    exit /b 1
)
echo.
echo Setup installer ready in dist\Backdoor-Setup.exe
pause
