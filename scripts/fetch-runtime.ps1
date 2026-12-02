# Downloads the pinned Syncthing build into runtime\ and verifies it.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\fetch-runtime.ps1
#
# The repository does not carry the 14 MB executable; this script fetches the
# official release zip, checks both hashes and leaves runtime\syncthing.exe
# next to Syncthing's own LICENSE.txt and AUTHORS.txt. No administrator rights
# are needed and nothing is executed.
#
# ASCII only on purpose: Windows PowerShell 5.1 misreads BOM-less UTF-8 scripts.
param(
    [string]$Version = "2.1.7",
    [string]$Destination = "",
    [switch]$Force
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$ExpectedZipHash = "3CE7DA770F546A8D02B65B2E7EE31F2A3B8B7C3F990EDE045590CCA4172ECFE1"
$ExpectedExeHash = "CD9AEA20AFDA2B9BDBA5AFF2E6AC964ED5C2E741ED4CEB48AD9E1BE096CA7891"

$root = Split-Path -Parent $PSScriptRoot
if (-not $Destination) { $Destination = Join-Path $root "runtime" }
$target = Join-Path $Destination "syncthing.exe"

if ((Test-Path $target) -and -not $Force) {
    $existing = (Get-FileHash $target -Algorithm SHA256).Hash
    if ($existing -eq $ExpectedExeHash) {
        Write-Host "runtime\syncthing.exe is already present and matches the pinned build."
        exit 0
    }
    throw "runtime\syncthing.exe exists but does not match the pinned build. Use -Force to replace it."
}

$zipName = "syncthing-windows-amd64-v$Version.zip"
$url = "https://github.com/syncthing/syncthing/releases/download/v$Version/$zipName"
$work = Join-Path ([IO.Path]::GetTempPath()) ("gamesynchub-runtime-" + [Guid]::NewGuid().ToString("N"))
$zip = Join-Path $work $zipName
New-Item -ItemType Directory -Force -Path $work | Out-Null

try {
    Write-Host "downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    $zipHash = (Get-FileHash $zip -Algorithm SHA256).Hash
    if ($zipHash -ne $ExpectedZipHash) {
        throw "The downloaded zip does not match the pinned release (SHA-256 $zipHash)."
    }
    Write-Host "zip hash verified"

    Expand-Archive -Path $zip -DestinationPath $work -Force
    $found = Get-ChildItem -Path $work -Recurse -Filter "syncthing.exe" | Select-Object -First 1
    if ($found -eq $null) { throw "syncthing.exe was not found inside the release zip." }
    $exeHash = (Get-FileHash $found.FullName -Algorithm SHA256).Hash
    if ($exeHash -ne $ExpectedExeHash) {
        throw "syncthing.exe inside the zip does not match the pinned build (SHA-256 $exeHash)."
    }
    Write-Host "syncthing.exe hash verified"

    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item -Force $found.FullName $target

    # Syncthing's own license files travel with the executable.
    $licenseDir = Split-Path -Parent $found.FullName
    foreach ($name in @("LICENSE.txt", "AUTHORS.txt")) {
        $source = Join-Path $licenseDir $name
        if (Test-Path $source) { Copy-Item -Force $source (Join-Path $Destination $name) }
    }

    Write-Host ("done: " + $target)
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
