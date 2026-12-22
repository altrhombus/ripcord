/* See rc_pad_ps3.h. */
#include "rc_pad_ps3.h"
#include "rc_chord.h"

#include <io/pad.h>

#include "platform/rc_platform.h"
#include <string.h>

#define RC_PAD_PORTS 7

static int s_open;
static int s_connected;
static unsigned s_reads;
static unsigned s_changes;

int rc_pad_open(void)
{
    if (s_open)
        return 1;
    if (ioPadInit(RC_PAD_PORTS) != 0)
        return 0;
    s_open = 1;
    return 1;
}

/*
 * A pad axis is 0..255 with 128 at rest; the wire wants a signed 16-bit value with left and up
 * negative. The PS3's axes already run that way (0 is left, 0 is up), so this scales without inverting.
 *
 * The two halves are scaled separately because the range is not symmetric: 128 counts below centre and
 * 127 above.
 */
static int16_t axis(unsigned int v)
{
    int c = (int)(v & 0xffu) - 128;

    if (c > 0)
        return (int16_t)((c * 32767) / 127);
    return (int16_t)(c * 256);
}

/*
 * A small deadzone. A DualShock 3's sticks rest a count or two off 128 and wander untouched. Without
 * this an idle controller changes state on nearly every poll, and the console acts on the drift.
 */
#define RC_PAD_DEADZONE 2048

static int16_t deadzone(int16_t v)
{
    return (v > -RC_PAD_DEADZONE && v < RC_PAD_DEADZONE) ? 0 : v;
}

/*
 * A zero-length read means "nothing new", not "nothing there": ioPadGetData fills `len` only when the
 * pad has reported since the last call. Presence is decided by info.status alone, and the last good
 * reading is held and re-sent while the pad has nothing new to say.
 */
static halyard_input_state s_last;
static int s_have_last;
static unsigned s_fresh;
/* Set once a shoulder reports a level that is neither off nor fully on, the only evidence that pressure
 * was granted. */
static int s_analog_seen;
/* The chord state. The logic is in rc_chord.c; this file supplies the mask and the time. */
static rc_chord s_chord;

int rc_pad_read(halyard_input_state *out)
{
    padInfo info;
    padData data;
    u32 port;

    if (!s_open || out == NULL)
        return 0;
    if (ioPadGetInfo(&info) != 0)
        return 0;

    for (port = 0u; port < (u32)RC_PAD_PORTS; port++) {
        if (info.status[port] == 0)
            continue;

        if (!s_connected) {
            s_connected = 1;
            s_changes++;
            /*
             * Pressure has to be asked for. Without this the PRE_ fields read zero and every trigger
             * arrives fully on or fully off. Re-asked on each connect: the setting belongs to the port.
             */
            (void)ioPadSetPortSetting(port, PAD_SETTINGS_PRESS_ON);
        }
        s_reads++;

        if (ioPadGetData(port, &data) == 0 && data.len > 0) {
            s_fresh++;
            memset(&s_last, 0, sizeof(s_last));
            s_last.buttons =
                  (data.BTN_CROSS    ? HALYARD_PAD_CROSS      : 0u)
                | (data.BTN_CIRCLE   ? HALYARD_PAD_CIRCLE     : 0u)
                | (data.BTN_SQUARE   ? HALYARD_PAD_SQUARE     : 0u)
                | (data.BTN_TRIANGLE ? HALYARD_PAD_TRIANGLE   : 0u)
                | (data.BTN_UP       ? HALYARD_PAD_DPAD_UP    : 0u)
                | (data.BTN_DOWN     ? HALYARD_PAD_DPAD_DOWN  : 0u)
                | (data.BTN_LEFT     ? HALYARD_PAD_DPAD_LEFT  : 0u)
                | (data.BTN_RIGHT    ? HALYARD_PAD_DPAD_RIGHT : 0u)
                | (data.BTN_L1       ? HALYARD_PAD_L1         : 0u)
                | (data.BTN_R1       ? HALYARD_PAD_R1         : 0u)
                | (data.BTN_L2       ? HALYARD_PAD_L2         : 0u)
                | (data.BTN_R2       ? HALYARD_PAD_R2         : 0u)
                | (data.BTN_L3       ? HALYARD_PAD_L3         : 0u)
                | (data.BTN_R3       ? HALYARD_PAD_R3         : 0u)
                /* START travels as Options and SELECT as Create: mapped by position, not by name. */
                | (data.BTN_START    ? HALYARD_PAD_OPTIONS    : 0u)
                | (data.BTN_SELECT   ? HALYARD_PAD_CREATE     : 0u);

            /*
             * The shoulders as levels. The pressure fields are 0x0000-0x00FF, the range the wire wants.
             * The button bits above stay set, so a pad without pressure degrades to digital.
             */
            s_last.left_trigger = (uint8_t)(data.PRE_L2 & 0xffu);
            s_last.right_trigger = (uint8_t)(data.PRE_R2 & 0xffu);
            if ((s_last.left_trigger > 0u && s_last.left_trigger < 0xffu)
                || (s_last.right_trigger > 0u && s_last.right_trigger < 0xffu))
                s_analog_seen = 1;

            s_last.left_x = deadzone(axis(data.ANA_L_H));
            s_last.left_y = deadzone(axis(data.ANA_L_V));
            s_last.right_x = deadzone(axis(data.ANA_R_H));
            s_last.right_y = deadzone(axis(data.ANA_R_V));
            s_have_last = 1;
        }

        if (!s_have_last)
            return 0;   /* connected but has not yet said anything - nothing truthful to send */

        /*
         * The in-session menu's chord: SELECT + START held together, which go on the wire as Create
         * and Options. A press of either is withheld for RC_CHORD_WINDOW_MS. If the other arrives in
         * that window the pair is swallowed; if not, the press travels late.
         */
        {
            const uint32_t chord = HALYARD_PAD_OPTIONS | HALYARD_PAD_CREATE;
            uint32_t effective = rc_chord_apply(&s_chord, chord, s_last.buttons, rc_time_ms());

            *out = s_last;
            out->buttons = effective;
            return 1;
        }
    }

    if (s_connected) {
        s_connected = 0;
        s_changes++;
        s_have_last = 0;
    }
    return 0;
}

/* The number of times the chord has been completed, not whether it is held. */
unsigned rc_pad_chord_edges(void)
{
    return s_chord.edges;
}

int rc_pad_analog_triggers_seen(void)
{
    return s_analog_seen;
}

void rc_pad_stats(int *connected, unsigned *reads, unsigned *fresh, unsigned *changes)
{
    if (connected != NULL)
        *connected = s_connected;
    if (reads != NULL)
        *reads = s_reads;
    /* Separate from reads: far fewer fresh readings than reads is the normal case. */
    if (fresh != NULL)
        *fresh = s_fresh;
    if (changes != NULL)
        *changes = s_changes;
}

void rc_pad_close(void)
{
    if (!s_open)
        return;
    (void)ioPadEnd();
    s_open = 0;
}
