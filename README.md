# iPhoneLive

**Drive an iPhone from a PC through one USB cable, with nothing installed on the phone.**

An ESP32-S2 board plugged into the iPhone shows up as three ordinary USB devices:

* a **keyboard and mouse**;
* a **USB Ethernet adapter**, which carries AirPlay screen mirroring to the PC;
* a **128 GB USB drive**.

The PC reaches the board over Wi-Fi. A Windows program, `iPhoneLive.exe`, puts it all together:

* the phone's screen appears in a window;
* clicks and keys on that window go to the phone;
* whatever the phone saves on the drive lands in a folder on the PC;
* a local HTTP API lets scripts and AI models do the same.

![The iPhoneLive window: the phone's screen on the left, controls on the right](docs/img/app-window.png)

*The PC program with the phone's screen mirrored over the USB cable. Here the phone shows Get Info for the iPhoneLive USB drive: exFAT, 137.43 GB.*

Why it exists:
* **Short term:** use the phone from the PC comfortably.
* **Long term:** let AI models run on-device examinations by themselves, with every step logged.

---

## Contents

- [What the phone sees](#what-the-phone-sees)
- [Architecture](#architecture)
- [The stages, one by one](#the-stages-one-by-one)
  1. [Wi-Fi OTA with rollback](#1-wi-fi-ota-with-rollback)
  2. [USB HID driven over Wi-Fi](#2-usb-hid-driven-over-wi-fi)
  3. [USB Ethernet tunnelled to the PC](#3-usb-ethernet-tunnelled-to-the-pc)
  4. [Screen mirroring over the cable](#4-screen-mirroring-over-the-cable)
  5. [The PC program](#5-the-pc-program)
  6. [Automation API and the fast layer](#6-automation-api-and-the-fast-layer)
  7. [USB drive: a 128 GiB image that grows as it is written](#7-usb-drive-a-128-gib-image-that-grows-as-it-is-written)
- [Measurements](#measurements)
- [Hardware](#hardware)
- [Setup](#setup)
- [API reference](#api-reference)
- [Safety and evidence handling](#safety-and-evidence-handling)
- [Known limits](#known-limits)
- [Next: ESP32-P4 + ESP32-C6](#next-esp32-p4--esp32-c6)
- [Repository layout](#repository-layout)
- [Third-party software](#third-party-software)
- [License](#license)

---

## What the phone sees

| | |
|---|---|
| ![Settings → Ethernet: interface S2HID, address 169.254.106.150](docs/img/phone-ethernet.png) | ![Files: the IPHONELIVE location and its Get Info sheet, exFAT, 137.43 GB](docs/img/phone-usb-drive.png) |
| **Ethernet:** *Settings → Ethernet* lists the board as interface **S2HID**. It gets a 169.254.x.x link-local address, and AirPlay finds the PC through it. | **USB drive:** *Files → Browse → IPHONELIVE*. Get Info shows **exFAT, 137.43 GB** (128 GiB), with 20.7 MB used after one saved file. |

The keyboard and mouse need no setting on the phone apart from **AssistiveTouch**, which iOS requires before it shows a mouse pointer ([settings](#5-on-the-phone)). Home, Spotlight and typing work with both the Turkish Q and US layouts.

![Spotlight opened and "Dosyalar" typed through the board's keyboard](docs/img/phone-spotlight.png)

*Spotlight (Cmd+Space) opened and "Dosyalar" typed, all through the board's USB keyboard.*

---

## Architecture

![Architecture: iPhone, USB, ESP32-S2, Wi-Fi, PC](docs/img/architecture.svg)

The firmware is a set of **dumb pipes**. Each USB function has its own Wi-Fi port, and the board forwards bytes without interpreting them:

| USB function | Board module | Wi-Fi link | PC side |
|---|---|---|---|
| HID: keyboard, relative mouse, absolute mouse, consumer keys | [`HidPipe`](esp32s2_hid/lib/HidPipe/) | TCP 5555, text lines | [`HidClient`](pc_app/iPhoneLive/HidClient.cs) |
| CDC-NCM Ethernet | [`NetPipe`](esp32s2_hid/lib/NetPipe/) | UDP 5556, one frame per datagram | [`TapBridge`](pc_app/iPhoneLive/TapBridge.cs) → TAP adapter → uxplay |
| Mass storage (SCSI) | [`StoragePipe`](esp32s2_hid/lib/StoragePipe/) | TCP 5557, block requests | [`UsbDrive`](pc_app/iPhoneLive/UsbDrive.cs) → `drive.img` |
| (none) | [`OtaService`](esp32s2_hid/lib/OtaService/) | HTTP 80: `/info`, `/log`, `/update` | [`BoardApi`](pc_app/iPhoneLive/BoardApi.cs) |

The PC does the thinking: gestures and key maps, Ethernet bridging, the file system, timing and the log. A firmware update is needed only when a USB function changes.

All four functions share the ESP32-S2's small USB endpoint budget:

![USB endpoint budget](docs/img/usb-endpoints.svg)

---

## The stages, one by one

The project was built in this order, and each stage was tested on hardware before the next one started.

### 1. Wi-Fi OTA with rollback

The board is flashed over USB once; every later update goes over Wi-Fi.

* **Access point:** on boot the board starts its own access point, `S2HID-xxxx`, and also joins a configured 2.4 GHz network as `s2hid.local`.
* **Updates:**
  * from the PC: `tools/ota_upload.ps1` (HTTP `/update` with Basic auth);
  * from any browser, including Safari on the phone: the admin page at `http://s2hid.local/`;
  * also supported: ArduinoOTA.
* **Rollback:** a new image boots as `pending_verify`. It becomes `valid` only after 30 s of healthy running. If it crashes, hangs (loop watchdog, 5 s) or reboots before then, the bootloader goes back to the previous slot.
* **Tested:** a deliberate hang build returned to the previous version by itself, with `reset_reason` 6.

The board can therefore stay plugged into the phone while its firmware changes. Every later stage was deployed this way.

### 2. USB HID driven over Wi-Fi

The board enumerates as a keyboard, a relative mouse, an absolute mouse and a consumer-control device. The PC sends raw reports and delays; the board replays them with its own timing, so Wi-Fi jitter does not change a tap or a long press.

```
AUTH <password>      R <id> <hex>   queue a report     D <ms>  queue a delay
M                    marker, echoed when everything before it has run
X                    clear and release everything        P  ping
```

The board releases held keys and buttons when the client disconnects, sends `X`, or stays silent for 15 s.

On the iPhone:
* the absolute pointer lands where it is sent (checked at (0.5, 0.5) and (0.25, 0.25) of the screen);
* a tap opens Spotlight and Esc closes it;
* Home is consumer usage `0x223`;
* Turkish Q and US typing both work.

### 3. USB Ethernet tunnelled to the PC

The board also presents a **CDC-NCM** network adapter, using TinyUSB's NCM class. It does not route anything. Each Ethernet frame from the phone goes out as a UDP datagram to the PC, and frames from the PC go back the same way. On the PC a **TAP-Windows6** adapter named `S2HID TAP` turns those datagrams back into an Ethernet port.

The phone and the PC therefore sit on the same Ethernet segment:
* both pick 169.254.x.x link-local addresses;
* mDNS and AirPlay discovery work as on a real cable.

Three details made it work:
* `tud_network_init_cb` is never called for NCM, so the firmware does not wait for it.
* The board's lwIP has no IP reassembly. PC→board datagrams are kept at ≤ 1472 bytes by giving the TAP adapter an MTU of 1400.
* The NCM driver is traced with `-Wl,--wrap` on the `netd_*` functions. That trace showed the iPhone's GET_NTB_PARAMETERS / SET_INTERFACE sequence and NCM16 blocks.

### 4. Screen mirroring over the cable

![Mirroring path](docs/img/mirroring-path.svg)

With the Ethernet link up, the phone's **Screen Mirroring** finds `uxplay-windows`, the AirPlay receiver running on the PC, as if it were on the same Wi-Fi. The video then travels over the USB cable and the board's Wi-Fi link.

Things that had to be solved on Windows:
* **uxplay needs a console.** It is a GUI-subsystem program, so iPhoneLive starts it inside a pseudo-console (ConPTY) and a job object. If iPhoneLive exits, uxplay goes with it.
* **Stale uxplay options.** uxplay reads its options from its own `arguments.txt`. A leftover `-s 1284x2778` forced H.265 and made the phone drop the session after about 2 s. iPhoneLive writes its own options (`-n uxplay-windows -nh`) and keeps a backup of the user's file.
* **Off-screen capture.** The mirror window is parked off-screen and captured with `PrintWindow`, which stays fresh off-screen (about 150 frames/s measured). The user sees the phone only inside iPhoneLive.

### 5. The PC program

`pc_app/iPhoneLive` is a self-contained **C# WinForms** program (.NET 9):

* **Mirror:** the phone's screen, scaled.
  * Mouse click = tap; wheel = scroll; drag = swipe.
  * Keyboard goes to the phone, and the Windows key becomes **Cmd** through a low-level keyboard hook.
* **Board:** version, partition, OTA state, USB/HID/NCM status, firmware update, board log.
* **Connection:** *Start all* opens the TAP bridge, starts uxplay, connects HID and attaches the USB drive, then reconnects HID by itself if the link drops.
* **iPhone:**
  * Home, Spotlight, Esc;
  * typing with a layout choice;
  * *Settled shot*, *Scroll-capture*, *Release all*;
  * a note box for the log.
* **USB drive:** attach/detach, extract now, open files, **New drive**.
* **Automation API:** on/off, with a bearer token.

![USB drive and API controls](docs/img/app-panel-usb-api.png)

*Lower half of the control panel. The drive is attached as 131072 MiB (128 GiB). The status line shows the last file the phone saved; its name is hidden here.*

Every session gets its own folder under `%USERPROFILE%\iPhoneLive\sessions\<date-time>\` containing:
* `log.md` and `log.jsonl`: every action with local and UTC time and its source (`user`, `api` or `app`);
* `screens\`: screenshots as PNG, each with its SHA-256 in the log;
* `usb_drive\files` and `usb_drive\system`: what the phone saved on the drive.

The program also publishes the device it is mirroring in `%USERPROFILE%\iPhoneLive\mirror_device.json`, so other tools can check which phone they are about to drive.

### 6. Automation API and the fast layer

A local HTTP API on `127.0.0.1:8765` (bearer token) exposes the screen and every gesture. It was built so an AI model can examine a phone by itself, and so the existing examination scripts could move from a Bluetooth HID setup to this board.

The **fast layer** makes automated steps reliable without fixed sleeps:

* **No blind input:** before an action, the program can wait until the picture is still, so it never taps a screen that is still animating.
* **Change and settle:** after an action, it waits for the screen to change and then to settle (0.3 s, or 0.8 s after a scroll) before taking the screenshot. Every action returns:
  * `changed`, and how long the wait took;
  * the saved PNG with its SHA-256.
* **Scroll capture:** this is the `cek` endpoint ("çek" is Turkish for "capture").
  * It pages through a list, a chat or a settings screen, saving one screenshot per page.
  * Consecutive pages are checked for overlap by comparing row profiles, so nothing between them is skipped.
  * It stops by itself at the end of the list.

![Scroll capture: six pages of Settings; pages 4 to 6 are identical because the list ended](docs/img/scroll-capture.png)

*Scroll capture of iOS Settings: six pages in 15 s with 59-69 % overlap between neighbours. Pages 4-6 did not move, so the capture stopped at the end of the list.*

### 7. USB drive: a 128 GiB image that grows as it is written

![USB drive data path and image growth](docs/img/usb-drive.svg)

The third USB function is a **mass-storage device** backed by a disk image on the PC. iPhoneLive copies whatever the phone saves on it into the session folder and logs each file with its SHA-256.

* **What the phone sees:**
  * a 128 GiB exFAT drive, 137.43 GB in Get Info;
  * 128 KiB clusters, so the free-space bitmap the phone reads at mount time is only 128 KiB.
* **What the PC stores:**
  * `drive.img` is an NTFS **sparse file**: a new one is 6.7 MB;
  * it grows only as the phone writes; after a 12.6 MB file it was 28.6 MB;
  * reads beyond the end of the file return zeros.
* **Extraction:**
  * Three seconds after the last write, iPhoneLive walks the exFAT directory (its own reader, no mounting).
  * It copies new or changed files into `usb_drive\files`. Files are never overwritten; a second version becomes `name (v2).ext`.
  * The phone's own metadata goes to `usb_drive\system`: the Spotlight index, `.fseventsd`, `._*` files.
* **Times:** file times are taken with the phone's recorded UTC offset. iOS writes its own offset next to the local time, so the logged UTC is the real moment of writing.
* **One drive across sessions:** iOS keeps its cached FAT across a medium change of the same size. A fresh image per session therefore got a mix of two disks: data written, directory entry missing.
  * Now the image persists in `%USERPROFILE%\iPhoneLive\usb_drive\`.
  * The PC sends its volume id when it attaches. If a different image appears in the same boot, firmware 1.3.1 re-enumerates USB, so the phone forgets the old disk.
  * *New drive* keeps the old image under a timestamped name.
* **SCSI on the board:** reads and writes are answered asynchronously, so the USB task never waits on Wi-Fi. The medium is present only while the PC is connected, and UNIT ATTENTION tells the phone when it changes.

The formatter and reader were checked against Windows:
* A 4 GiB image from the same code mounted as exFAT.
* `chkdsk` found no problems before and after Windows wrote a file into a folder with a non-ASCII name.
* iPhoneLive's reader extracted that file with the same SHA-256.

`iPhoneLive.exe --make-drive <image> <GiB>` and `--extract-drive <image> <dir>` exist for such checks.

---

## Measurements

All measured on the hardware listed below (December 2026).

| What | Result |
|---|---|
| HID round trip (move + sync marker) over home Wi-Fi | ~15 ms |
| Device-side delay accuracy | 500 ms requested → 510 ms measured |
| Absolute pointer accuracy (Windows test) | within 1 px |
| Ethernet bridge, USB → Wi-Fi | ~5.5 Mbit/s without loss |
| Ethernet bridge, Wi-Fi → USB | ~3.7 Mbit/s |
| Ping phone ↔ PC over the bridge | 6-16 ms |
| AirPlay mirroring traffic | 0.2-0.5 Mbit/s |
| Mirror capture (`PrintWindow`, off-screen) | ~150 frames/s possible |
| Latest frame through the API | 33 ms |
| Settled screenshot through the API | 60 ms |
| Key or tap action including the settled screenshot | 1.2-1.4 s |
| Scroll capture of a settings list | 6 pages in 15 s, 59-69 % overlap, end of list detected |
| USB drive write speed (phone → PC image) | ~130-170 KB/s |
| 12.6 MB file saved from the Files app | ~1.5 min until it was in the session folder |
| New 128 GiB drive image on disk | 6.7 MB |

The USB drive is the slowest part. Every SCSI request makes a round trip over Wi-Fi. It suits documents, exports and chat archives; photo libraries would take long. See [Next](#next-esp32-p4--esp32-c6).

---

## Hardware

| Part | Notes |
|---|---|
| ESP32-S2 board | ESP32-S2FNR2 (4 MB flash, 2 MB PSRAM), LOLIN S2 Mini compatible; status LED on GPIO15 |
| USB adapter for the phone | For a Lightning iPhone: a Lightning-to-USB camera adapter **with a power input**. Without external power, the board browned out at boot under the phone's power budget. |
| PC | Windows x64 (tested on Windows 11) on the same network as the board, which uses 2.4 GHz Wi-Fi |

AssistiveTouch must be on for the pointer to appear.

---

## Setup

### 1. Firmware

Requirements: [PlatformIO](https://platformio.org/) with the espressif32 platform (Arduino 3.x).

```powershell
cd esp32s2_hid
copy include\secrets.example.h include\secrets.h   # set the AP / OTA passwords and your 2.4 GHz Wi-Fi
pio run -e s2
```

**First flash over USB:** hold BOOT, tap RST, release BOOT, then flash with esptool. The exact command is in [esp32s2_hid/README.md](esp32s2_hid/README.md#first-flash-usb-once).

**Later flashes over Wi-Fi:**

```powershell
.\tools\ota_upload.ps1 -Ip s2hid.local
```

### 2. TAP adapter (once, as administrator)

1. Download `dist.win10.zip` (9.27.0) from [OpenVPN/tap-windows6 releases](https://github.com/OpenVPN/tap-windows6/releases).
2. Run, from an elevated PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File pc_app\setup\install_tap.ps1 -Zip <path>\dist.win10.zip
```

The script:
* checks the SHA-256 of the zip;
* installs one TAP adapter and names it `S2HID TAP`;
* sets MTU 1400 and turns IPv6 off on it.

iPhoneLive itself runs without administrator rights.

### 3. uxplay-windows

Download [uxplay-windows](https://github.com/leapbtw/uxplay-windows/releases) and either:
* put its folder next to `iPhoneLive.exe` as `uxplay-windows\`, or
* pick its exe with *Setup → uxplay location…*.

It ships its own mDNS responder.

### 4. The PC program

Requirements: the [.NET 9 SDK](https://dotnet.microsoft.com/download).

```powershell
cd pc_app\iPhoneLive
dotnet build -c Release
.\bin\Release\net9.0-windows\iPhoneLive.exe
```

First run:
1. Enter the board host (`s2hid.local`) and the board password (stored DPAPI-protected), then press **Save**.
2. Press **Start all**.
3. On the phone, open **Control Center → Screen Mirroring → uxplay-windows**.

### 5. On the phone

**Pointer:**
1. Turn on *Settings → Accessibility → Touch → **AssistiveTouch***.
2. Turn off **Always Show Menu**: the round AssistiveTouch button then hides while the board's pointer is attached, so it does not cover the screen.
3. Leave **Perform Touch Gestures** on, so clicks act like finger taps.

The board is listed under *Pointer Devices → Devices* as **S2HID**.

![AssistiveTouch settings: AssistiveTouch on, Always Show Menu off, Perform Touch Gestures on, Devices lists S2HID](docs/img/phone-setup-assistivetouch.png)

**Mirroring:** open *Control Center → Screen Mirroring* and choose **uxplay-windows**. The PC is reached through the USB cable (the S2HID Ethernet link), not through Wi-Fi.

![Control Center with Screen Mirroring active, and the Screen Mirroring list with uxplay-windows ticked](docs/img/phone-setup-mirroring.png)

---

## API reference

Base URL `http://127.0.0.1:8765/api/`; every request needs `Authorization: Bearer <token>` (*Copy token* in the program).

* **Coordinates** are either `x`,`y` as fractions of the screen (0..1), or `px`,`py` in pixels of the current frame.
* **Action options:**
  * `wait`: ms to wait for the screen to change (default 2500);
  * `stable`: wait for a still screen first;
  * `save`: save the settled screenshot (default true);
  * `label`: added to the PNG file name.

| Method | Path | Body / query | Does |
|---|---|---|---|
| GET | `/status` | | HID, bridge, uxplay, mirror state, frame size, session folder |
| GET | `/screen` | `?settled=1&label=` | PNG of the latest frame; with `settled=1` it waits for a still screen and saves it (`X-Path`, `X-Sha256` headers) |
| POST | `/tap` | `x,y` or `px,py` | tap |
| POST | `/long` | `x,y`, `ms` (800) | long press |
| POST | `/scroll` | `x,y`, `n` | wheel notches (> 0 scrolls content down) |
| POST | `/drag` | `x1,y1,x2,y2`, `ms`, `fling` | pressed drag; `fling: true` releases while moving (page swipe on the home screen) |
| POST | `/key` | `combo` e.g. `cmd+space`, `enter`, `esc` | key combination |
| POST | `/type` | `text`, `layout` (`trq`/`us`) | type text; returns characters it could not type |
| POST | `/home` | `?wait=&label=` | Home button |
| POST | `/cek` | `x,y`, `n`, `max`, `label`, `top` | scroll capture: page screenshots until the end of the list |
| POST | `/release` | | release every key and button |
| POST | `/note` | `text` | write a note into the session log |

```powershell
$h = @{ Authorization = "Bearer $token" }
Invoke-RestMethod http://127.0.0.1:8765/api/key -Method Post -Headers $h -ContentType application/json -Body '{"combo":"cmd+space"}'
Invoke-RestMethod http://127.0.0.1:8765/api/type -Method Post -Headers $h -ContentType application/json -Body '{"text":"Settings","layout":"us"}'
Invoke-WebRequest "http://127.0.0.1:8765/api/screen?settled=1&label=after" -Headers $h -OutFile after.png
```

A tap answers with JSON like:

```json
{"seq":139,"action":"tap","changed":true,"waitMs":999,"durationMs":1240,
 "screenshot":"...\\screens\\00139_..._label.png","sha256":"2c75…","width":500,"height":1061}
```

---

## Safety and evidence handling

iPhoneLive is meant for live examination of phones that cannot be imaged, so it keeps a record of everything it does:

* **Logging:** every user, API and app action goes to `log.md` / `log.jsonl` with local and UTC time. Every screenshot and every extracted file is logged with its SHA-256.
* **No blind input:** API actions wait for a still screen before acting and report whether the screen changed. Held keys are released if the link drops (on the board, independently of the PC).
* **Local data:** sessions live under `%USERPROFILE%`, not in a synced folder. The API listens on 127.0.0.1 only and needs a token.
* **Files are never overwritten:** the drive image is kept across sessions, and *New drive* keeps the old one.
* **Device identity:** the mirrored device is published in `mirror_device.json`, so automation can refuse to work on the wrong phone.

---

## Known limits

* **Slow drive:** the USB drive moves ~130-170 KB/s.
* **Wi-Fi band:** the ESP32-S2 has 2.4 GHz Wi-Fi only, and everything shares that one link.
* **No serial console:** there is no USB serial port next to HID, NCM and MSC (endpoint budget). The firmware log is at `http://s2hid.local/log`.
* **Not tested yet:**
  * landscape orientation;
  * scroll capture upwards (`top`);
  * a fresh-PC install from this README alone.

---

## Next: ESP32-P4 + ESP32-C6

![Roadmap: from ESP32-S2 to ESP32-P4 + ESP32-C6](docs/img/roadmap-p4-c6.svg)

The plan is to move the board side from a single ESP32-S2 to an **ESP32-P4 paired with an ESP32-C6**:

* **ESP32-P4: the USB device.** It has a **USB 2.0 high-speed** port (480 Mbit/s instead of the S2's 12 Mbit/s full speed). It runs the same pipes: HID, NCM, mass storage, and a serial log port if the endpoint budget allows.
* **ESP32-C6: the P4's Wi-Fi radio.** It provides **Wi-Fi 6**, connected to the P4 through Espressif's ESP-Hosted.
* **The PC side stays as it is:** same ports, same protocol, same program. Only the firmware moves.
* **The goal:** a much faster USB drive and more headroom for mirroring, while the phone still sees a keyboard, mouse, Ethernet adapter and drive on one cable.

---

## Repository layout

```
esp32s2_hid/                 PlatformIO firmware for the ESP32-S2
  lib/OtaService/            Wi-Fi, AP, HTTP admin page, OTA + rollback, /info
  lib/HidPipe/               HID reports over TCP 5555
  lib/NetPipe/               CDC-NCM <-> UDP 5556 bridge
  lib/StoragePipe/           mass storage <-> TCP 5557
  lib/Log/                   RAM log served at /log
  tools/                     Python clients: s2hid.py (HID), tap_bridge.py, net_loop_test.py, ...
pc_app/iPhoneLive/           C# WinForms program (.NET 9)
  PhoneController.cs         ties HID, bridge, uxplay, drive and log together
  MirrorView.cs              capture + input on the mirrored screen
  UxPlayHost.cs              uxplay in a ConPTY + job object
  TapBridge.cs               TAP adapter <-> UDP
  UsbDrive.cs                block server, extraction to the session folder
  ExFatImage.cs, FatImage.cs exFAT formatter/reader (FAT32 images still read)
  ApiServer.cs               local HTTP API
  ScrollMatch.cs             page overlap check for scroll capture
pc_app/setup/install_tap.ps1 TAP-Windows6 install and adapter configuration
docs/img/                    pictures in this README
```

---

## Third-party software

This repository contains only iPhoneLive's own source code and pictures. No third-party source, binary or driver is included or redistributed. The components below are downloaded separately, each under its own license (checked December 2026).

**PC side.** iPhoneLive runs these as separate programs or drivers; it does not link their code:

| Component | Used for | License |
|---|---|---|
| [uxplay-windows](https://github.com/leapbtw/uxplay-windows), a Windows build of [UxPlay](https://github.com/FDH2/UxPlay) | AirPlay receiver, started as a separate process | GPL-3.0. Its package also contains mDNSResponder (BSD-3-Clause / Apache-2.0) and GStreamer (LGPL); see its `LICENSE.rtf`. |
| [TAP-Windows6](https://github.com/OpenVPN/tap-windows6) | virtual Ethernet adapter, used through its device interface | GPL-2.0 (`tap-windows.h` is also available under MIT) |
| [.NET / ASP.NET Core](https://github.com/dotnet/aspnetcore) | runtime and the local API server | MIT |

**Firmware.** Built with PlatformIO, which fetches these frameworks at build time; they are not part of this repository:

| Component | License |
|---|---|
| [ESP-IDF](https://github.com/espressif/esp-idf) | Apache-2.0 |
| [Arduino core for ESP32](https://github.com/espressif/arduino-esp32) | LGPL-2.1 |
| [TinyUSB](https://github.com/hathach/tinyusb) | MIT |

A firmware binary built from this repository contains those three. Anyone who distributes such a binary must ship their license notices with it. For the LGPL-2.1 part, they must also make the firmware's own sources available, so it can be rebuilt against a changed library; this repository already does that.

---

## License

Copyright (C) 2026 Umut Can ÖZCAN

iPhoneLive (the firmware, the PC program, the tools and the documentation in this repository) is free software. You can redistribute it and/or modify it under the terms of the **GNU General Public License, version 3**, as published by the Free Software Foundation. The full text is in [LICENSE](LICENSE).

It is distributed in the hope that it will be useful, but **without any warranty**, without even the implied warranty of merchantability or fitness for a particular purpose. See the license for details.
