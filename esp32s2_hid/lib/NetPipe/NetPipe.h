#pragma once
// USB Ethernet (CDC-NCM) bridged over Wi-Fi: every Ethernet frame the USB host sends
// is forwarded in a UDP datagram to one authenticated PC peer, and frames from that
// peer are sent to the USB host. The board is a wire; it has no IP address on the
// USB link.
//
// Tunnel (UDP port NET_UDP_PORT), one datagram each:
//   PC -> board  'H' <password>   hello: makes the sender the peer, board answers 'A'
//                'K'              keepalive (peer is dropped after 30 s of silence)
//                'F' <frame>      Ethernet frame to send to the USB host
//   board -> PC  'A'              hello accepted
//                'F' <frame>      Ethernet frame received from the USB host
#include <Arduino.h>

namespace NetPipe {
void begin();   // call before USB.begin(): registers the NCM interface
void loop();
}
