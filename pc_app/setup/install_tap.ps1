# Installs the TAP-Windows6 driver and configures the "S2HID TAP" adapter that iPhoneLive
# bridges to the board's USB Ethernet. Run once, from an elevated PowerShell:
#
#   powershell -ExecutionPolicy Bypass -File install_tap.ps1 -Zip <path>\dist.win10.zip
#
# dist.win10.zip comes from https://github.com/OpenVPN/tap-windows6/releases (9.27.0).
# Without -Zip the script only configures an adapter that is already installed.
param(
    [string]$Zip,
    [string]$Sha256 = '36E2609B7CEEFEDCB978CE5C48CAF9E0E5AF83423717C4E2E3C1D7EBCA8F62A5',  # 9.27.0 dist.win10.zip
    [string]$Name = 'S2HID TAP'
)
$ErrorActionPreference = 'Stop'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).
    IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw 'Run this script from an elevated (administrator) PowerShell.' }

if ($Zip) {
    $hash = (Get-FileHash -Algorithm SHA256 $Zip).Hash
    if ($hash -ne $Sha256) { throw "SHA-256 of $Zip is $hash, expected $Sha256 (pass -Sha256 for another release)." }
    $dir = Join-Path $env:TEMP "tap-windows6-$($hash.Substring(0, 8))"
    Expand-Archive -Path $Zip -DestinationPath $dir -Force
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'amd64' }
    $drv = Get-ChildItem $dir -Recurse -Directory | Where-Object Name -eq $arch | Select-Object -First 1
    if (-not $drv) { throw "No $arch driver folder in $Zip" }
    # Adds one more adapter even if TAP-Windows6 (e.g. from OpenVPN) is already installed.
    & (Join-Path $drv.FullName 'devcon.exe') install (Join-Path $drv.FullName 'OemVista.inf') tap0901
    if ($LASTEXITCODE -ne 0) { throw "devcon failed ($LASTEXITCODE)" }
    Start-Sleep -Seconds 3
}

$a = Get-NetAdapter -Name $Name -ErrorAction SilentlyContinue
if (-not $a) {
    # The newest TAP adapter that has no custom name yet
    $a = Get-NetAdapter | Where-Object { $_.InterfaceDescription -match 'TAP-Windows Adapter V9' -and $_.Name -notmatch 'S2HID' } |
        Sort-Object ifIndex -Descending | Select-Object -First 1
    if (-not $a) { throw 'No TAP-Windows Adapter V9 found: install the driver first (-Zip).' }
    Rename-NetAdapter -Name $a.Name -NewName $Name
}

# The ESP32-S2 lwIP stack cannot reassemble IP fragments, so tunnel datagrams PC->board must
# stay below 1472 bytes: frames from this adapter are kept at <= 1414 bytes.
Set-NetAdapterAdvancedProperty -Name $Name -RegistryKeyword MTU -RegistryValue 1400 -ErrorAction SilentlyContinue
netsh interface ipv4 set subinterface "$Name" mtu=1400 store=persistent | Out-Null
# Tested with IPv6 off: AirPlay otherwise prefers IPv6 link-local on this adapter.
Disable-NetAdapterBinding -Name $Name -ComponentID ms_tcpip6

Get-NetAdapter -Name $Name | Format-List Name, InterfaceDescription, Status
Get-NetIPInterface -InterfaceAlias $Name -AddressFamily IPv4 | Format-List NlMtu
Write-Output "Done. iPhoneLive opens '$Name' without administrator rights."
