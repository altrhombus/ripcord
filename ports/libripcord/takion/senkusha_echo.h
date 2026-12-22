/*
 * libripcord - the senkusha RTT echo packet.
 *
 * The console returns each ping byte-identically. Bytes 22-26 hold a send timestamp from a monotonic
 * counter; only the sender ever reads it, so any monotonic value will do. RTT is measured with our own
 * clock across the send/receive pair, not from the echoed timestamp.
 */
#ifndef SENKUSHA_ECHO_H
#define SENKUSHA_ECHO_H

#include <stddef.h>
#include <stdint.h>

/* 548 payload, 556 as a UDP datagram, 576 as an IP datagram: RFC 791's minimum reassembly buffer. */
#define SENKUSHA_ECHO_PAYLOAD 548u

/* IPv4 header 20 + UDP header 8. An mtuReq denotes the whole IP datagram, not the payload. */
#define SENKUSHA_IP_UDP_OVERHEAD 28u

/* Pings the vendor sends before turning echo back off. */
#define SENKUSHA_PING_COUNT 10u

/*
 * Builds one ping into `buf`. Returns the length written, or 0 if the buffer is too small.
 *
 * `padding` fills the tail from offset 27: zero for the RTT ping, 0x47 for the MTU test.
 */
size_t senkusha_echo_build(uint8_t sequence, uint64_t microseconds, size_t payload_length,
                           uint8_t padding, uint8_t *buf, size_t buf_size);

/*
 * Whether this datagram is an echo of one of our pings, matched on the marker bytes. Returns nonzero
 * and writes the sequence if so.
 */
int senkusha_echo_is_echo(const uint8_t *datagram, size_t length, uint8_t *out_sequence);

#endif /* SENKUSHA_ECHO_H */
