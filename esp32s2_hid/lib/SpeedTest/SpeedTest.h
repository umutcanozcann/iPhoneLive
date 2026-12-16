#pragma once

// Wi-Fi throughput test between the PC and the board, without USB (tools/speed_test.py).
// TCP port SPEEDTEST_TCP_PORT; the first line must be "AUTH <OTA_PASSWORD>", then one command:
//   RX <bytes>             board reads and discards <bytes>, replies "OK <bytes> <ms>"
//   TX <bytes>             board sends <bytes>, then closes
//   UDP <bytes> <port>     board sends <bytes> as 1472-byte datagrams to <port> on the PC
//                          (the NCM tunnel's path), replies "OK <sent> <failed> <ms>"
namespace SpeedTest {
void begin();
}
