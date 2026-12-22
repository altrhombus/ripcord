/*
 * ripcord-ps3 - the two-button chord, as a pure state machine.
 *
 * SELECT+START opens the in-session menu without leaking either button to the console. A press of
 * either chord button is withheld briefly while its partner is waited for. If the partner comes, the
 * pair is swallowed and the chord fires. If not, the withheld press is released late, and a lone tap is
 * replayed briefly so it still reaches the console.
 *
 * Plain C over a mask and a clock: driven by rc_pad on hardware and by tests/chord_test.c on the host.
 */
#ifndef RC_CHORD_H
#define RC_CHORD_H

#include <stdint.h>

/* How long a lone chord button is withheld while its partner is awaited. */
#define RC_CHORD_WINDOW_MS 250u

/* How long a tap released inside the window is replayed for, so the console still sees it. */
#define RC_CHORD_REPLAY_MS 120u

typedef struct {
    int      held;          /* both chord buttons were down last step                             */
    int      latched;       /* the chord fired and is swallowing both buttons until both are up   */
    int      pending;       /* a lone chord button is being withheld, awaiting its partner        */
    uint64_t pending_since; /* when that lone button was first seen - only meaningful if `pending` */
    uint32_t withheld;      /* what was suppressed last step, so a tap knows what to replay        */
    uint32_t replay;        /* a tap being replayed, 0 when none is                                */
    uint64_t replay_until;  /* when the replay ends                                                */
    unsigned edges;         /* completed chords - the caller watches this for a change             */
} rc_chord;

/*
 * One step. Given the raw button mask and the current time in ms, returns the mask the console should
 * see. `chord_mask` is the two buttons that form the chord. `c` must be zero-initialised before the
 * first call. `c->edges` rises each time the chord completes.
 */
uint32_t rc_chord_apply(rc_chord *c, uint32_t chord_mask, uint32_t buttons, uint64_t now);

#endif /* RC_CHORD_H */
