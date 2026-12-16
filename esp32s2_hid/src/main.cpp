// Wi-Fi OTA base + USB HID pipe (keyboard, relative/absolute mouse, consumer
// control) + USB Ethernet (CDC-NCM) bridged over Wi-Fi + USB mass storage backed by a
// disk image on the PC, all driven from the PC.
#include <Arduino.h>
#include <USB.h>
#include <WiFi.h>

#include "HidPipe.h"
#include "Log.h"
#include "NetPipe.h"
#include "StoragePipe.h"
#include "OtaService.h"
#include "SpeedTest.h"
#include "config.h"

#if USB_CDC_ENABLED
static USBCDC *gCdc = nullptr;
#endif

void setup() {
#if CONFIG_IDF_TARGET_ESP32P4
  // UART0 goes to the board's CH343 (Type-C): a log port that does not use the USB OTG port.
  Serial.begin(115200);
  Log::attach(&Serial);
#endif
  OtaService::begin(FW_VERSION);  // always first: recovery path

  // USB is started here (ARDUINO_USB_CDC_ON_BOOT=0) so name and power can be set first.
  USB.manufacturerName(USB_MANUFACTURER_NAME);
  USB.productName(USB_PRODUCT_NAME);
  USB.usbPower(USB_POWER_MA);
#if USB_CDC_ENABLED
  gCdc = new USBCDC(0);  // log port; also accepts the 1200-baud touch for USB re-flash
  gCdc->setTxTimeoutMs(0);
  gCdc->begin(115200);
  Log::attach(gCdc);
#endif
  HidPipe::begin();
#if NET_ENABLED
  NetPipe::begin();
#endif
#if MSC_ENABLED
  StoragePipe::begin();
#endif
  USB.begin();
#if SPEEDTEST_ENABLED
  SpeedTest::begin();
#endif
  Log::printf("[S2HID] version %s, USB %s (%u mA), CDC %s, NCM %s, MSC %s", FW_VERSION, USB_PRODUCT_NAME,
              (unsigned)USB_POWER_MA, USB_CDC_ENABLED ? "on" : "off", NET_ENABLED ? "on" : "off", MSC_ENABLED ? "on" : "off");
}

void loop() {
  OtaService::loop();
  HidPipe::loop();
#if NET_ENABLED
  NetPipe::loop();
#endif
#if MSC_ENABLED
  StoragePipe::loop();
#endif
  static uint32_t last = 0;
  // Every 5 min (the RAM log is only 4 KB: keep room for events); RSSI shows a fading link.
  if (millis() - last > 300000) {
    last = millis();
    Log::printf("[S2HID] version %s, uptime %lus, rssi %d", FW_VERSION, millis() / 1000,
                WiFi.status() == WL_CONNECTED ? WiFi.RSSI() : 0);
  }
  delay(1);
}
