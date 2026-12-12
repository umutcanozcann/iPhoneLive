# Uploads firmware over Wi-Fi and verifies the new version.
# The PC must be able to reach the board (its own AP S2HID-xxxx or the shared network).
#   .\tools\ota_upload.ps1                      # .pio\build\s2\firmware.bin
#   .\tools\ota_upload.ps1 -Bin file.bin -Ip 192.168.4.1
param(
    [string]$Bin = "$PSScriptRoot\..\.pio\build\s2\firmware.bin",
    [string]$Ip = "192.168.4.1",
    [string]$User = "admin",
    [string]$Pass = "",
    [int]$WaitSec = 40
)
$ErrorActionPreference = 'Stop'
if (-not $Pass) {
    # Without -Pass, OTA_PASSWORD is read from include\secrets.h
    $sec = Join-Path $PSScriptRoot '..\include\secrets.h'
    $m = Select-String -Path $sec -Pattern '#define\s+OTA_PASSWORD\s+"([^"]*)"' | Select-Object -First 1
    if (-not $m) { throw "OTA password not found: pass -Pass or create include\secrets.h" }
    $Pass = $m.Matches[0].Groups[1].Value
}
$Bin = (Resolve-Path $Bin).Path
$hash = (Get-FileHash $Bin -Algorithm SHA256).Hash
Write-Host "File  : $Bin ($((Get-Item $Bin).Length) bytes)"
Write-Host "SHA256: $hash"

$before = curl.exe -s --max-time 5 "http://$Ip/info"
if (-not $before) { throw "Board not responding at $Ip (is the PC on the same network / S2HID AP?)" }
Write-Host "Before: $before"

$result = (curl.exe -s --max-time 180 -u "${User}:${Pass}" -F "firmware=@$Bin" "http://$Ip/update") -join "`n"
Write-Host "Reply : $result"
if (-not $result.StartsWith('OK')) { throw "Upload failed (empty reply = connection dropped / board reset)" }

Write-Host "Board is rebooting, waiting..."
$t0 = Get-Date
Start-Sleep -Seconds 4
while (((Get-Date) - $t0).TotalSeconds -lt $WaitSec) {
    $after = curl.exe -s --max-time 3 "http://$Ip/info"
    if ($after) { Write-Host "After : $after"; exit 0 }
    Start-Sleep -Seconds 2
}
throw "Board did not come back within $WaitSec s (did the PC reconnect to the network?)"
