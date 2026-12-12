#pragma once
// Wi-Fi + OTA service. In every later firmware (HID included) the FIRST line of
// setup() must be OtaService::begin() and loop() must call OtaService::loop(),
// so the board can still be reflashed over Wi-Fi even if the HID code crashes.
#include <Arduino.h>
#include <WebServer.h>

namespace OtaService {
using InfoHook = String (*)();  // returns a JSON fragment: "\"key\":value,..."

void begin(const char *fwVersion);
void loop();
bool busy();            // true while an OTA write is in progress (HID work should wait)
WebServer &web();       // later firmware can register its own endpoints
String apSsid();
bool addInfo(InfoHook hook);  // extra fields for /info (up to 4 hooks)
bool authorized();      // inside a web handler: checks auth, sends 401 if missing
}
