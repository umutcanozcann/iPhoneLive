#pragma once
// Copy this file to secrets.h and fill it in. secrets.h is not tracked by git.

#define AP_PASSWORD      "at-least-8-chars"  // board's own AP (WPA2)
#define OTA_PASSWORD     "ota-password"      // password for HTTP /update and espota

// Default network to join (2.4 GHz only). Leave empty to run the board's own AP only.
#define STA_SSID_DEFAULT ""
#define STA_PASS_DEFAULT ""
