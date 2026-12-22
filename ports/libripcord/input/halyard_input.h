/*
 * libripcord - controller input, up the stream socket (spec 6.3).
 *
 * Two packet types, one 12-byte header, both sealed with the shared up-direction keystream offset:
 *
 *   off 0      u8    6 = state, 1 = history
 *   off 1..2   u16   sequence number, per type, +1 per packet, big-endian
 *   off 3      u8    0
 *   off 4..7   u32   keystream offset (drives the crypto nonce)          [written at seal]
 *   off 8..11  u32   GMAC tag                                        [written at seal]
 *   off 0xc..        AES-CTR encrypted payload
 *
 * The keystream offset is a u32 at offset 4 (not where control puts it), and the CTR counter increments
 * little-endian.
 *
 * State (type 6) is a periodic analog snapshot, fixed 0x1c bytes. History (type 1) carries button
 * transitions only when something changes, newest event first.
 *
 * halyard_input_state has no motion fields: the six motion fields always go out at resting values and
 * orientation at a fixed identity.
 */
#ifndef HALYARD_INPUT_H
#define HALYARD_INPUT_H

#include <stddef.h>
#include <stdint.h>

#define HALYARD_INPUT_HEADER_LENGTH 0x0cu
#define HALYARD_INPUT_STATE_PAYLOAD 0x1cu

/* The longest history payload; none longer has been observed. */
#define HALYARD_INPUT_HISTORY_LIMIT 100u

/* Big enough for the header plus a state payload or a full history payload. */
#define HALYARD_INPUT_MAX_PACKET (HALYARD_INPUT_HEADER_LENGTH + HALYARD_INPUT_HISTORY_LIMIT)

/* Neutral, wire-facing controller snapshot. Sticks are s16, left/up negative ("full up" is -32767). */
typedef struct {
    uint32_t buttons;   /* HALYARD_PAD_* bits */
    int16_t left_x, left_y;
    int16_t right_x, right_y;

    /*
     * L2 and R2 as levels, 0..255. A front end with digital shoulders may leave these zero and set
     * HALYARD_PAD_L2/R2 instead: a set bit with a zero level is sent as fully pressed. Where both are
     * present the level wins.
     */
    uint8_t left_trigger, right_trigger;
} halyard_input_state;

/* Button bits, named for the PlayStation controls. Mapping a port's own buttons onto them is the
 * port's job. */
#define HALYARD_PAD_CROSS      (1u << 0)
#define HALYARD_PAD_CIRCLE     (1u << 1)
#define HALYARD_PAD_SQUARE     (1u << 2)
#define HALYARD_PAD_TRIANGLE   (1u << 3)
#define HALYARD_PAD_DPAD_UP    (1u << 4)
#define HALYARD_PAD_DPAD_DOWN  (1u << 5)
#define HALYARD_PAD_DPAD_LEFT  (1u << 6)
#define HALYARD_PAD_DPAD_RIGHT (1u << 7)
#define HALYARD_PAD_L1         (1u << 8)
#define HALYARD_PAD_R1         (1u << 9)
#define HALYARD_PAD_L2         (1u << 10)
#define HALYARD_PAD_R2         (1u << 11)
#define HALYARD_PAD_OPTIONS    (1u << 12)
#define HALYARD_PAD_CREATE     (1u << 13)
#define HALYARD_PAD_PS         (1u << 14)
/* The stick clicks. A front end with no stick to click leaves these clear. */
#define HALYARD_PAD_L3         (1u << 15)
#define HALYARD_PAD_R3         (1u << 16)

/*
 * History packets are cumulative, newest event first, and the console tracks button state from them, so
 * the writer keeps the newest events that fit in HALYARD_INPUT_HISTORY_LIMIT bytes. Re-sending is safe:
 * events carry absolute state, not toggles.
 */
#define HALYARD_INPUT_EVENT_MIN 2
#define HALYARD_INPUT_EVENT_MAX 3
#define HALYARD_INPUT_HISTORY_EVENTS ((int)(HALYARD_INPUT_HISTORY_LIMIT / HALYARD_INPUT_EVENT_MIN))

typedef struct {
    uint16_t state_seq;
    uint16_t history_seq;
    halyard_input_state previous;
    int have_previous;

    /* Recent events, newest first. */
    uint8_t history[HALYARD_INPUT_HISTORY_EVENTS][HALYARD_INPUT_EVENT_MAX];
    uint8_t history_len[HALYARD_INPUT_HISTORY_EVENTS];
    int history_count;
    size_t history_bytes;
} halyard_input_writer;

void halyard_input_writer_init(halyard_input_writer *w);

/*
 * Builds the 0x1c-byte STATE payload (no header, no sealing) into `buf`. Returns bytes written, or 0 if
 * the buffer is too small. The caller prepends the header and seals.
 */
size_t halyard_input_build_state_payload(const halyard_input_state *state, uint8_t *buf, size_t buf_size);

/*
 * Records the transitions between `w->previous` and `state`, then writes the whole recent history,
 * newest first, including re-sent events from earlier packets.
 *
 * Returns bytes written, or 0 when nothing transitioned, which is the signal not to send a packet.
 * Mutates the writer's history list, so call it exactly once per polled frame. Does not update
 * w->previous; the caller does that once both payloads are built.
 */
size_t halyard_input_build_history_payload(halyard_input_writer *w,
                                           const halyard_input_state *state,
                                           uint8_t *buf, size_t buf_size);

/*
 * Writes the current history again, unchanged, newest first, without recording anything. Returns 0 when
 * the history is empty or `buf` is too small. For the 200 ms repeat while nothing transitions.
 */
size_t halyard_input_repeat_history_payload(const halyard_input_writer *w, uint8_t *buf, size_t buf_size);

/* Writes the 12-byte header. Keystream offset and tag are left zero for the sealer to fill. */
size_t halyard_input_write_header(uint8_t type, uint16_t sequence, uint8_t *buf, size_t buf_size);

#endif /* HALYARD_INPUT_H */
