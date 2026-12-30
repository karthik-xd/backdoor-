param(
    [switch]$SkipApkBuild
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$stageDir = Join-Path $PSScriptRoot "stage"
$pcStage = Join-Path $stageDir "pc-agent"
$distDir = Join-Path $repoRoot "dist"

$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

$makensisCmd = Get-Command makensis.exe -ErrorAction SilentlyContinue
$makensis = if ($makensisCmd) { $makensisCmd.Source } else { $null }
if (-not $makensis) {
    $fallback = Join-Path $env:LOCALAPPDATA "w64devkit\bin\makensis.exe"
    if (Test-Path $fallback) { $makensis = $fallback }
}
if (-not $makensis) {
    throw "makensis.exe (NSIS) not found."
}

New-Item -ItemType Directory -Force -Path $pcStage, $distDir | Out-Null

Write-Host "[1/4] Publishing self-contained PcAgent (win-x64 Release)..."
& $dotnet publish (Join-Path $repoRoot "pc-agent\PcAgent.csproj") -c Release -r win-x64 --self-contained true -o $pcStage --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

$apkSrc = Join-Path $repoRoot "android-app\app\build\outputs\apk\debug\app-debug.apk"
if (-not $SkipApkBuild -and -not (Test-Path $apkSrc)) {
    Write-Host "[2/4] Building Android APK..."
    $gradle = "C:\Users\karth\.gradle\wrapper\dists\gradle-8.7-bin\bhs2wmbdwecv87pi65oeuq5iu\gradle-8.7\bin\gradle.bat"
    if (-not (Test-Path $gradle)) { throw "Gradle 8.7 not found at $gradle" }
    $jbr = "C:\Program Files\Android\Android Studio\jbr"
    if (Test-Path $jbr) { $env:JAVA_HOME = $jbr }
    Push-Location (Join-Path $repoRoot "android-app")
    try {
        & $gradle assembleDebug --no-daemon
        if ($LASTEXITCODE -ne 0) { throw "Gradle assembleDebug failed." }
    } finally {
        Pop-Location
    }
} else {
    Write-Host "[2/4] Using existing Android APK..."
}

if (Test-Path $apkSrc) {
    Copy-Item $apkSrc (Join-Path $stageDir "Backdoor.apk") -Force
    Write-Host "      Staged Backdoor.apk"
} else {
    Write-Warning "Backdoor.apk not found; building PC-only installer."
}

Write-Host "[3/4] Compiling Backdoor-Setup.exe with NSIS..."
& $makensis (Join-Path $PSScriptRoot "backdoor.nsi")
if ($LASTEXITCODE -ne 0) { throw "makensis failed." }

$outExe = Join-Path $distDir "Backdoor-Setup.exe"
$mb = [math]::Round((Get-Item $outExe).Length / 1MB, 2)
Write-Host "[4/4] Done: $outExe ($mb MB)"
