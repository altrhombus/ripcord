/*
 * libripcord - the connect sequence's timing and bookkeeping, as pure functions.
 *
 * Config defaults, the IDR latch, periodic timers and the input cadence, testable without sockets or a
 * console.
 *
 * Internal to ports/libripcord/client: a host includes halyard_client.h, not this.
 */
#ifndef HALYARD_CLIENT_POLICY_H
#define HALYARD_CLIENT_POLICY_H

#include "halyard_client.h"
#include "../input/halyard_input.h"

#include <stddef.h>
#include <stdint.h>

/* ---- The defaults. See halyard_client_config in halyard_client.h. ---- */

/* Long, because a console just woken is slow to answer. */
#define HALYARD_CLIENT_DEFAULT_SIGNIN_WINDOW_MS 20000u
#define HALYARD_CLIENT_DEFAULT_SENKUSHA_ATTEMPTS 20u
/* About 30 s at the interval below, to persist under loss. */
#define HALYARD_CLIENT_DEFAULT_STREAM_ATTEMPTS 100u
#define HALYARD_CLIENT_DEFAULT_ATTEMPT_INTERVAL_MS 300u
/* The size asked for. The platform may grant less; the granted size is reported. */
#define HALYARD_CLIENT_DEFAULT_RCVBUF (4 * 1024 * 1024)
/* The launch-spec defaults. A port whose decoder needs less sets its own in the config. */
#define HALYARD_CLIENT_DEFAULT_WIDTH 1280
#define HALYARD_CLIENT_DEFAULT_HEIGHT 720
#define HALYARD_CLIENT_DEFAULT_FPS 60
#define HALYARD_CLIENT_DEFAULT_BITRATE_KBPS 10000

/* The rendezvous route's: the sign-in window, the wait for the console's next OFFER, the 9303 stage and
 * receive timeouts, and STUN's attempts per server and per-attempt timeout. */
#define HALYARD_CLIENT_DEFAULT_RENDEZVOUS_SIGNIN_WINDOW_MS 1000u
#define HALYARD_CLIENT_DEFAULT_MEDIA_OFFER_TIMEOUT_MS 30000u
#define HALYARD_CLIENT_DEFAULT_DGRAM_STAGE_TIMEOUT_MS 30000u
#define HALYARD_CLIENT_DEFAULT_DGRAM_RECEIVE_TIMEOUT_MS 5000u
#define HALYARD_CLIENT_DEFAULT_STUN_ATTEMPTS 3u
#define HALYARD_CLIENT_DEFAULT_STUN_TIMEOUT_MS 500u

/*
 * Fills every 0 in `in` with its default and normalises the rest, into `out` (which may be `in`).
 *
 * fps: anything above 30 becomes 60 and anything else 30. The console's answer to a third rate is
 * unknown [X].
 * width/height: if either is 0 both take the default.
 * require_session_ready: 0 is the default, which is 1 (wait); a negative value means do not wait.
 * rcvbuf_bytes: 0 is the default ask; negative asks for nothing and keeps the platform's size.
 * route: 0 is LOCAL. The signin window's default depends on the route; the rendezvous fields are
 * defaulted on either route, and read only on RENDEZVOUS.
 */
void halyard_client_config_resolve(const halyard_client_config *in, halyard_client_config *out);

/* ---- The IDR latch ---------------------------------------------------------------------------------- */

/*
 * "We are blind until a keyframe arrives." Armed at the start of streaming, re-armed by loss and by the
 * host's KEYFRAME command, and cleared only when a keyframe is delivered. While armed, a request is due
 * at most every HALYARD_CLIENT_IDR_MIN_MS.
 */
#define HALYARD_CLIENT_IDR_MIN_MS 200u

typedef struct {
    int awaiting;
    int requested_once;
    uint64_t last_request_ms;
    uint32_t requests;
} halyard_client_idr_latch;

void halyard_client_idr_reset(halyard_client_idr_latch *latch);
void halyard_client_idr_arm(halyard_client_idr_latch *latch);
void halyard_client_idr_keyframe(halyard_client_idr_latch *latch);

/* 1 if a request should go out now, and records it as sent; 0 if not armed or still throttled. */
int halyard_client_idr_due(halyard_client_idr_latch *latch, uint64_t now_ms);

/* Milliseconds until the latch next wants to send, or UINT32_MAX when it is not armed. */
uint32_t halyard_client_idr_wait_ms(const halyard_client_idr_latch *latch, uint64_t now_ms);

/* ---- Periodic timers -------------------------------------------------------------------------------- */

/*
 * 1 when `now` has reached `*next`, which then moves to now + interval (from now, not from the old
 * deadline, so a late pump is not followed by a burst).
 */
int halyard_client_timer_due(uint64_t *next_ms, uint64_t now_ms, uint32_t interval_ms);

/* Milliseconds until `next`, 0 if already due. Saturates at UINT32_MAX. */
uint32_t halyard_client_timer_wait_ms(uint64_t next_ms, uint64_t now_ms);

/* ---- Input cadence ---------------------------------------------------------------------------------- */

#define HALYARD_CLIENT_INPUT_POLL_MS           4u
#define HALYARD_CLIENT_INPUT_STATE_MS          15u   /* state every 15 ms */
#define HALYARD_CLIENT_INPUT_HISTORY_REPEAT_MS 200u  /* unchanged history every 200 ms */

/* The two packet types (spec 6.3). */
#define HALYARD_CLIENT_INPUT_TYPE_HISTORY 0x01u
#define HALYARD_CLIENT_INPUT_TYPE_STATE   0x06u

typedef struct {
    uint64_t last_state_ms;
    int state_sent;
    uint64_t last_history_ms;
} halyard_client_input_cadence;

/* Up to two packets, header written, payload built, not sealed. A length of 0 means nothing is owed. */
typedef struct {
    uint8_t history[HALYARD_INPUT_MAX_PACKET];
    size_t history_length;
    uint8_t state[HALYARD_INPUT_MAX_PACKET];
    size_t state_length;
} halyard_client_input_packets;

/*
 * One input poll's worth of decisions. A HISTORY packet when a button or trigger transitioned, or the
 * unchanged history again once HALYARD_CLIENT_INPUT_HISTORY_REPEAT_MS have passed; a STATE packet on the
 * first poll and every HALYARD_CLIENT_INPUT_STATE_MS after, changed or not.
 *
 * `writer->previous` and `have_previous` are updated here, once both packets are built, so both
 * decisions are against the same previous frame. Sequence numbers advance only for packets produced.
 */
void halyard_client_input_step(halyard_client_input_cadence *cadence, halyard_input_writer *writer,
                               const halyard_input_state *state, uint64_t now_ms,
                               halyard_client_input_packets *out);

/* Field-by-field equality (the struct has padding, so memcmp is not reliable). */
int halyard_client_input_equal(const halyard_input_state *a, const halyard_input_state *b);

/* ---- Statistics ------------------------------------------------------------------------------------- */

/* Bytes over a window in ms as kbps (bits per millisecond), 0 for an empty window. Saturates. */
uint32_t halyard_client_kbps(uint64_t bytes, uint64_t window_ms);

#endif /* HALYARD_CLIENT_POLICY_H */
