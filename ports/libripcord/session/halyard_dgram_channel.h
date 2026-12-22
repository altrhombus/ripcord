/*
 * libripcord - the 9303 association over a real transport: the pump that halyard_dgram.h leaves out.
 *
 * Holds no protocol knowledge: it puts what the association emits on the wire, feeds it what arrives,
 * re-sends on a quiet receive window, and gives up at a stage deadline. Protocol decisions are in
 * halyard_dgram_assoc.c.
 *
 *   - It never owns a socket; the transport is the caller's. The A/V leg's socket must exist before the
 *     candidate exchange and outlive the prelude, because it then carries every Takion datagram.
 *   - No threads. Each call blocks until its stage completes or `stage_timeout_ms` passes, polling a
 *     non-blocking transport. halyard_dgram_channel_poll is the non-blocking step for a main loop; it
 *     keeps the console's periodic prelude probes echoed.
 *   - Errors are statuses, and the log is an optional callback.
 */
#ifndef HALYARD_DGRAM_CHANNEL_H
#define HALYARD_DGRAM_CHANNEL_H

#include "halyard_dgram.h"

#include <netinet/in.h>
#include <stddef.h>
#include <stdint.h>

/*
 * The datagram transport the channel pumps.
 *
 *   send     one datagram to the peer; 1 on success, 0 on failure.
 *   receive  must not block. > 0: a datagram of that many bytes is in `buffer`; 0: nothing waiting right
 *            now; < 0: the transport has failed.
 */
typedef struct {
    int (*send)(void *ctx, const uint8_t *datagram, size_t length);
    long (*receive)(void *ctx, uint8_t *buffer, size_t capacity);
    void *ctx;
} halyard_dgram_transport;

/*
 * A caller's UDP socket, addressed at one console endpoint. The socket must be bound; it is put into
 * non-blocking mode (rc_socket_set_nonblocking) and never closed here.
 *
 * Datagrams from any source are passed up; the association reports a stray one as unhandled. On the A/V
 * socket that includes STUN answers.
 */
typedef struct {
    int sock;
    struct sockaddr_in peer;
} halyard_dgram_udp;

/* Returns 1 with `*out` wired to `udp`, or 0 for a bad argument or a socket that will not go non-blocking. */
int halyard_dgram_udp_transport(halyard_dgram_udp *udp, int sock, const struct sockaddr_in *peer,
                                halyard_dgram_transport *out);

/* Channel options. halyard_dgram_options_default sets the defaults noted below. */
typedef struct {
    uint32_t receive_timeout_ms;        /* one receive window before re-sending: 5000 */
    uint32_t stage_timeout_ms;          /* how long each stage may take: 30000 */
    uint32_t listen_before_opening_ms;  /* 0: we initiate */
    halyard_dgram_addressing hello_addressing; /* PORT_PAIR, the shape every capture carries */
    void (*log)(void *ctx, const char *line);  /* optional progress sink */
    void *log_ctx;

    /*
     * What a single-threaded caller does while a blocking stage waits. `tick` (optional) is called on
     * every empty poll, roughly every 5 ms, so the caller can service something else, such as the
     * control session's heartbeats. `abort` (optional) is asked after each tick; a non-zero answer ends
     * the stage with HALYARD_DGRAM_CHANNEL_ABORTED. A tick must not call into this same channel.
     */
    void (*tick)(void *ctx);
    int (*abort)(void *ctx);
    void *tick_ctx;
} halyard_dgram_options;

void halyard_dgram_options_default(halyard_dgram_options *options);

typedef enum {
    HALYARD_DGRAM_CHANNEL_OK = 0,
    HALYARD_DGRAM_CHANNEL_TIMEOUT,          /* the stage deadline passed; the log says which stage */
    HALYARD_DGRAM_CHANNEL_PEER_CLOSED,      /* the peer closed the connection (receive, exchange) */
    HALYARD_DGRAM_CHANNEL_TRANSPORT_ERROR,  /* a send or receive failed */
    HALYARD_DGRAM_CHANNEL_NO_ENTROPY,       /* rc_random_bytes failed; nothing was sent with a guessable value */
    HALYARD_DGRAM_CHANNEL_NOT_CONNECTED,
    HALYARD_DGRAM_CHANNEL_TOO_LONG,         /* payload over HALYARD_DGRAM_MAX_PAYLOAD */
    HALYARD_DGRAM_CHANNEL_BUFFER_TOO_SMALL, /* the complete response did not fit the caller's buffer */
    HALYARD_DGRAM_CHANNEL_BAD_ARGUMENT,
    HALYARD_DGRAM_CHANNEL_ABORTED           /* options.abort asked to stop */
} halyard_dgram_channel_status;

/* Big enough for any datagram this transport carries; a larger one is truncated by the transport. */
#define HALYARD_DGRAM_RECEIVE_MAX 4096u

typedef struct {
    halyard_dgram_transport transport;
    halyard_dgram_options options;
    halyard_dgram_assoc assoc;
    int send_failed;
    int saw_data;
    int saw_close;
    uint8_t receive_buffer[HALYARD_DGRAM_RECEIVE_MAX];
} halyard_dgram_channel;

/*
 * Initialises the channel. `peer_address` (network order) and `peer_port` (host order) name the
 * console; the prelude's echo reflects them. `options` may be NULL for the defaults.
 *
 * The two ids are the localHashedIds from the two signaling OFFERs, ours and the console's, so the
 * channel cannot be opened before the candidate exchange.
 */
halyard_dgram_channel_status halyard_dgram_channel_init(halyard_dgram_channel *channel,
                                                        const halyard_dgram_transport *transport,
                                                        const uint8_t peer_address[4], uint16_t peer_port,
                                                        const uint8_t local_id[HALYARD_DGRAM_HASHED_ID_LENGTH],
                                                        const uint8_t peer_id[HALYARD_DGRAM_HASHED_ID_LENGTH],
                                                        const halyard_dgram_options *options);

/*
 * Puts our opening Init on the wire and returns without waiting. Call it after our OFFER and before our
 * ACCEPT: the console cannot answer until signaling has told it our candidate, and opens an association
 * of its own once our ACCEPT arrives.
 */
halyard_dgram_channel_status halyard_dgram_channel_begin(halyard_dgram_channel *channel);

/*
 * Completes the prelude in whichever role the peer leaves us, re-sending our Init on every quiet
 * receive window. Idempotent. Also what the A/V leg runs on its own socket before Takion.
 */
halyard_dgram_channel_status halyard_dgram_channel_establish(halyard_dgram_channel *channel);

/*
 * Opens a chunk connection (or accepts the peer's), re-sending the hello on every quiet window; the
 * console routinely ignores the first. Returns once the phase is CONNECTED.
 */
halyard_dgram_channel_status halyard_dgram_channel_open_connection(halyard_dgram_channel *channel);

/* Sends raw bytes on the open connection. */
halyard_dgram_channel_status halyard_dgram_channel_send_bytes(halyard_dgram_channel *channel, const uint8_t *data,
                                                              size_t length);

/*
 * Waits for payload on the open connection and moves up to `capacity` bytes of it into `out`; anything
 * that did not fit stays for the next call. Returns OK with *out_length > 0, PEER_CLOSED when the peer
 * closed the connection with nothing pending, or TIMEOUT.
 */
halyard_dgram_channel_status halyard_dgram_channel_receive_bytes(halyard_dgram_channel *channel, uint8_t *out,
                                                                 size_t capacity, size_t *out_length);

/*
 * Establishes, opens a connection, sends `request`, and returns the complete HTTP response, judged by
 * halyard_dgram_http_complete. The /sess/rgst path runs this. PEER_CLOSED if the console closed the
 * connection before answering.
 */
halyard_dgram_channel_status halyard_dgram_channel_exchange(halyard_dgram_channel *channel, const uint8_t *request,
                                                            size_t request_length, uint8_t *response,
                                                            size_t response_capacity, size_t *response_length);

/* Ends the open connection politely. Best-effort; it never fails. */
void halyard_dgram_channel_close_connection(halyard_dgram_channel *channel);

/*
 * One non-blocking step. Feeds every datagram already waiting (up to a bounded number), answering
 * prelude probes and acknowledging data as it goes. Sets *out_data when payload is waiting in the
 * association and *out_closed when the peer closed during this call; either may be NULL. The persistent
 * control connection after /sess/ctrl is serviced with this.
 */
halyard_dgram_channel_status halyard_dgram_channel_poll(halyard_dgram_channel *channel, int *out_data,
                                                        int *out_closed);

/* How far the association has got. */
halyard_dgram_phase halyard_dgram_channel_phase(const halyard_dgram_channel *channel);

#endif /* HALYARD_DGRAM_CHANNEL_H */
