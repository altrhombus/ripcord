/* See halyard_input.h for the wire format. */

#include "halyard_input.h"

#include <string.h>

#define STATE_LEAD_BYTE 0xa0u   /* [0x00], 100% of captured state packets */
#define STATE_TAIL_BYTE 0xcau   /* [0x1b], 98%; meaning unknown - see below */
#define SENSOR_REST 0x7fffu     /* the three gyro axes rest exactly here on a stationary pad */
#define RESTING_ORIENTATION 0u  /* packing is [I]; the spec permits a fixed value */

/*
 * Button code map, spec 6.3. Codes 0x80-0x8b use the 3-byte form with a trailing 0xff/0x00 state byte;
 * 0x8c-0x90 use the 2-byte form with the press folded into the code as +0x20. The whole observed code
 * space is 0x80-0x90.
 *
 * D-pad up and down were settled by timed presses (spec 6.3, note 1).
 */
#define PRESSED_CODE_BIAS 0x20u

static const struct { uint32_t flag; uint8_t code; int state_in_code; } kButtonMap[] = {
    { HALYARD_PAD_CROSS,      0x88u, 0 },
    { HALYARD_PAD_CIRCLE,     0x89u, 0 },
    { HALYARD_PAD_SQUARE,     0x8au, 0 },
    { HALYARD_PAD_TRIANGLE,   0x8bu, 0 },
    { HALYARD_PAD_DPAD_UP,    0x80u, 0 },
    { HALYARD_PAD_DPAD_DOWN,  0x81u, 0 },
    { HALYARD_PAD_DPAD_LEFT,  0x82u, 0 },
    { HALYARD_PAD_DPAD_RIGHT, 0x83u, 0 },
    { HALYARD_PAD_L1,         0x84u, 0 },
    { HALYARD_PAD_R1,         0x85u, 0 },
    { HALYARD_PAD_OPTIONS,    0x8cu, 1 },
    { HALYARD_PAD_CREATE,     0x8du, 1 },
    { HALYARD_PAD_PS,         0x8eu, 1 },
    { HALYARD_PAD_L3,         0x8fu, 1 },
    { HALYARD_PAD_R3,         0x90u, 1 },
};
#define BUTTON_MAP_COUNT (sizeof(kButtonMap) / sizeof(kButtonMap[0]))

/*
 * L2 and R2 are not in that table. Every other three-byte code carries 0x00 or 0xff and nothing else;
 * 0x86 and 0x87 carry a level. They are diffed on their level, not as bits, so a half-squeezed trigger
 * is not sent as 0xff.
 */
#define L2_CODE 0x86u
#define R2_CODE 0x87u

/* A front end with digital shoulders sets the bit and leaves the level zero; one with analog shoulders
 * sets the level. This resolves the two into the level the wire wants. */
static uint8_t trigger_level(uint8_t level, uint32_t buttons, uint32_t flag)
{
    if (level != 0u)
        return level;
    return (buttons & flag) != 0u ? 0xffu : 0x00u;
}

void halyard_input_writer_init(halyard_input_writer *w)
{
    if (w != NULL)
        memset(w, 0, sizeof(*w));
}

static void write_u16_le(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)v;
    p[1] = (uint8_t)(v >> 8);
}

static void write_s16_be(uint8_t *p, int16_t v)
{
    p[0] = (uint8_t)((uint16_t)v >> 8);
    p[1] = (uint8_t)v;
}

size_t halyard_input_build_state_payload(const halyard_input_state *state, uint8_t *buf, size_t buf_size)
{
    if (state == NULL || buf == NULL || buf_size < HALYARD_INPUT_STATE_PAYLOAD)
        return 0;

    memset(buf, 0, HALYARD_INPUT_STATE_PAYLOAD);
    buf[0x00] = STATE_LEAD_BYTE;

    /*
     * Six u16 LE motion fields: three gyro then three accelerometer (gyro rests at exactly 0x7fff,
     * accelerometer off-centre under gravity). halyard_input_state carries no motion, and the spec permits
     * a pad without a sensor to send the resting values, so all six go out neutral. Zero would be a real
     * reading.
     */
    write_u16_le(buf + 0x01, SENSOR_REST);
    write_u16_le(buf + 0x03, SENSOR_REST);
    write_u16_le(buf + 0x05, SENSOR_REST);
    write_u16_le(buf + 0x07, SENSOR_REST);
    write_u16_le(buf + 0x09, SENSOR_REST);
    write_u16_le(buf + 0x0b, SENSOR_REST);

    /* Orientation: a 30-bit packed quaternion whose exact layout is not settled. Fixed value. */
    buf[0x0d] = (uint8_t)RESTING_ORIENTATION;
    buf[0x0e] = (uint8_t)(RESTING_ORIENTATION >> 8);
    buf[0x0f] = (uint8_t)(RESTING_ORIENTATION >> 16);
    buf[0x10] = (uint8_t)(RESTING_ORIENTATION >> 24);

    /* Four s16 BE stick axes, left/up negative. */
    write_s16_be(buf + 0x11, state->left_x);
    write_s16_be(buf + 0x13, state->left_y);
    write_s16_be(buf + 0x15, state->right_x);
    write_s16_be(buf + 0x17, state->right_y);

    /* [0x19]/[0x1a] stay zero. [0x1b] is 0xca in 98% of captured packets and its meaning is unknown: the
     * spec warns against "correcting" it to 1 without a capture that says so. */
    buf[0x1b] = STATE_TAIL_BYTE;
    return HALYARD_INPUT_STATE_PAYLOAD;
}

/* Prepend one event, then drop the oldest until the list fits HALYARD_INPUT_HISTORY_LIMIT bytes. */
static void push_event(halyard_input_writer *w, const uint8_t *event, size_t length)
{
    int i;
    int count = w->history_count < HALYARD_INPUT_HISTORY_EVENTS ? w->history_count
                                                                : HALYARD_INPUT_HISTORY_EVENTS - 1;

    if (w->history_count > count)
        w->history_bytes -= w->history_len[count];
    for (i = count; i > 0; i--) {
        memcpy(w->history[i], w->history[i - 1], HALYARD_INPUT_EVENT_MAX);
        w->history_len[i] = w->history_len[i - 1];
    }
    memcpy(w->history[0], event, length);
    w->history_len[0] = (uint8_t)length;
    w->history_count = count + 1;
    w->history_bytes += length;
    while (w->history_bytes > HALYARD_INPUT_HISTORY_LIMIT) {
        w->history_count--;
        w->history_bytes -= w->history_len[w->history_count];
    }
}

size_t halyard_input_repeat_history_payload(const halyard_input_writer *w, uint8_t *buf, size_t buf_size)
{
    size_t n = 0;
    int i;

    if (w == NULL || buf == NULL || w->history_count == 0 || buf_size < w->history_bytes)
        return 0;
    for (i = 0; i < w->history_count; i++) {
        memcpy(buf + n, w->history[i], w->history_len[i]);
        n += w->history_len[i];
    }
    return n;
}

size_t halyard_input_build_history_payload(halyard_input_writer *w,
                                           const halyard_input_state *state,
                                           uint8_t *buf, size_t buf_size)
{
    size_t i;
    uint32_t changed;
    int fresh = 0;

    if (w == NULL || state == NULL || buf == NULL)
        return 0;

    /* First frame ever: nothing to diff against. Buttons start reporting on their first transition. */
    if (!w->have_previous)
        return 0;

    changed = w->previous.buttons ^ state->buttons;
    {
        uint8_t l2 = trigger_level(state->left_trigger, state->buttons, HALYARD_PAD_L2);
        uint8_t r2 = trigger_level(state->right_trigger, state->buttons, HALYARD_PAD_R2);
        uint8_t prev_l2 = trigger_level(w->previous.left_trigger, w->previous.buttons,
                                        HALYARD_PAD_L2);
        uint8_t prev_r2 = trigger_level(w->previous.right_trigger, w->previous.buttons,
                                        HALYARD_PAD_R2);

        if (changed == 0u && l2 == prev_l2 && r2 == prev_r2)
            return 0;
    }

    /* Record this frame's transitions, newest last so the most recent ends up at the head. */
    for (i = 0; i < BUTTON_MAP_COUNT; i++) {
        uint8_t event[HALYARD_INPUT_EVENT_MAX];
        size_t length;
        int pressed;

        if ((changed & kButtonMap[i].flag) == 0u)
            continue;
        pressed = (state->buttons & kButtonMap[i].flag) != 0u;

        event[0] = 0x80u;
        if (kButtonMap[i].state_in_code) {
            event[1] = (uint8_t)(pressed ? kButtonMap[i].code + PRESSED_CODE_BIAS
                                         : kButtonMap[i].code);
            length = 2u;
        } else {
            event[1] = kButtonMap[i].code;
            event[2] = pressed ? 0xffu : 0x00u;
            length = 3u;
        }
        push_event(w, event, length);
        fresh = 1;
    }

    /* The triggers after the buttons. The order within a frame matters only for determinism. */
    {
        uint8_t l2 = trigger_level(state->left_trigger, state->buttons, HALYARD_PAD_L2);
        uint8_t r2 = trigger_level(state->right_trigger, state->buttons, HALYARD_PAD_R2);
        uint8_t was_l2 = trigger_level(w->previous.left_trigger, w->previous.buttons,
                                       HALYARD_PAD_L2);
        uint8_t was_r2 = trigger_level(w->previous.right_trigger, w->previous.buttons,
                                       HALYARD_PAD_R2);
        uint8_t event[HALYARD_INPUT_EVENT_MAX];

        event[0] = 0x80u;
        if (l2 != was_l2) {
            event[1] = L2_CODE;
            event[2] = l2;
            push_event(w, event, 3u);
            fresh = 1;
        }
        if (r2 != was_r2) {
            event[1] = R2_CODE;
            event[2] = r2;
            push_event(w, event, 3u);
            fresh = 1;
        }
    }

    if (!fresh)
        return 0;

    /* The whole list, newest first, including events already sent. */
    return halyard_input_repeat_history_payload(w, buf, buf_size);
}

size_t halyard_input_write_header(uint8_t type, uint16_t sequence, uint8_t *buf, size_t buf_size)
{
    if (buf == NULL || buf_size < HALYARD_INPUT_HEADER_LENGTH)
        return 0;

    memset(buf, 0, HALYARD_INPUT_HEADER_LENGTH);
    buf[0] = type;
    /* Sequence is big-endian, unlike the little-endian CTR counter this packet's crypto uses. */
    buf[1] = (uint8_t)(sequence >> 8);
    buf[2] = (uint8_t)sequence;
    /* [3] zero; [4..7] keystream offset and [8..11] tag are the sealer's. */
    return HALYARD_INPUT_HEADER_LENGTH;
}
