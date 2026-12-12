# ESP32-S2 USB HID — driven over Wi-Fi, updated over Wi-Fi

PlatformIO project for the ESP32-S2FNR2 (4 MB flash, 2 MB PSRAM). The board shows up
on USB as a keyboard, a relative mouse, an absolute mouse and a consumer-control
device; the PC drives it over Wi-Fi. Firmware updates also go over Wi-Fi (OTA, with
rollback). Next stage: USB Ethernet (NCM) bridged over Wi-Fi to a PC counterpart.

## USB HID pipe
The firmware is a dumb pipe ([lib/HidPipe](lib/HidPipe/HidPipe.h)): the PC sends raw
reports and delays, the board replays them with device-side timing, so Wi-Fi jitter
does not change gesture timing. Key maps and gestures live in the PC client.

| Report ID | Device | Bytes |
|---|---|---|
| 1 | keyboard | modifiers, reserved, 6 key codes |
| 2 | relative mouse | buttons, dx int16, dy int16, wheel int8 |
| 3 | consumer control | 16-bit usage (0 = release) |
| 4 | absolute mouse | buttons, x 0..32767, y 0..32767 |

The report map is the one the BLE HID server used on an iPhone (pointer via
AssistiveTouch). Protocol on TCP port 5555, one client at a time, one command per line:

```
AUTH <OTA_PASSWORD>     -> OK
R <id> <hex>            queue a report         D <ms>   queue a delay (0..10000)
M                       marker; "M <n>" comes back when everything before it ran
X                       clear the queue, release everything -> OK
I                       info (JSON)            P        -> PONG
```

`POST /hid` (HTTP Basic auth) takes the same lines in the body and answers when they
have run. Safety: held keys/buttons are released when the TCP client disconnects, is
replaced, or is silent for 15 s with something still held (`HID_HOLD_TIMEOUT_MS`).

### PC client
[tools/s2hid.py](tools/s2hid.py) (Python 3, no extra packages; password read from `secrets.h`):

```powershell
python tools\s2hid.py --host s2hid.local info
python tools\s2hid.py tap 0.5 0.5             # absolute pointer, fractions of the screen
python tools\s2hid.py long 0.5 0.5 800
python tools\s2hid.py scroll 0.5 0.5 3        # >0 scrolls content down
python tools\s2hid.py key cmd+h
python tools\s2hid.py type "hello" --layout us   # or trq (Turkish Q)
python tools\s2hid.py release
```

Gesture timings are the ones measured over BLE on an iPhone: 150 ms settle before a
click, 40 ms per wheel notch, 50 ms key hold, 30/30 ms per typed character. In Python:
`with S2Hid('s2hid.local') as h: h.tap(0.5, 0.5)`.

### USB notes
- USB is started by the firmware (`ARDUINO_USB_CDC_ON_BOOT=0`) so product name and
  `USB_POWER_MA` (100 mA, what a phone budgets for the accessory) are set first.
- `USB_CDC_ENABLED` adds a CDC log port. It must be turned off for the USB Ethernet
  stage: the ESP32-S2 has too few IN endpoints for CDC + HID + NCM. Logs are also
  served at `/log` (HTTP Basic auth) for when no USB serial port is available.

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
Writing it to `0xe000` also resets otadata, so the board boots `app0`.

- If the board does not come back after flashing (no new COM port, no Wi-Fi), tap RST once:
  the watchdog reset after a ROM USB flash does not always start the new firmware.
- Long reads over the ROM USB link (e.g. a full `read-flash`) can stall with a write timeout;
  read in 256 KB chunks instead.

### USB re-flash without buttons
While this firmware runs, its USB CDC port (e.g. COM10) accepts the 1200-baud touch:
opening it at 1200 baud and dropping DTR reboots the board into ROM download mode
(shows up as `303A:0002`, e.g. COM3), then flash as above.

```powershell
python -c "import serial,time; s=serial.Serial(); s.port='COM10'; s.baudrate=1200; s.dtr=True; s.open(); time.sleep(0.2); s.dtr=False; s.close()"
```

(The port error that python prints is expected: the board resets while the port is open.)

## Updating over Wi-Fi (OTA)
- On boot the board starts its own access point `S2HID-xxxx` (last 4 hex digits of the MAC) at `192.168.4.1`.
- If a network is set in `secrets.h`, it also joins that network (`s2hid.local`).
- From the PC: `.\tools\ota_upload.ps1 -Ip <address>` — uploads, waits for the reboot and checks the version via `/info`.
- From a browser (including iPhone Safari): `http://<address>/` → user `admin`, password `OTA_PASSWORD`.
- Fallback: `$env:S2HID_OTA_PASS="..."; pio run -e s2_ota -t upload`

Endpoints: `/` (admin page, auth), `/info` (JSON), `/version`, `/log` (auth), `POST /update`,
`POST /wifi`, `POST /reboot`, `POST /hid` (auth).

`/info` reports `version`, `partition` (`app0`/`app1`), `ota_state` and `reset_reason`
(`esp_reset_reason_t`: 1 power-on, 3 software, 6 task watchdog, ...).

## Rollback protection
The bootloader is built with app rollback enabled. After an OTA update the new image
boots as `pending_verify`; OtaService confirms it (`valid`) only after it has run for
`OTA_HEALTHY_MS` (30 s) or when it accepts the next upload. The loop task watchdog
(5 s) is enabled in `OtaService::begin()`. If the new image crashes, hangs or reboots
before it is confirmed, the bootloader boots the previous slot again.

Limits: once an image is `valid`, a later hang only reboots it (it stays on that image);
a firmware that disables Wi-Fi or never calls `OtaService::loop()` but keeps feeding the
watchdog is not caught. Code that blocks for more than 5 s must call `feedLoopWDT()`.

Self-test build: `-DOTA_SELFTEST_HANG` hangs on purpose at 10 s uptime; uploading it must
end with the board back on the previous version and `reset_reason` 6.

## Status LED
GPIO15 (`STATUS_LED_PIN` in `config.h`): blinks while joining the configured Wi-Fi
network, off once connected. Off as well when no network is configured.

## Partitions
`min_spiffs.csv`: otadata + app0/app1 (1920K each) → OTA alternates between the two slots.

## Rule
Every new firmware must call `OtaService::begin(FW_VERSION)` first in `setup()` and
`OtaService::loop()` in `loop()`. Together with rollback protection this keeps the board
updatable over Wi-Fi when new HID/Ethernet code is broken.

## Tested on hardware (2026-12-12)
- USB flash 1.0.0 → OTA 1.0.1 (app1) → OTA 1.0.2 (app0) over the home network.
- Wrong OTA password: HTTP 401, board keeps running.
- OTA `pending_verify` → `valid` after 30 s.
- Hang self-test: board fell back from the test image to the previous version (`reset_reason` 6).
- OTA over the board's own access point (`192.168.4.1`).
- 1200-baud touch on the firmware's CDC port → ROM download mode → USB re-flash, no buttons
  (tested on 1.0.x, before USB was started by the firmware; not re-tested on 1.1.x).

HID pipe, on a Windows PC (1.1.2): enumerates as keyboard, two mice, consumer control
and CDC; relative and absolute mouse (cursor within 1 px of target), Scroll Lock toggle,
500 ms device-side delay (510 ms measured), release on `X` / disconnect / 15 s silence,
wrong password and second client refused, `POST /hid` with and without auth.
Move + sync round trip over the home network: ~15 ms.

**Not tested yet on an iPhone over USB**: pointer, tap, scroll, keys, Turkish Q layout,
consumer Home, and running from the phone's power.
