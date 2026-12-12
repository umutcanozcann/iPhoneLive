#pragma once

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
#define FW_VERSION "1.0.2"
#endif

// Status LED: blinks while joining the Wi-Fi network, off once connected
// (also off when no network is configured). LOLIN S2 Mini: GPIO15, active high.
#define STATUS_LED_PIN        15
#define STATUS_LED_ACTIVE_HIGH 1
#define STATUS_LED_BLINK_MS   250

// The board's own Wi-Fi access point (always on, no internet needed)
#define AP_SSID_PREFIX "S2HID-"       // last 4 hex digits of the MAC are appended
#define AP_CHANNEL     6

#define OTA_USER       "admin"        // HTTP Basic auth user name
#define HOSTNAME       "s2hid"        // mDNS: s2hid.local
