@echo off
setlocal
set "ROOT=%~dp0"
set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"
set "ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe"

if exist "%ADB%" (
    echo Starting ADB USB port forward (phone 127.0.0.1:8080 -^> PC 127.0.0.1:8080)...
    "%ADB%" start-server
    "%ADB%" reverse tcp:8080 tcp:8080
) else (
    echo ADB not found at %ADB% - skipping USB forward.
)

echo Starting RelayServer on ws://0.0.0.0:8080/ws ...
if exist "%ROOT%relay-server\bin\Debug\net8.0\RelayServer.dll" (
    "%DOTNET%" "%ROOT%relay-server\bin\Debug\net8.0\RelayServer.dll"
) else (
    "%DOTNET%" run --project "%ROOT%relay-server\RelayServer.csproj"
)
pause
