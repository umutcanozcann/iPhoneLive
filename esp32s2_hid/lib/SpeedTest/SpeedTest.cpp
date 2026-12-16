#include "SpeedTest.h"

#include <Arduino.h>
#include <errno.h>
#include <lwip/sockets.h>

#include "Log.h"
#include "config.h"

namespace {

bool readLine(int fd, char *out, size_t cap) {
  size_t n = 0;
  while (n + 1 < cap) {
    char c;
    int r = recv(fd, &c, 1, 0);
    if (r <= 0) return false;
    if (c == '\n') break;
    if (c != '\r') out[n++] = c;
  }
  out[n] = 0;
  return true;
}

void reply(int fd, const char *s) { send(fd, s, strlen(s), 0); }

void serve(int fd, const sockaddr_in &peer) {
  static uint8_t buf[4096];
  char line[96];
  timeval tv = {10, 0};
  setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
  setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));
  if (!readLine(fd, line, sizeof(line)) || strncmp(line, "AUTH ", 5) != 0 || strcmp(line + 5, OTA_PASSWORD) != 0) {
    reply(fd, "ERR auth\n");
    return;
  }
  reply(fd, "OK\n");
  if (!readLine(fd, line, sizeof(line))) return;
  unsigned long bytes = 0, port = 0;
  char out[96];
  if (sscanf(line, "RX %lu", &bytes) == 1) {
    uint32_t t0 = millis();
    unsigned long got = 0;
    while (got < bytes) {
      int r = recv(fd, buf, sizeof(buf), 0);
      if (r <= 0) break;
      got += r;
    }
    snprintf(out, sizeof(out), "OK %lu %lu\n", got, (unsigned long)(millis() - t0));
    reply(fd, out);
    Log::printf("[SPEED] RX %lu bytes in %lu ms", got, (unsigned long)(millis() - t0));
  } else if (sscanf(line, "TX %lu", &bytes) == 1) {
    memset(buf, 0x5A, sizeof(buf));
    uint32_t t0 = millis();
    unsigned long sent = 0;
    while (sent < bytes) {
      size_t chunk = bytes - sent < sizeof(buf) ? bytes - sent : sizeof(buf);
      int r = send(fd, buf, chunk, 0);
      if (r <= 0) break;
      sent += r;
    }
    Log::printf("[SPEED] TX %lu bytes in %lu ms", sent, (unsigned long)(millis() - t0));
  } else if (sscanf(line, "UDP %lu %lu", &bytes, &port) == 2 && port > 0 && port < 65536) {
    int u = socket(AF_INET, SOCK_DGRAM, 0);
    sockaddr_in to = peer;
    to.sin_port = htons((uint16_t)port);
    memset(buf, 0xA5, sizeof(buf));
    uint32_t t0 = millis();
    unsigned long sent = 0, failed = 0;
    uint32_t seq = 0;
    while (sent < bytes) {
      memcpy(buf, &seq, 4);  // sequence number: the PC counts losses
      if (sendto(u, buf, 1472, 0, (sockaddr *)&to, sizeof(to)) == 1472) {
        sent += 1472;
        seq++;
      } else {
        failed++;  // lwIP/Wi-Fi buffers full: back off briefly
        vTaskDelay(1);
        if (failed > 200000) break;
      }
    }
    unsigned long ms = millis() - t0;
    close(u);
    snprintf(out, sizeof(out), "OK %lu %lu %lu\n", (unsigned long)seq, failed, ms);
    reply(fd, out);
    Log::printf("[SPEED] UDP %lu datagrams (%lu send failures) in %lu ms", (unsigned long)seq, failed, ms);
  } else {
    reply(fd, "ERR command\n");
  }
}

void task(void *) {
  int ls = socket(AF_INET, SOCK_STREAM, 0);
  int one = 1;
  setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
  sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(SPEEDTEST_TCP_PORT);
  a.sin_addr.s_addr = htonl(INADDR_ANY);
  if (bind(ls, (sockaddr *)&a, sizeof(a)) != 0 || listen(ls, 1) != 0) {
    Log::printf("[SPEED] cannot listen on %u (errno %d)", SPEEDTEST_TCP_PORT, errno);
    vTaskDelete(nullptr);
  }
  for (;;) {
    sockaddr_in peer = {};
    socklen_t len = sizeof(peer);
    int fd = accept(ls, (sockaddr *)&peer, &len);
    if (fd < 0) {
      vTaskDelay(pdMS_TO_TICKS(100));
      continue;
    }
    serve(fd, peer);
    shutdown(fd, SHUT_RDWR);
    close(fd);
  }
}

}  // namespace

namespace SpeedTest {
void begin() {
  xTaskCreate(task, "speedtest", 6144, nullptr, 2, nullptr);
  Log::printf("[SPEED] throughput test on TCP port %u", SPEEDTEST_TCP_PORT);
}
}  // namespace SpeedTest
