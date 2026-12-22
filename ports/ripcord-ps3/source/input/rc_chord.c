/* ripcord-ps3 - the two-button chord state machine. See rc_chord.h. Nothing here touches PSL1GHT. */
#include "rc_chord.h"

uint32_t rc_chord_apply(rc_chord *c, uint32_t chord_mask, uint32_t buttons, uint64_t now)
{
    uint32_t held = buttons & chord_mask;
    uint32_t suppress = 0u;
    uint32_t result;

    if (held == chord_mask) {
        /* Both down: the chord. Count it once, on the rising edge, and swallow both. */
        if (!c->held)
            c->edges++;
        c->held = 1;
        c->latched = 1;
        suppress = chord_mask;
        c->pending = 0;
        c->replay = 0u;             /* a chord forming cancels its first button's replay */
    } else if (c->latched) {
        /*
         * A chord that fired swallows both buttons until both are let go. Without the latch, the
         * button released second reads as a fresh lone press and is replayed as a stray tap.
         */
        c->held = 0;
        suppress = held;
        c->pending = 0;
        if (held == 0u)
            c->latched = 0;
    } else {
        c->held = 0;
        if (held != 0u) {
            /* One button down, no partner yet. Withhold it while the window is open. */
            if (!c->pending) {
                c->pending = 1;
                c->pending_since = now;
            }
            if (now - c->pending_since < RC_CHORD_WINDOW_MS)
                suppress = held;
            else
                c->pending = 0;          /* the window passed; it travels from here on */
        } else {
            /* Let go inside the window with no partner: it was a tap, so replay what was withheld. */
            if (c->pending && now - c->pending_since < RC_CHORD_WINDOW_MS) {
                c->replay = c->withheld;
                c->replay_until = now + RC_CHORD_REPLAY_MS;
            }
            c->pending = 0;
        }
    }

    c->withheld = suppress;

    result = buttons & ~suppress;
    if (c->replay != 0u) {
        if (now < c->replay_until)
            result |= c->replay;
        else
            c->replay = 0u;
    }
    return result;
}
