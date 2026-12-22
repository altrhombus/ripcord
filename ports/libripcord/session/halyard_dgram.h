/*
 * libripcord - the account route's datagram control transport (UDP 9303): framing and association.
 *
 * A console reached through the cloud rendezvous serves /sess/rgst, /sess/init, /sess/ctrl and then the
 * persistent binary control frames over UDP 9303, in a light reliable-datagram framing that is not
 * Takion. The same 88-byte prelude also opens the A/V leg on 9297 before its first Takion byte, where
 * it doubles as the NAT hole-punch. Spec: docs/protocol/ps5-session-transport.md, "The account-route
 * control transport".
 *
 *   halyard_dgram_prelude_*   the 88-byte prelude   (halyard_dgram_wire.c)
 *   halyard_dgram_chunk_*     the chunk layer       (halyard_dgram_wire.c)
 *   halyard_dgram_assoc_*     the association       (halyard_dgram_assoc.c)
 *
 * No I/O and no allocation: no sockets, no clock, and randomness comes through a callback the caller
 * supplies. A parsed chunk borrows its body from the caller's datagram. The socket pump is
 * halyard_dgram_channel.h.
 */
#ifndef HALYARD_DGRAM_H
#define HALYARD_DGRAM_H

#include <stddef.h>
#include <stdint.h>

/* ==== the 88-byte prelude ============================================================================ */

#define HALYARD_DGRAM_PRELUDE_LENGTH 88
#define HALYARD_DGRAM_HASHED_ID_LENGTH 20 /* a localHashedId, the same 20 bytes the signaling OFFER carries */
#define HALYARD_DGRAM_PRELUDE_TAIL_LENGTH 8

#define HALYARD_DGRAM_PRELUDE_INIT 6u        /* opens the exchange; sent by both sides */
#define HALYARD_DGRAM_PRELUDE_COOKIE_ECHO 7u /* the reply once a side holds the peer's token */

/*
 * One prelude datagram. The type is the protocol's only little-endian field; every other one is
 * big-endian on the wire and host-order here.
 *
 *   tag_pair      two BE16 halves. The opener sends (1, X); the answer carries them swapped.
 *                 [X] their meaning past that is unconfirmed.
 *   request_word  nonzero only in the opener's Init. [X], see HALYARD_DGRAM_INITIATOR_REQUEST_WORD.
 *   token         in an Init, the sender's own; in a CookieEcho, the peer's returned verbatim. Near-
 *                 certainly a microsecond timestamp (see the spec); [X] ours is a fixed random.
 *   tail          zero in an Init; in a CookieEcho, the peer's endpoint as this side sees it. Build it
 *                 with halyard_dgram_reflect_peer_endpoint, never by hand.
 */
typedef struct {
    uint32_t type;
    uint8_t sender_id[HALYARD_DGRAM_HASHED_ID_LENGTH];
    uint8_t peer_id[HALYARD_DGRAM_HASHED_ID_LENGTH];
    uint32_t tag_pair;
    uint32_t request_word;
    uint32_t token;
    uint8_t tail[HALYARD_DGRAM_PRELUDE_TAIL_LENGTH];
} halyard_dgram_prelude;

/* Serializes into `out`. Returns HALYARD_DGRAM_PRELUDE_LENGTH, or 0 for NULL or a buffer too small. */
size_t halyard_dgram_prelude_write(const halyard_dgram_prelude *prelude, uint8_t *out, size_t out_size);

/*
 * Returns 1 for an 88-byte datagram of type 6 or 7, else 0. A chunk on the same port can also be 88
 * bytes; it always starts with nonzero high bits where a prelude has a small little-endian type.
 */
int halyard_dgram_prelude_parse(const uint8_t *data, size_t length, halyard_dgram_prelude *out);

/* The tag pair with its halves exchanged, the form the peer answers with. */
uint32_t halyard_dgram_swap_halves(uint32_t tag_pair);

/*
 * A CookieEcho's tail: the peer's endpoint XORed with the tag pair of the same datagram, as STUN's
 * XOR-MAPPED-ADDRESS does:
 *
 *     tail[0..4] = peer IPv4 (network order) XOR tag_pair (big-endian)
 *     tail[4..6] = peer port (big-endian)    XOR tag_pair >> 16
 *     tail[6..8] = zero
 *
 * [C] against every captured echo, both directions. `peer_address` is 4 bytes in network order;
 * `peer_port` is host order.
 */
void halyard_dgram_reflect_peer_endpoint(const uint8_t peer_address[4], uint16_t peer_port,
                                         uint32_t tag_pair, uint8_t tail[HALYARD_DGRAM_PRELUDE_TAIL_LENGTH]);

/* ==== the chunk layer ================================================================================ */

/*
 * Observed chunk types. [X] These are combinations of a flags bitmap, not an enumeration (the spec's
 * "The type byte is a flags bitmap"). A combination not listed reaches the association as an unknown
 * type and is reported.
 */
#define HALYARD_DGRAM_CHUNK_DATA 0x02u
#define HALYARD_DGRAM_CHUNK_DATA_RETRANSMIT 0x12u
#define HALYARD_DGRAM_CHUNK_ACK 0x20u
#define HALYARD_DGRAM_CHUNK_ACK_EXTENDED 0x24u /* two trailing bytes, [X] unexplained */
#define HALYARD_DGRAM_CHUNK_HELLO 0x80u
#define HALYARD_DGRAM_CHUNK_HELLO_ECHO 0x90u
#define HALYARD_DGRAM_CHUNK_ACCEPT 0xA0u
#define HALYARD_DGRAM_CHUNK_CLOSE 0xC0u
#define HALYARD_DGRAM_CHUNK_COOKIE 0xD0u

/* The service port the port words carry - 9295, the control port. A required on-wire value. */
#define HALYARD_DGRAM_CONTROL_PORT 0x244Fu

/* The header plus a (source, destination) port pair: what every chunk in every capture carries. */
#define HALYARD_DGRAM_PAIRED_WORD_COUNT 3u
#define HALYARD_DGRAM_TYPE_AND_FLAGS_LENGTH 2u

/* The length field is 11 bits, so a chunk is at most this long including its header. */
#define HALYARD_DGRAM_MAX_CHUNK_LENGTH 0x7FFu

/*
 * One chunk, as read. `body` points into the datagram it was read from, and is valid only as long as
 * that buffer is. `word_count` is the 2-bit count including the header word: 1, 2 or 3.
 * `source_port`/`destination_port` are the control port when the shape carries none; for a count of 2
 * the one word is both.
 */
typedef struct {
    uint8_t type;
    uint8_t flags;
    const uint8_t *body;
    size_t body_length;
    uint16_t source_port;
    uint16_t destination_port;
    uint8_t word_count;
} halyard_dgram_chunk;

/* How many bytes a chunk with `body_length` of body needs at `word_count` (not range-checked). */
size_t halyard_dgram_chunk_length(size_t body_length, unsigned word_count);

/*
 * Writes one chunk and returns its length, or 0 for a word count outside 1..3, a chunk longer than
 * HALYARD_DGRAM_MAX_CHUNK_LENGTH, or a buffer too small. Every port word written is the control port.
 * `body` may be NULL when `body_length` is 0.
 */
size_t halyard_dgram_chunk_write(uint8_t *out, size_t out_size, uint8_t type, uint8_t flags,
                                 const uint8_t *body, size_t body_length, unsigned word_count);

/*
 * Reads the chunk at the start of `data`. Returns 1 with `*out` and `*consumed` set, or 0 for a chunk
 * shorter than the header, a zero word count, a length that cannot hold its own prefix plus type and
 * flags, or one that overruns the datagram. Bits 13..11 of the header are masked away, not checked.
 * The port words are not required to be the control port.
 */
int halyard_dgram_chunk_read(const uint8_t *data, size_t length, halyard_dgram_chunk *out, size_t *consumed);

/*
 * Iterates a datagram's chunks. Start with *offset = 0; each call returns 1 with the next chunk and
 * advances *offset, or 0 at the end or at the first malformed chunk. Chunks parsed before a malformed
 * one stand.
 */
int halyard_dgram_chunk_next(const uint8_t *data, size_t length, size_t *offset, halyard_dgram_chunk *out);

/* ==== HTTP completeness ============================================================================== */

/*
 * Whether an HTTP message is complete, judged by Content-Length against what follows the blank line.
 * 0 until the header terminator has arrived; then 1 if no Content-Length header parses as an integer,
 * else whether the body has reached it. The first parseable Content-Length wins.
 */
int halyard_dgram_http_complete(const uint8_t *message, size_t length);

/* ==== the association ================================================================================ */

/* How far the association has got. */
typedef enum {
    HALYARD_DGRAM_PHASE_IDLE = 0,    /* nothing sent or received yet */
    HALYARD_DGRAM_PHASE_HANDSHAKING, /* prelude in progress */
    HALYARD_DGRAM_PHASE_ESTABLISHED, /* prelude complete in both directions */
    HALYARD_DGRAM_PHASE_CONNECTED,   /* a chunk-layer connection is open */
    HALYARD_DGRAM_PHASE_CLOSED       /* the connection was torn down (the association survives it) */
} halyard_dgram_phase;

/*
 * How a chunk we originate addresses the peer: the header's word count. The receiver looks a
 * connection up by the last port word, and matches a chunk with none on the peer address alone.
 * PORT_PAIR is what every capture carries; the other two are accepted by the receiver and never
 * observed. ADDRESS_PEER_ONLY is an [X] experiment.
 */
typedef enum {
    HALYARD_DGRAM_ADDRESS_PEER_ONLY = 1,
    HALYARD_DGRAM_ADDRESS_SINGLE_PORT = 2,
    HALYARD_DGRAM_ADDRESS_PORT_PAIR = 3
} halyard_dgram_addressing;

typedef enum {
    HALYARD_DGRAM_EVENT_PRELUDE_ESTABLISHED = 0,
    HALYARD_DGRAM_EVENT_CONNECTION_OPENED, /* opened_by_peer says which side opened it */
    HALYARD_DGRAM_EVENT_DATA_RECEIVED,     /* data/data_length: everything accumulated since the last clear */
    HALYARD_DGRAM_EVENT_PEER_CLOSED,
    HALYARD_DGRAM_EVENT_UNHANDLED          /* reason + the whole datagram; reported, never silently dropped */
} halyard_dgram_event_kind;

/*
 * Something the association observed. Every pointer is valid for the duration of the callback only.
 *
 * DATA_RECEIVED: `data` is the whole accumulation since the last clear, and `delta` the part this chunk
 * added. UNHANDLED: `reason` is fixed English text, and `chunk_type` is the unknown type, or 0.
 */
typedef struct {
    halyard_dgram_event_kind kind;
    int opened_by_peer;
    const uint8_t *data;
    size_t data_length;
    const uint8_t *delta;
    size_t delta_length;
    const char *reason;
    uint8_t chunk_type;
} halyard_dgram_event;

/*
 * What the association asks of its caller. send() is called once per datagram and event() once per
 * event, in the order they arise.
 *
 *   send    put one datagram on the wire. No return value: the association's state does not depend on
 *           it, and a failed send is the transport's to record.
 *   event   optional (NULL ignores events). It may call halyard_dgram_assoc_clear_inbound; it must not
 *           call back into the association otherwise.
 *   random  fill `out` with `length` unpredictable bytes; 1 on success, 0 on failure. Production passes
 *           rc_random_bytes.
 */
typedef struct {
    void (*send)(void *ctx, const uint8_t *datagram, size_t length);
    void (*event)(void *ctx, const halyard_dgram_event *event);
    int (*random)(void *ctx, uint8_t *out, size_t length);
    void *ctx;
} halyard_dgram_callbacks;

typedef enum {
    HALYARD_DGRAM_OK = 0,           /* done, which may mean "nothing to do" */
    HALYARD_DGRAM_NO_ENTROPY,       /* the random callback failed; nothing was sent and no state changed */
    HALYARD_DGRAM_NOT_CONNECTED,    /* send() with no open connection; nothing was sent */
    HALYARD_DGRAM_TOO_LONG,         /* a payload that would not fit one chunk; nothing was sent */
    HALYARD_DGRAM_BAD_ARGUMENT
} halyard_dgram_status;

/*
 * The largest payload one send() carries: one data chunk at the paired word count, minus its sequence.
 * Nothing fragments: a caller with more must split it.
 */
#define HALYARD_DGRAM_MAX_PAYLOAD (HALYARD_DGRAM_MAX_CHUNK_LENGTH - 2u * HALYARD_DGRAM_PAIRED_WORD_COUNT \
                                   - HALYARD_DGRAM_TYPE_AND_FLAGS_LENGTH - 2u)

/* The largest datagram the association ever emits: a 12-byte ack chunk (prefix, type and flags, then a
 * sequence pair) in front of a full data chunk. */
#define HALYARD_DGRAM_ACK_CHUNK_LENGTH 12u
#define HALYARD_DGRAM_MAX_DATAGRAM (HALYARD_DGRAM_ACK_CHUNK_LENGTH + HALYARD_DGRAM_MAX_CHUNK_LENGTH)

/*
 * How much received payload the association holds before the caller drains it. Data that would
 * overflow it is not acknowledged and is reported as UNHANDLED; the peer retransmits once the caller
 * has cleared room.
 */
#define HALYARD_DGRAM_INBOUND_MAX 16384u

/*
 * [X] The request word the opening side sends. Not a constant on the wire: real clients send a small
 * counter that grows over a client's lifetime, and 0x40 appears in no capture. It is 0x40 to match the
 * engine's INITIATOR_REQUEST_WORD; change both together.
 */
#define HALYARD_DGRAM_INITIATOR_REQUEST_WORD 0x40u

typedef struct {
    halyard_dgram_callbacks cb;
    uint8_t local_id[HALYARD_DGRAM_HASHED_ID_LENGTH];
    uint8_t peer_id[HALYARD_DGRAM_HASHED_ID_LENGTH];
    uint8_t peer_address[4]; /* network order: what a CookieEcho reflects back */
    uint16_t peer_port;

    halyard_dgram_phase phase;
    uint32_t tag_pair;
    uint32_t our_token;
    int we_sent_echo;
    int peer_echoed;

    int have_hello;                       /* hello_body is set */
    uint8_t hello_body[14];               /* seq(2) | capability(6) | connection tag(4) | window(2) */
    halyard_dgram_addressing hello_addressing;
    uint16_t sequence;
    uint16_t peer_sequence;
    int delivered;                        /* whether peer_sequence yet names a payload we took */

    size_t inbound_length;
    uint8_t inbound[HALYARD_DGRAM_INBOUND_MAX];
    uint8_t scratch[HALYARD_DGRAM_MAX_DATAGRAM];
} halyard_dgram_assoc;

/*
 * Initialises the association. `peer_address` is the peer's IPv4 address in network order and
 * `peer_port` its UDP port; an echo reflects both. Returns BAD_ARGUMENT for a NULL pointer or a
 * callbacks struct without send/random.
 */
halyard_dgram_status halyard_dgram_assoc_init(halyard_dgram_assoc *assoc, const halyard_dgram_callbacks *callbacks,
                                              const uint8_t local_id[HALYARD_DGRAM_HASHED_ID_LENGTH],
                                              const uint8_t peer_id[HALYARD_DGRAM_HASHED_ID_LENGTH],
                                              const uint8_t peer_address[4], uint16_t peer_port);

/* Open the prelude ourselves. A no-op once anything has happened. */
halyard_dgram_status halyard_dgram_assoc_open(halyard_dgram_assoc *assoc);

/* Re-send what the current phase waits on: our Init, while handshaking and not yet echoing. */
halyard_dgram_status halyard_dgram_assoc_retry(halyard_dgram_assoc *assoc);

/*
 * Open a chunk-layer connection. Works from ESTABLISHED, CONNECTED or CLOSED: the console closes each
 * connection once it has answered, and that teardown is often still in flight when the next is wanted.
 * A no-op before the prelude is established.
 */
halyard_dgram_status halyard_dgram_assoc_open_connection(halyard_dgram_assoc *assoc,
                                                         halyard_dgram_addressing addressing);

/* Re-send the outstanding hello unchanged: a retransmission, not a second connection. */
halyard_dgram_status halyard_dgram_assoc_reopen_connection(halyard_dgram_assoc *assoc);

/*
 * End the open connection with a Close chunk carrying our connection tag. Always send it: a console
 * never told keeps the session live and refuses further cloud sessions until rebooted. [X] our Close
 * carries the tag we offered; the console's carries its own.
 */
halyard_dgram_status halyard_dgram_assoc_close_connection(halyard_dgram_assoc *assoc);

/* Send a payload on the open connection: an ack chunk then a data chunk, in one datagram. */
halyard_dgram_status halyard_dgram_assoc_send(halyard_dgram_assoc *assoc, const uint8_t *payload, size_t length);

/*
 * Feed one received datagram; everything the association does is a reaction to this. `data` must stay
 * valid and unmodified for the duration of the call (chunk bodies are borrowed from it).
 */
halyard_dgram_status halyard_dgram_assoc_on_datagram(halyard_dgram_assoc *assoc, const uint8_t *data, size_t length);

/* The received payload accumulated since the last clear. Valid until the next call into the association. */
const uint8_t *halyard_dgram_assoc_inbound(const halyard_dgram_assoc *assoc, size_t *out_length);

/* Forget the accumulated payload. */
void halyard_dgram_assoc_clear_inbound(halyard_dgram_assoc *assoc);

/* Drop the first `count` bytes of the accumulation, keeping the rest - for a byte-pipe reader. */
void halyard_dgram_assoc_consume_inbound(halyard_dgram_assoc *assoc, size_t count);

/* Human-readable names, for logs. */
const char *halyard_dgram_phase_name(halyard_dgram_phase phase);
const char *halyard_dgram_event_name(halyard_dgram_event_kind kind);

#endif /* HALYARD_DGRAM_H */
