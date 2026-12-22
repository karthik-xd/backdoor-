@echo off
setlocal
set "ROOT=%~dp0"
set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"
set "DLL=%ROOT%pc-agent\bin\Debug\net8.0-windows10.0.19041.0\PcAgent.dll"
if exist "%DLL%" (
    "%DOTNET%" "%DLL%" disable-startup
) else (
    "%DOTNET%" run --project "%ROOT%pc-agent\PcAgent.csproj" -- disable-startup
)
pause
