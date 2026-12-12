// Stage 1: Wi-Fi + OTA base only. HID is added in the next stage.
#include <Arduino.h>
#include "OtaService.h"
#include "config.h"

void setup() {
  Serial.begin(115200);  // USB CDC (ARDUINO_USB_CDC_ON_BOOT=1)
  OtaService::begin(FW_VERSION);  // always first: recovery path
}

void loop() {
  OtaService::loop();
  static uint32_t last = 0;
  if (millis() - last > 10000) {
    last = millis();
    Serial.printf("[S2HID] version %s, uptime %lus\n", FW_VERSION, millis() / 1000);
  }
  delay(2);
}
