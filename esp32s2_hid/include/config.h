#pragma once
#include <sdkconfig.h>  // CONFIG_IDF_TARGET_* for the board-specific settings below

// Passwords and Wi-Fi credentials live in secrets.h, which is not tracked by git.
// First-time setup: copy include/secrets.example.h to include/secrets.h and fill it in.
#if __has_include("secrets.h")
#include "secrets.h"
#else
#error "include/secrets.h missing: copy include/secrets.example.h to secrets.h and fill it in"
#endif

// Firmware version; can be overridden with a build flag for OTA tests
// (PLATFORMIO_BUILD_FLAGS=-DFW_VERSION=\"1.0.1\")
#ifndef FW_VERSION
#if defined(CONFIG_IDF_TARGET_ESP32P4)
#define FW_VERSION     "1.4.7-p4"
#else
#define FW_VERSION     "1.3.4"
#endif
#endif

// USB identity and power. bMaxPower is what the host (e.g. an iPhone) budgets for
// the accessory; keep it low so phones do not refuse the device.
#define USB_MANUFACTURER_NAME "S2HID"
#define USB_PRODUCT_NAME      "S2HID"
#define USB_POWER_MA          100
// USB CDC log port. Must be 0 for the USB Ethernet stage (the ESP32-S2 has too few
// IN endpoints for CDC + HID + NCM); logs stay available at /log over Wi-Fi.
// ESP32-P4 (Waveshare ESP32-P4-WIFI6): the USB HS OTG port goes to the phone, logs go to
// the CH343 UART (Type-C, COM port) as well as /log.
#define USB_CDC_ENABLED       0

#define HID_TCP_PORT          5555

// USB Ethernet (CDC-NCM) bridged over a UDP tunnel to the PC (lib/NetPipe)
#define NET_ENABLED           1
#define NET_UDP_PORT          5556

// USB mass storage backed by a disk image on the PC (lib/StoragePipe). Needs CDC off:
// HID (1) + NCM (2) + MSC (1) IN endpoints is the S2's limit without CDC.
#define MSC_ENABLED           1
#define MSC_TCP_PORT          5557

// Wi-Fi throughput test without USB (lib/SpeedTest, tools/speed_test.py), password = OTA_PASSWORD
#define SPEEDTEST_ENABLED     1
#define SPEEDTEST_TCP_PORT    5558

// Status LED: blinks while joining the Wi-Fi network, off once connected
// (also off when no network is configured). LOLIN S2 Mini: GPIO15, active high.
// The Waveshare ESP32-P4-WIFI6 has only a power LED: -1 = no status LED.
#if CONFIG_IDF_TARGET_ESP32P4
#define STATUS_LED_PIN        -1
#else
#define STATUS_LED_PIN        15
#endif
#define STATUS_LED_ACTIVE_HIGH 1
#define STATUS_LED_BLINK_MS   250

// The board's own Wi-Fi access point (always on, no internet needed).
// P4 boards get their own names so an S2 and a P4 can be on the same network.
#if CONFIG_IDF_TARGET_ESP32P4
#define AP_SSID_PREFIX "P4HID-"       // last 4 hex digits of the MAC are appended
#define HOSTNAME       "p4hid"        // mDNS: p4hid.local
#else
#define AP_SSID_PREFIX "S2HID-"
#define HOSTNAME       "s2hid"        // mDNS: s2hid.local
#endif
#define AP_CHANNEL     6

#define OTA_USER       "admin"        // HTTP Basic auth user name
