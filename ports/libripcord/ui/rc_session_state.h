/*
 * ripcord - what the client is doing, and what went wrong, in a form any front end can render.
 *
 * A phase and three strings, with no front end's types: `headline` says what is happening, `detail`
 * says why, and `hint` says what the person in front of it can do. A failure should carry a useful hint.
 */
#ifndef RC_SESSION_STATE_H
#define RC_SESSION_STATE_H

#include <stdint.h>

typedef enum {
    RC_PHASE_IDLE = 0,
    RC_PHASE_DISCOVERING,
    RC_PHASE_WAKING,
    RC_PHASE_PAIRING,
    RC_PHASE_CONNECTING,
    RC_PHASE_STREAMING,
    RC_PHASE_ENDED,          /* the session finished the way it was asked to */
    RC_PHASE_FAILED
} rc_phase;

#define RC_SESSION_HEADLINE_MAX 48
#define RC_SESSION_DETAIL_MAX   96
#define RC_SESSION_HINT_MAX     96

typedef struct {
    rc_phase phase;
    char     headline[RC_SESSION_HEADLINE_MAX];
    char     detail[RC_SESSION_DETAIL_MAX];
    char     hint[RC_SESSION_HINT_MAX];

    /* When the phase last changed, so a front end can tell a slow step from a stuck one. */
    uint64_t changed_ms;

    /* Bumped on every change, so a renderer can redraw only when there is something new. */
    unsigned revision;
} rc_session_state;

void rc_session_state_reset(rc_session_state *state);

/*
 * Sets the phase and its three strings. `detail` and `hint` may be NULL, which clears them.
 *
 * Writing the same phase and strings again is not a change and does not move the revision, so a caller
 * may set the state unconditionally in a loop.
 */
void rc_session_set(rc_session_state *state, rc_phase phase,
                    const char *headline, const char *detail, const char *hint);

/* rc_session_set with no detail and no hint. */
void rc_session_progress(rc_session_state *state, rc_phase phase, const char *headline);

/* Sets RC_PHASE_FAILED. A failure should always carry a hint. */
void rc_session_fail(rc_session_state *state, const char *headline, const char *detail,
                     const char *hint);

int rc_session_is_error(const rc_session_state *state);
const char *rc_phase_name(rc_phase phase);

#endif /* RC_SESSION_STATE_H */
