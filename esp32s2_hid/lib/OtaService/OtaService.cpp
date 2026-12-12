#include "OtaService.h"
#include "config.h"

#include <ArduinoOTA.h>
#include <ESPmDNS.h>
#include <Preferences.h>
#include <Update.h>
#include <WiFi.h>
#include <esp_mac.h>
#include <esp_ota_ops.h>

namespace {
WebServer server(80);
const char *gVersion = "?";
String gSsid;
bool gStaEnabled = false;
bool gLedOn = false;
uint32_t gLedToggleAt = 0;

void setLed(bool on) {
  gLedOn = on;
  digitalWrite(STATUS_LED_PIN, (on == (STATUS_LED_ACTIVE_HIGH != 0)) ? HIGH : LOW);
}

// Blink while the station link is down, off once connected (or when STA is disabled).
void updateLed() {
  if (!gStaEnabled || WiFi.status() == WL_CONNECTED) {
    if (gLedOn) setLed(false);
    return;
  }
  if ((int32_t)(millis() - gLedToggleAt) >= 0) {
    setLed(!gLedOn);
    gLedToggleAt = millis() + STATUS_LED_BLINK_MS;
  }
}
volatile bool gBusy = false;
bool gRebootPending = false;
uint32_t gRebootAt = 0;
String gUpdateError;

String runningPartition() {
  const esp_partition_t *p = esp_ota_get_running_partition();
  return p ? String(p->label) : String("?");
}

bool checkAuth() {
  if (server.authenticate(OTA_USER, OTA_PASSWORD)) return true;
  server.requestAuthentication(BASIC_AUTH, "S2HID", "unauthorized");
  return false;
}

String infoJson() {
  String s = "{";
  s += "\"version\":\"" + String(gVersion) + "\"";
  s += ",\"build\":\"" __DATE__ " " __TIME__ "\"";
  s += ",\"partition\":\"" + runningPartition() + "\"";
  s += ",\"uptime_s\":" + String(millis() / 1000);
  s += ",\"heap\":" + String(ESP.getFreeHeap());
  s += ",\"psram\":" + String(ESP.getFreePsram());
  s += ",\"ap_ssid\":\"" + gSsid + "\"";
  s += ",\"ap_ip\":\"" + WiFi.softAPIP().toString() + "\"";
  s += ",\"ap_clients\":" + String(WiFi.softAPgetStationNum());
  s += ",\"sta_ip\":\"" + (WiFi.status() == WL_CONNECTED ? WiFi.localIP().toString() : String("")) + "\"";
  s += ",\"mac\":\"" + WiFi.macAddress() + "\"";
  s += "}";
  return s;
}

const char PAGE[] PROGMEM = R"HTML(<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>S2HID</title>
<style>body{font-family:sans-serif;margin:1em;max-width:36em}pre{background:#eee;padding:.5em;white-space:pre-wrap}
fieldset{margin:1em 0}</style></head><body><h2>ESP32-S2 HID &middot; OTA</h2>
<pre id="i">...</pre>
<fieldset><legend>Upload firmware (.bin)</legend>
<form method="POST" action="/update" enctype="multipart/form-data">
<input type="file" name="firmware" accept=".bin"> <input type="submit" value="Upload"></form></fieldset>
<fieldset><legend>Optional: also join an existing Wi-Fi network</legend>
<form method="POST" action="/wifi">SSID <input name="ssid"> Password <input name="pass" type="password">
<input type="submit" value="Save and reboot"></form>
<small>Saving an empty SSID leaves only the board's own access point.</small></fieldset>
<form method="POST" action="/reboot"><input type="submit" value="Reboot"></form>
<script>fetch('/info').then(r=>r.json()).then(j=>{document.getElementById('i').textContent=JSON.stringify(j,null,1)})</script>
</body></html>)HTML";

void scheduleReboot(uint32_t ms) {
  gRebootPending = true;
  gRebootAt = millis() + ms;
}

void setupWeb() {
  const char *hk[] = {"Content-Length"};
  server.collectHeaders(hk, 1);

  server.on("/", HTTP_GET, [] {
    if (!checkAuth()) return;
    server.send_P(200, "text/html; charset=utf-8", PAGE);
  });
  server.on("/version", HTTP_GET, [] { server.send(200, "text/plain", gVersion); });
  server.on("/info", HTTP_GET, [] { server.send(200, "application/json", infoJson()); });

  server.on(
      "/update", HTTP_POST,
      [] {
        if (!checkAuth()) return;
        bool ok = !Update.hasError() && gUpdateError.isEmpty();
        server.sendHeader("Connection", "close");
        server.send(ok ? 200 : 500, "text/plain",
                    ok ? "OK - rebooting\n" : ("ERROR: " + gUpdateError + "\n"));
        gBusy = false;
        if (ok) scheduleReboot(800);
      },
      [] {
        HTTPUpload &up = server.upload();
        if (up.status == UPLOAD_FILE_START) {
          gUpdateError = "";
          if (!server.authenticate(OTA_USER, OTA_PASSWORD)) {
            gUpdateError = "unauthorized";
            return;
          }
          gBusy = true;
          Serial.printf("[OTA] HTTP upload started: %s\n", up.filename.c_str());
          if (!Update.begin(UPDATE_SIZE_UNKNOWN, U_FLASH)) gUpdateError = Update.errorString();
        } else if (up.status == UPLOAD_FILE_WRITE) {
          if (gUpdateError.isEmpty() && Update.write(up.buf, up.currentSize) != up.currentSize)
            gUpdateError = Update.errorString();
        } else if (up.status == UPLOAD_FILE_END) {
          if (gUpdateError.isEmpty()) {
            if (Update.end(true))
              Serial.printf("[OTA] HTTP upload done: %u bytes\n", up.totalSize);
            else
              gUpdateError = Update.errorString();
          }
        } else if (up.status == UPLOAD_FILE_ABORTED) {
          Update.abort();
          gUpdateError = "transfer aborted";
          gBusy = false;
        }
      });

  server.on("/wifi", HTTP_POST, [] {
    if (!checkAuth()) return;
    Preferences p;
    p.begin("net", false);
    p.putString("ssid", server.arg("ssid"));
    p.putString("pass", server.arg("pass"));
    p.end();
    server.send(200, "text/plain", "Saved - rebooting\n");
    scheduleReboot(800);
  });

  server.on("/reboot", HTTP_POST, [] {
    if (!checkAuth()) return;
    server.send(200, "text/plain", "Rebooting\n");
    scheduleReboot(500);
  });

  server.onNotFound([] { server.send(404, "text/plain", "not found\n"); });
  server.begin();
}

void setupArduinoOta() {
  ArduinoOTA.setHostname(HOSTNAME);
  ArduinoOTA.setPassword(OTA_PASSWORD);
  ArduinoOTA.setMdnsEnabled(false);  // mDNS is started below by us
  ArduinoOTA.onStart([] {
    gBusy = true;
    Serial.println("[OTA] espota started");
  });
  ArduinoOTA.onEnd([] { Serial.println("[OTA] espota done"); });
  ArduinoOTA.onError([](ota_error_t e) {
    gBusy = false;
    Serial.printf("[OTA] espota error %u\n", e);
  });
  ArduinoOTA.begin();
}
}  // namespace

namespace OtaService {

void begin(const char *fwVersion) {
  gVersion = fwVersion;

  pinMode(STATUS_LED_PIN, OUTPUT);
  setLed(false);

  // Read the factory MAC directly: WiFi.macAddress() returns zeros before Wi-Fi starts.
  uint8_t mac[6] = {0};
  esp_read_mac(mac, ESP_MAC_WIFI_STA);
  char suf[8];
  snprintf(suf, sizeof(suf), "%02X%02X", mac[4], mac[5]);
  gSsid = String(AP_SSID_PREFIX) + suf;

  Preferences p;
  p.begin("net", true);
  String staSsid = p.getString("ssid", STA_SSID_DEFAULT);
  String staPass = p.getString("pass", STA_PASS_DEFAULT);
  p.end();

  WiFi.persistent(false);
  WiFi.setHostname(HOSTNAME);
  WiFi.mode(staSsid.isEmpty() ? WIFI_AP : WIFI_AP_STA);
  WiFi.softAP(gSsid.c_str(), AP_PASSWORD, AP_CHANNEL, 0, 4);
  gStaEnabled = !staSsid.isEmpty();
  if (gStaEnabled) {
    WiFi.setAutoReconnect(true);
    WiFi.begin(staSsid.c_str(), staPass.c_str());  // non-blocking
  }

  if (MDNS.begin(HOSTNAME)) {
    MDNS.addService("http", "tcp", 80);
    MDNS.enableArduino(3232, true);
  }
  setupArduinoOta();
  setupWeb();

  Serial.printf("[OTA] AP %s  IP %s  version %s  partition %s\n", gSsid.c_str(),
                WiFi.softAPIP().toString().c_str(), gVersion, runningPartition().c_str());
}

void loop() {
  ArduinoOTA.handle();
  server.handleClient();
  updateLed();
  if (gRebootPending && (int32_t)(millis() - gRebootAt) >= 0) {
    delay(100);
    ESP.restart();
  }
}

bool busy() { return gBusy; }
WebServer &web() { return server; }
String apSsid() { return gSsid; }

}  // namespace OtaService
