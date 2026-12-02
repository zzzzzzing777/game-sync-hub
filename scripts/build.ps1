# Builds GameSyncHub and assembles the distributable folder.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1 [-SelfTest]
#
# The .NET SDK is looked up in this order:
#   1) the GAMESYNCHUB_DOTNET environment variable (full path to dotnet.exe)
#   2) %LOCALAPPDATA%\GameSyncHub-dev\dotnet\dotnet.exe (user-local install, no admin needed)
#   3) dotnet on PATH
# ASCII only on purpose: Windows PowerShell 5.1 misreads BOM-less UTF-8 scripts.
param(
    [switch]$SelfTest
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Find-DotNet {
    if ($env:GAMESYNCHUB_DOTNET -and (Test-Path $env:GAMESYNCHUB_DOTNET)) { return $env:GAMESYNCHUB_DOTNET }
    $local = Join-Path $env:LOCALAPPDATA "GameSyncHub-dev\dotnet\dotnet.exe"
    if (Test-Path $local) { return $local }
    $onPath = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    throw "The .NET SDK was not found. Install it with Microsoft's dotnet-install script (channel 8.0) into %LOCALAPPDATA%\GameSyncHub-dev\dotnet or set GAMESYNCHUB_DOTNET."
}

$dotnet = Find-DotNet
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_NOLOGO = "1"
if (-not $env:NUGET_PACKAGES) {
    $env:NUGET_PACKAGES = Join-Path $env:LOCALAPPDATA "GameSyncHub-dev\nuget-packages"
}
if (-not $env:DOTNET_CLI_HOME) {
    $env:DOTNET_CLI_HOME = Join-Path $env:LOCALAPPDATA "GameSyncHub-dev\dotnet-home"
}

$dist = Join-Path $root "dist\GameSyncHub"
# dist is generated from scratch: start from an empty folder so nothing stale
# (or left behind by other tools) ends up in the folder people copy around.
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force -Path $dist | Out-Null

# A clone of the repository does not contain the sync engine; fetch it first.
if (-not (Test-Path (Join-Path $root "runtime\syncthing.exe"))) {
    Write-Host "== downloading the sync engine (runtime\syncthing.exe) ==" -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "fetch-runtime.ps1")
    if (-not (Test-Path (Join-Path $root "runtime\syncthing.exe"))) { throw "Fetching the sync engine failed." }
}

Write-Host "== building GameSyncHub ==" -ForegroundColor Cyan
& $dotnet build (Join-Path $root "src\GameSyncHub\GameSyncHub.csproj") -c Release -o $dist --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

# The rules and the elevation script are copied by the project file; the
# Syncthing runtime and the manual are assembled here.
$runtime = Join-Path $dist "runtime"
New-Item -ItemType Directory -Force -Path $runtime | Out-Null
Copy-Item -Force (Join-Path $root "runtime\*") $runtime
if (Test-Path (Join-Path $root "README.md")) {
    Copy-Item -Force (Join-Path $root "README.md") $dist
}

if ($SelfTest) {
    Write-Host "== building SelfTest ==" -ForegroundColor Cyan
    $out = Join-Path $root "artifacts\selftest"
    & $dotnet build (Join-Path $root "src\GameSyncHub.SelfTest\GameSyncHub.SelfTest.csproj") -c Release -o $out --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "SelfTest build failed." }
}

Write-Host "== done: $dist ==" -ForegroundColor Green
Get-ChildItem $dist | Select-Object Name, Length | Format-Table -AutoSize
