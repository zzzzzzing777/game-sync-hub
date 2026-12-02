# GameSyncHub network initialization (needs administrator rights).
#
# What it does, and nothing more:
#   1. Adds Windows Firewall rules so the bundled Syncthing can accept
#      connections on every network type (the switch / USB / Bluetooth links
#      are classified "Public" by Windows because they have no gateway).
#   2. Gives the adapters an extra, fixed address so every member can be
#      reached at a known address on every link. Each link has its own range,
#      so a computer can be on the switch and on a USB or Bluetooth link at
#      the same time and still reach every member:
#          cable    (Ethernet ports, USB/Type-C network adapters)   -Ip            10.77.0.<n>
#          Bluetooth personal area network                          -BluetoothIp   10.77.1.<n>
#          USB / Type-C direct link (Thunderbolt, USB4, bridge)    -UsbIp         10.77.2.<n>
#      Addresses are ADDED next to whatever the adapter already has, so a
#      DHCP / internet connection on the same adapter keeps working.
#
# Usage (normally started by the app, which asks for the UAC prompt):
#   powershell -NoProfile -ExecutionPolicy Bypass -File network-init.ps1 `
#       -Ip 10.77.0.13 -BluetoothIp 10.77.1.13 -UsbIp 10.77.2.13 `
#       -Subnet "10.77.0.0/24,10.77.1.0/24,10.77.2.0/24" `
#       -SyncthingExe "C:\...\runtime\syncthing.exe" -ResultFile "C:\...\result.json"
#
#   -CheckOnly   : only report what is configured now; needs no administrator
#   -WhatIf      : dry run of the real initialization; changes nothing and needs no administrator
#   -Undo        : remove the firewall rules and the extra addresses
#
# ASCII only on purpose: Windows PowerShell 5.1 misreads BOM-less UTF-8 scripts.
param(
    [string]$Ip = "",
    [string]$BluetoothIp = "",
    [string]$UsbIp = "",
    [int]$PrefixLength = 24,
    [string]$Subnet = "",
    [string]$SyncthingExe = "",
    [string]$ResultFile = "",
    [switch]$CheckOnly,
    [switch]$Undo,
    [switch]$WhatIf
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$RuleSyncthing = "GameSyncHub - Syncthing"
$RulePing = "GameSyncHub - Ping"
# SHA-256 of runtime\syncthing.exe (official Syncthing v2.1.7 windows-amd64 build,
# extracted from the release zip whose signature was verified against the
# Syncthing release key). The firewall is only opened for exactly this binary.
$ExpectedSyncthingHash = "CD9AEA20AFDA2B9BDBA5AFF2E6AC964ED5C2E741ED4CEB48AD9E1BE096CA7891"

$report = [ordered]@{
    ok        = $false
    mode      = "check"
    ip        = $Ip
    addresses = [ordered]@{ wired = $Ip; bluetooth = $BluetoothIp; usb = $UsbIp }
    subnet    = $Subnet
    time      = (Get-Date).ToString("s")
    isAdmin   = $false
    firewall  = [ordered]@{ syncthingRule = $false; pingRule = $false; syncthingPathMatches = $false }
    adapters  = @()
    ipConfigured = $false
    errors    = @()
    steps     = @()
}

function Add-Step([string]$text) {
    Write-Host "  - $text"
    $report.steps += $text
}

function Add-Error([string]$text) {
    Write-Host "  ! $text" -ForegroundColor Red
    $report.errors += $text
}

# A USB / Type-C link between two computers (Thunderbolt, USB4, a bridge cable)
# names USB but has no network socket; a USB adapter WITH a socket is a cable port.
function Test-UsbDirect([string]$Description) {
    $d = $Description.ToLowerInvariant()
    $isUsb = $false
    foreach ($m in @("usb", "type-c", "thunderbolt", "usb4", "ncm")) { if ($d.Contains($m)) { $isUsb = $true } }
    if (-not $isUsb) { return $false }
    foreach ($m in @("ethernet", "gbe", "gigabit", "10/100", "1000", "rj45", "base-t")) { if ($d.Contains($m)) { return $false } }
    if ($d -match '\blan\b') { return $false }
    return $true
}

function Get-TargetAdapters {
    $pan = @(Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceDescription -like "*Personal Area Network*" })
    $panGuids = @($pan | ForEach-Object { "$($_.InterfaceGuid)" })
    $result = @()
    foreach ($a in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue)) {
        # InterfaceType 6 is reported by Ethernet ports, USB network adapters, USB NCM links and PAN adapters.
        if ("$($a.InterfaceType)" -ne "6") { continue }
        if ($panGuids -contains "$($a.InterfaceGuid)") { continue }
        # NdisPhysicalMedium prints as a number on some systems and as a name on others.
        $medium = "$($a.NdisPhysicalMedium)"
        $wireless = @("9", "Native 802.11", "1", "Wireless LAN", "10", "Bluetooth", "13", "Wireless WAN", "12", "WiMax")
        if ($wireless -contains $medium) { continue }
        $kind = "wired"
        if (Test-UsbDirect "$($a.InterfaceDescription)") { $kind = "usb" }
        $result += [pscustomobject]@{ Kind = $kind; Name = $a.Name; Description = $a.InterfaceDescription; Index = $a.ifIndex; Status = "$($a.Status)" }
    }
    foreach ($a in $pan) {
        $result += [pscustomobject]@{ Kind = "bluetooth"; Name = $a.Name; Description = $a.InterfaceDescription; Index = $a.ifIndex; Status = "$($a.Status)" }
    }
    return $result
}

# Adapters that cannot take an address right now (switched off in Windows) are listed but not required.
function Test-Usable($adapter) {
    return ($adapter.Status -ne "Disabled" -and $adapter.Status -ne "NotPresent" -and $adapter.Status -ne "Uninitialized")
}

function Test-IpOnAdapter([int]$Index, [string]$Address) {
    $active = Get-NetIPAddress -InterfaceIndex $Index -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -eq $Address }
    if ($active) { return $true }
    $stored = Get-NetIPAddress -InterfaceIndex $Index -AddressFamily IPv4 -PolicyStore PersistentStore -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -eq $Address }
    return [bool]$stored
}

function Get-AdapterReport {
    $addressFor = @{ wired = $Ip; usb = $Ip; bluetooth = $Ip }
    if ($BluetoothIp) { $addressFor["bluetooth"] = $BluetoothIp }
    if ($UsbIp) { $addressFor["usb"] = $UsbIp }
    return @(Get-TargetAdapters | ForEach-Object {
        $expected = $addressFor[$_.Kind]
        [ordered]@{ kind = $_.Kind; name = $_.Name; description = $_.Description; status = $_.Status; address = $expected; hasIp = [bool]($expected -and (Test-IpOnAdapter $_.Index $expected)) }
    })
}

# "Configured" means: every adapter that can take an address has the one for its link.
function Test-AddressesConfigured($adapters) {
    $usable = @($adapters | Where-Object { Test-Usable $_ })
    if ($usable.Count -eq 0) { return $false }
    foreach ($a in $usable) { if (-not $a.hasIp) { return $false } }
    return $true
}

try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    $report.isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

    if ($CheckOnly -and $WhatIf) { throw "Use either -CheckOnly or -WhatIf, not both." }

    $extra = @()
    $parsed = $null
    if (-not [Net.IPAddress]::TryParse($Ip, [ref]$parsed)) { throw "'$Ip' is not a valid IPv4 address." }
    if ($BluetoothIp -and -not [Net.IPAddress]::TryParse($BluetoothIp, [ref]$parsed)) { throw "'$BluetoothIp' is not a valid IPv4 address." }
    if ($UsbIp -and -not [Net.IPAddress]::TryParse($UsbIp, [ref]$parsed)) { throw "'$UsbIp' is not a valid IPv4 address." }
    if ($BluetoothIp -and $BluetoothIp -ne $Ip) { $extra += $BluetoothIp }
    if ($UsbIp -and $UsbIp -ne $Ip) { $extra += $UsbIp }
    if (-not $Subnet) { $Subnet = (($Ip -replace '\.\d+$', '.0') + "/" + $PrefixLength) }
    $scopes = @($Subnet.Split(",") | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    foreach ($scope in $scopes) {
        if ($scope -notmatch '^\d{1,3}(\.\d{1,3}){3}/\d{1,2}$') { throw "Not a valid address range: '$scope'." }
    }
    $Subnet = $scopes -join ","
    $report.subnet = $Subnet

    if ($Undo) {
        $report.mode = "undo"
        if (-not $report.isAdmin -and -not $WhatIf) { throw "Undo needs administrator rights." }
        foreach ($name in @($RuleSyncthing, $RulePing)) {
            Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -WhatIf:$WhatIf
            Add-Step "removed firewall rule '$name'"
        }
        foreach ($a in (Get-TargetAdapters)) {
            foreach ($address in (@($Ip) + $extra)) {
                Get-NetIPAddress -InterfaceIndex $a.Index -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                    Where-Object { $_.IPAddress -eq $address } | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue -WhatIf:$WhatIf
                Get-NetIPAddress -InterfaceIndex $a.Index -AddressFamily IPv4 -PolicyStore PersistentStore -ErrorAction SilentlyContinue |
                    Where-Object { $_.IPAddress -eq $address } | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue -WhatIf:$WhatIf
            }
            Add-Step ("removed address(es) {0} from '{1}'" -f ((@($Ip) + $extra) -join ", "), $a.Name)
        }
        $report.ok = $true
    }
    else {
        $report.mode = "init"
        if ($PrefixLength -lt 8 -or $PrefixLength -gt 30) { throw "PrefixLength must be between 8 and 30." }

        $report.adapters = Get-AdapterReport

        # ---- firewall state (readable without admin) ----
        $rule = Get-NetFirewallRule -DisplayName $RuleSyncthing -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($rule) {
            $report.firewall.syncthingRule = $true
            $appFilter = $rule | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue
            if ($SyncthingExe -and $appFilter -and $appFilter.Program -ieq [IO.Path]::GetFullPath($SyncthingExe)) {
                $report.firewall.syncthingPathMatches = $true
            }
        }
        $report.firewall.pingRule = [bool](Get-NetFirewallRule -DisplayName $RulePing -ErrorAction SilentlyContinue | Select-Object -First 1)
        $report.ipConfigured = Test-AddressesConfigured $report.adapters
        if (@($report.adapters).Count -eq 0) { Add-Error "No Ethernet adapter, USB link or Bluetooth adapter found." }

        if ($CheckOnly) {
            # Report only: nothing is changed, so "ok" means the check itself worked.
            $report.mode = "check"
            $report.ok = ($report.errors.Count -eq 0)
        }
        else {
            if (-not $report.isAdmin -and -not $WhatIf) { throw "Administrator rights are required. Right-click and choose 'Run as administrator'." }
            if (-not $SyncthingExe -or -not (Test-Path $SyncthingExe)) { throw "Syncthing executable not found: $SyncthingExe" }

            # Refuse to open the firewall for a Syncthing build that is not ours.
            $hash = (Get-FileHash $SyncthingExe -Algorithm SHA256).Hash
            if ($hash -ne $ExpectedSyncthingHash) {
                throw "runtime\syncthing.exe does not match the verified Syncthing v2.1.7 build (SHA256 $hash). Re-copy the official file and try again."
            }

            # ---- firewall rules (idempotent: recreate) ----
            foreach ($name in @($RuleSyncthing, $RulePing)) {
                Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -WhatIf:$WhatIf
            }
            $program = [IO.Path]::GetFullPath($SyncthingExe)
            New-NetFirewallRule -DisplayName $RuleSyncthing -Direction Inbound -Action Allow -Profile Any -Enabled True -Program $program -Protocol TCP -WhatIf:$WhatIf | Out-Null
            New-NetFirewallRule -DisplayName $RuleSyncthing -Direction Inbound -Action Allow -Profile Any -Enabled True -Program $program -Protocol UDP -WhatIf:$WhatIf | Out-Null
            Add-Step "firewall: inbound TCP+UDP allowed for runtime\syncthing.exe (all network types)"
            New-NetFirewallRule -DisplayName $RulePing -Direction Inbound -Action Allow -Profile Any -Enabled True -Protocol ICMPv4 -IcmpType 8 -RemoteAddress $scopes -WhatIf:$WhatIf | Out-Null
            Add-Step "firewall: ping allowed from $Subnet"

            # ---- extra address on the target adapters ----
            $addressFor = @{ wired = $Ip; usb = $Ip; bluetooth = $Ip }
            if ($BluetoothIp) { $addressFor["bluetooth"] = $BluetoothIp }
            if ($UsbIp) { $addressFor["usb"] = $UsbIp }
            $verb = "added to"
            if ($WhatIf) { $verb = "would be added to" }
            foreach ($a in (Get-TargetAdapters)) {
                $address = $addressFor[$a.Kind]
                if (-not (Test-Usable $a)) {
                    Add-Step ("skipped '{0}': the adapter is {1} in Windows" -f $a.Name, $a.Status)
                    continue
                }
                if (Test-IpOnAdapter $a.Index $address) {
                    Add-Step ("address {0} already present on '{1}'" -f $address, $a.Name)
                    continue
                }
                try {
                    # The default policy store is "active + persistent", so one call is enough.
                    New-NetIPAddress -InterfaceIndex $a.Index -IPAddress $address -PrefixLength $PrefixLength -WhatIf:$WhatIf | Out-Null
                    Add-Step ("address {0}/{1} {2} '{3}' ({4})" -f $address, $PrefixLength, $verb, $a.Name, $a.Kind)
                }
                catch {
                    Add-Error ("could not add address {0} to '{1}': {2}" -f $address, $a.Name, $_.Exception.Message)
                }
            }

            if ($WhatIf) {
                # Nothing was changed, so there is nothing to read back.
                $report.mode = "whatif"
                $report.ok = ($report.errors.Count -eq 0)
            }
            else {
                # ---- read back ----
                $report.adapters = Get-AdapterReport
                $report.firewall.syncthingRule = [bool](Get-NetFirewallRule -DisplayName $RuleSyncthing -ErrorAction SilentlyContinue | Select-Object -First 1)
                $report.firewall.pingRule = [bool](Get-NetFirewallRule -DisplayName $RulePing -ErrorAction SilentlyContinue | Select-Object -First 1)
                $report.firewall.syncthingPathMatches = $report.firewall.syncthingRule
                $report.ipConfigured = Test-AddressesConfigured $report.adapters
                if (-not $report.ipConfigured) { Add-Error "No usable adapter received its address. Is there an Ethernet port, a USB link or a Bluetooth adapter?" }
                $report.ok = ($report.errors.Count -eq 0 -and $report.firewall.syncthingRule)
            }
        }
    }
}
catch {
    Add-Error $_.Exception.Message
}
finally {
    $json = $report | ConvertTo-Json -Depth 5
    if ($ResultFile) {
        try { [IO.File]::WriteAllText($ResultFile, $json, (New-Object Text.UTF8Encoding($false))) } catch { Write-Verbose ("could not write result file: " + $_.Exception.Message) }
    }
    Write-Output $json
}
if (-not $report.ok -and -not $CheckOnly -and -not $WhatIf) { exit 1 }
exit 0
