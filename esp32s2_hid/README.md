# ESP32-S2 USB HID — Wi-Fi OTA base

PlatformIO project for the ESP32-S2FNR2 (4 MB flash, 2 MB PSRAM). This stage
contains only Wi-Fi + OTA. Next stages: USB keyboard/mouse HID and USB Ethernet
(bridged over Wi-Fi to a counterpart program on the PC).

## Setup
1. Copy `include\secrets.example.h` to `include\secrets.h` and fill it in
   (AP password, OTA password, optional 2.4 GHz Wi-Fi network). `secrets.h` is not tracked by git.
2. Build: `pio run -e s2`

## First flash (USB, once)
Put the board into ROM download mode (hold BOOT → tap RST → release BOOT), then:

```powershell
esptool --port COM3 --after watchdog-reset write-flash 0x1000 .pio\build\s2\bootloader.bin 0x8000 .pio\build\s2\partitions.bin 0xe000 boot_app0.bin 0x10000 .pio\build\s2\firmware.bin
```

`boot_app0.bin` is in `%USERPROFILE%\.platformio\packages\framework-arduinoespressif32\tools\partitions\`.

## Updating over Wi-Fi (OTA)
- On boot the board starts its own access point `S2HID-xxxx` (last 4 hex digits of the MAC) at `192.168.4.1`.
- If a network is set in `secrets.h`, it also joins that network (`s2hid.local`).
- From the PC: `.\tools\ota_upload.ps1 -Ip <address>` — uploads, waits for the reboot and checks the version via `/info`.
- From a browser (including iPhone Safari): `http://<address>/` → user `admin`, password `OTA_PASSWORD`.
- Fallback: `$env:S2HID_OTA_PASS="..."; pio run -e s2_ota -t upload`

Endpoints: `/` (admin page, auth), `/info` (JSON), `/version`, `POST /update`, `POST /wifi`, `POST /reboot`.

## Status LED
GPIO15 (`STATUS_LED_PIN` in `config.h`): blinks while joining the configured Wi-Fi
network, off once connected. Off as well when no network is configured.

## Partitions
`min_spiffs.csv`: otadata + app0/app1 (1920K each) → OTA alternates between the two slots.

## Rule
Every new firmware must call `OtaService::begin(FW_VERSION)` first in `setup()` and
`OtaService::loop()` in `loop()`, so the board can be recovered over Wi-Fi even if
the HID/Ethernet code crashes.
