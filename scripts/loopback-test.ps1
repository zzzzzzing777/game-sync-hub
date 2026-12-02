# Builds the app and runs the single-machine end-to-end self-test.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\loopback-test.ps1 [-SkipBuild]
#
# The test starts three Syncthing instances on this PC that act as three
# computers (all addresses on 127.0.0.1): create, invite, approve, sync,
# ignore rules, member-to-member sync without the initiator, conflicts,
# versioning, member removal. Nothing touches the firewall or the network.
# ASCII only on purpose: Windows PowerShell 5.1 misreads BOM-less UTF-8 scripts.
param(
    [switch]$SkipBuild
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot "build.ps1") -SelfTest
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
}

$testExe = Join-Path $root "artifacts\selftest\GameSyncHub.SelfTest.exe"
if (-not (Test-Path $testExe)) { throw "Self-test executable not found. Run without -SkipBuild first." }

Push-Location $root
try {
    & $testExe @args
    $code = $LASTEXITCODE
}
finally {
    Pop-Location
}
Write-Host ""
if ($code -eq 0) { Write-Host "Self-test passed." -ForegroundColor Green } else { Write-Host "Self-test FAILED (exit $code)." -ForegroundColor Red }
exit $code
