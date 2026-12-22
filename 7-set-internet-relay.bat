@echo off
setlocal
set "ROOT=%~dp0"
set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"
set "DLL=%ROOT%pc-agent\bin\Debug\net8.0-windows10.0.19041.0\PcAgent.dll"

echo Example: wss://backdoor-relay.onrender.com/ws
set /p RELAY_URL="Enter public wss:// Relay URL: "
if "%RELAY_URL%"=="" (
    echo No URL entered.
    pause
    exit /b 1
)

if exist "%DLL%" (
    "%DOTNET%" "%DLL%" set-relay "%RELAY_URL%"
) else (
    "%DOTNET%" run --project "%ROOT%pc-agent\PcAgent.csproj" -- set-relay "%RELAY_URL%"
)

echo.
echo Next: run 2-pair-pc.bat once to pair phone with the new internet URL!
pause
