/*
 * A UDP socket opened the way every port needs it opened: non-blocking, through
 * rc_socket_set_nonblocking (rc_tcp.h). Ports use this instead of opening their own.
 */
#ifndef RC_UDP_H
#define RC_UDP_H

#include <netinet/in.h>
#include <stdint.h>

/*
 * Opens a non-blocking UDP socket and fills `out_peer` with the address of `host`:`port`. Returns the
 * socket, or -1 if it could not be created or could not be made non-blocking.
 *
 * `rcvbuf_bytes` asks for a receive buffer; 0 leaves the platform default. A keyframe arrives as a burst
 * of back-to-back datagrams, and a buffer smaller than the burst drops its tail.
 *
 * The host must be a dotted quad; no name resolution happens here.
 */
int rc_udp_open(const char *host, unsigned port, struct sockaddr_in *out_peer, int rcvbuf_bytes);

/*
 * The receive buffer size the platform reports, or 0 if it will not say. SO_RCVBUF is a hint: a platform
 * may round it, cap it, double it or ignore it, so check what was granted.
 */
int rc_udp_rcvbuf_actual(int sock);

/*
 * A non-blocking UDP socket bound to a local port, for a socket whose port must be known before anything
 * is sent on it: the rendezvous route advertises that port in a signaling OFFER and asks STUN what the NAT
 * maps it to (rc_stun_gather needs a bound socket), and only then talks to the console from it.
 *
 * `bind_address` is 4 bytes in network order, or NULL for INADDR_ANY. `port` 0 lets the platform choose.
 * The port actually bound is read back into *out_port (host order; may be NULL). `rcvbuf_bytes` as for
 * rc_udp_open. Returns the socket or -1. The socket is not connect()ed: use sendto/recvfrom.
 */
int rc_udp_open_bound(const uint8_t bind_address[4], unsigned short port, int rcvbuf_bytes,
                      unsigned short *out_port);

#endif /* RC_UDP_H */
