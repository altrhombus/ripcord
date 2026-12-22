/*
 * libripcord - Takion transport: the reliable channel.
 *
 * Drives the SCTP 4-way handshake (takion_handshake.h) to ESTABLISHED, then sends and receives DATA
 * chunks with in-order accept, fixed-interval retransmit and cumulative SACK
 * (docs/protocol/ps5-remoteplay-v1-spec.md sec8.2). No RTT estimation. GMAC sealing and verification
 * are the caller's, through takion_seal_fn / takion_verify_fn below.
 *
 * This module does I/O: it reads and writes a caller-owned UDP socket with sendto/recvfrom and takes its
 * clock and sleep from platform/rc_platform.h (rc_tick, rc_time_ms, rc_sleep_ms).
 */
#ifndef TAKION_RELIABLE_CHANNEL_H
#define TAKION_RELIABLE_CHANNEL_H

#include "takion_reassembler.h"

#include <stddef.h>
#include <stdint.h>
#include <sys/socket.h>
#include <netinet/in.h>

#define TAKION_MAX_UNACKED 32
#define TAKION_MAX_PACKET 1500
#define TAKION_RETRANSMIT_INTERVAL_MS 300u
#define TAKION_MAX_PAYLOAD_PER_CHUNK 1000 /* larger sends are fragmented */

typedef struct {
    int in_use;
    uint32_t tsn;
    uint8_t packet[TAKION_MAX_PACKET];
    size_t length;
    uint64_t last_sent_ms;
} takion_unacked_chunk;

/*
 * Seals one outgoing packet in place: writes its keystream offset and GMAC tag. The callback owns the
 * keystream-offset counter. See takion_control_sealer.h.
 */
typedef void (*takion_seal_fn)(void *ctx, uint8_t *packet, size_t length);

/* Checks one incoming packet's authentication tag. Returns 1 if it is good. */
typedef int (*takion_verify_fn)(void *ctx, const uint8_t *packet, size_t length);

/*
 * About 49.6 KB. Never declare one as a local: put it at file scope, make it `static`, or put it on
 * the heap. A 3DS main thread has a 32 KB stack.
 */
typedef struct {
    int sock;                      /* caller-owned, non-blocking, not connect()ed (we use sendto/recvfrom) */
    struct sockaddr_in peer;
    uint32_t local_tag;
    uint32_t peer_tag;
    uint32_t next_send_tsn;
    uint32_t expected_recv_tsn;
    uint32_t last_acked_tsn;       /* the cumulative_tsn_ack we most recently sent */
    int have_received_any;         /* expected_recv_tsn/last_acked_tsn are meaningless until this is set */
    int established;
    takion_seal_fn seal;           /* NULL until the stream keys exist - see enable_sealing below */
    void *seal_ctx;

    takion_verify_fn verify;       /* NULL until the stream keys exist - see enable_verification */
    void *verify_ctx;
    int verify_enforces;           /* 0 = count only, 1 = drop packets that fail */
    unsigned long verify_dropped;

    /*
     * Peer filtering; see takion_channel_connect_filtered. 0 reads datagrams from any source.
     * `stray_dropped` counts datagrams from anyone but the peer that were dropped.
     */
    int filter_peer;
    unsigned long stray_dropped;
    takion_reassembler reassembler;
    takion_unacked_chunk unacked[TAKION_MAX_UNACKED];
} takion_reliable_channel;

/*
 * Drives the SCTP handshake to ESTABLISHED over `sock` (already bound/non-blocking) against `peer`,
 * retrying INIT and COOKIE_ECHO up to `max_attempts` times with `per_attempt_timeout_ms` between
 * attempts. Returns 1 on success (ch is ready for takion_channel_send/poll), 0 on failure/timeout.
 *
 * Blocks for up to max_attempts x per_attempt_timeout_ms. In a real connect flow the TCP control
 * channel must keep answering HEARTBEAT_REQ meanwhile or the console resets the session; use
 * takion_channel_connect_ticked() there.
 */
int takion_channel_connect(takion_reliable_channel *ch, int sock, struct sockaddr_in peer,
                           unsigned max_attempts, unsigned per_attempt_timeout_ms);

/* Called on every poll iteration while the handshake waits, so a single-threaded caller can service
 * something else, in practice the control channel's heartbeats. Must not block. */
typedef void (*takion_tick_fn)(void *ctx);

/* As takion_channel_connect, but invokes `tick` (may be NULL) roughly every 20 ms while waiting. */
int takion_channel_connect_ticked(takion_reliable_channel *ch, int sock, struct sockaddr_in peer,
                                  unsigned max_attempts, unsigned per_attempt_timeout_ms,
                                  takion_tick_fn tick, void *tick_ctx);

/*
 * As takion_channel_connect_ticked, but `abort` (may be NULL) is asked after every tick and a non-zero
 * answer gives up at once, returning 0.
 */
typedef int (*takion_abort_fn)(void *ctx);

int takion_channel_connect_abortable(takion_reliable_channel *ch, int sock, struct sockaddr_in peer,
                                     unsigned max_attempts, unsigned per_attempt_timeout_ms,
                                     takion_tick_fn tick, void *tick_ctx,
                                     takion_abort_fn abort_fn, void *abort_ctx);

/*
 * As takion_channel_connect_abortable, and from here on this channel reads only datagrams whose source
 * is `peer` (address and port); anything else is taken off the socket and dropped, counted in
 * `stray_dropped`.
 *
 * For a socket other senders can reach, such as the rendezvous route's media socket. A fresh LAN socket
 * does not need it.
 */
int takion_channel_connect_filtered(takion_reliable_channel *ch, int sock, struct sockaddr_in peer,
                                    unsigned max_attempts, unsigned per_attempt_timeout_ms,
                                    takion_tick_fn tick, void *tick_ctx,
                                    takion_abort_fn abort_fn, void *abort_ctx);

/*
 * Switches on GMAC sealing for everything sent from now on, SACKs included. Call immediately after the
 * stream keys are derived and before sending anything else.
 *
 * A retransmitted DATA chunk is resent verbatim, with the tag and keystream offset it was sealed with.
 */
void takion_channel_enable_sealing(takion_reliable_channel *ch, takion_seal_fn seal, void *seal_ctx);

/*
 * Switches on authentication of incoming packets. Call alongside enable_sealing.
 *
 * `enforce`: 0 counts failures and delivers the packet anyway; 1 drops it. Start at 0 on a new
 * platform, and move to 1 once the count shows the check passing.
 */
void takion_channel_enable_verification(takion_reliable_channel *ch, takion_verify_fn verify,
                                        void *verify_ctx, int enforce);

/*
 * Sends `payload` reliably on `channel`, fragmenting at TAKION_MAX_PAYLOAD_PER_CHUNK if needed. Returns
 * 1 on success, 0 if too many chunks are already unacked (TAKION_MAX_UNACKED) or a send failed.
 */
int takion_channel_send(takion_reliable_channel *ch, unsigned channel,
                        const uint8_t *payload, size_t payload_length);

/*
 * Waits for a reliable control message of `want_type` to arrive on `ch`, calling `tick` (may be NULL)
 * while it waits.
 *
 * Returns 1 if the message arrived, 0 on timeout or channel error. Messages of other types are consumed
 * and discarded.
 *
 * `out_message`/`out_length` (both may be NULL) hand back the matched message. The pointer aims into the
 * channel's own buffer and is valid until the next poll.
 */
int takion_channel_await_control(takion_reliable_channel *ch, uint32_t want_type, unsigned timeout_ms,
                                 takion_tick_fn tick, void *tick_ctx,
                                 const uint8_t **out_message, size_t *out_length);

/*
 * Services the channel: retransmits anything unacked past TAKION_RETRANSMIT_INTERVAL_MS, and processes
 * one pending incoming packet if there is one. Returns 1 and fills *out_channel, *out_message and
 * *out_length if a complete reliable message was just reassembled (valid until the next call), 0 if
 * nothing completed this call, -1 on a socket error. Call it in a loop.
 *
 * Takes a datagram off the socket only when the low nibble of its first byte is
 * TAKION_BASE_TYPE_CONTROL; any other is left queued for the socket's other reader.
 */
int takion_channel_poll(takion_reliable_channel *ch, unsigned *out_channel,
                        const uint8_t **out_message, size_t *out_length);

#endif /* TAKION_RELIABLE_CHANNEL_H */
