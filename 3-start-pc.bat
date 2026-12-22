@echo off
setlocal
set "ROOT=%~dp0"
set "EXE=%ROOT%pc-agent\bin\Debug\net8.0-windows10.0.19041.0\PcAgent.exe"
if exist "%EXE%" (
    start "" "%EXE%" run
) else (
    set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
    if not exist "%DOTNET%" set "DOTNET=dotnet"
    start "" /B "%DOTNET%" run --project "%ROOT%pc-agent\PcAgent.csproj" -- run
)
