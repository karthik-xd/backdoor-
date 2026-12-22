param(
    [Parameter(Position = 0)]
    [ValidateSet("relay", "pair", "run", "devices", "revoke", "set-relay", "usb-forward")]
    [string]$Action = "run",

    [Parameter(Position = 1)]
    [string]$Arg = ""
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $Dotnet)) { $Dotnet = "dotnet" }
$Adb = Join-Path $env:LOCALAPPDATA "Android\Sdk\platform-tools\adb.exe"

switch ($Action) {
    "relay" {
        Write-Host "Starting RelayServer on ws://0.0.0.0:8080/ws ..."
        & $Dotnet run --project (Join-Path $Root "relay-server\RelayServer.csproj")
    }
    "pair" {
        & $Dotnet run --project (Join-Path $Root "pc-agent\PcAgent.csproj") -- pair
    }
    "run" {
        & $Dotnet run --project (Join-Path $Root "pc-agent\PcAgent.csproj") -- run
    }
    "devices" {
        & $Dotnet run --project (Join-Path $Root "pc-agent\PcAgent.csproj") -- devices
    }
    "revoke" {
        & $Dotnet run --project (Join-Path $Root "pc-agent\PcAgent.csproj") -- revoke $Arg
    }
    "set-relay" {
        & $Dotnet run --project (Join-Path $Root "pc-agent\PcAgent.csproj") -- set-relay $Arg
    }
    "usb-forward" {
        & $Adb start-server
        & $Adb reverse tcp:8080 tcp:8080
        Write-Host "Phone 127.0.0.1:8080 -> PC 127.0.0.1:8080 active."
    }
}
