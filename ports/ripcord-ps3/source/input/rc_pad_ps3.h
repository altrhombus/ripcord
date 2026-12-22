/*
 * ripcord-ps3 - the DualShock 3, mapped to the wire's controller state.
 *
 * Only the mapping lives here; packets, history, sealing and encryption are libripcord's. The pad's
 * stick clicks and pressure-sensitive shoulders are carried. Its PS button never reaches an
 * application, so HALYARD_PAD_PS is never set from here.
 */
#ifndef RC_PAD_PS3_H
#define RC_PAD_PS3_H

#include "halyard_input.h"

/* Opens the pad subsystem. Returns 0 if it refuses; the session then runs without input. */
int rc_pad_open(void);

/*
 * Reads whichever port has a pad on it into `out`. Returns 1 when a pad answered, 0 when none is
 * connected. On 0 the caller should send nothing, not a neutral state.
 */
int rc_pad_read(halyard_input_state *out);

/* Whether a pad is present, how many polls answered, how many of those carried new data, and how many
 * times presence changed. */
void rc_pad_stats(int *connected, unsigned *reads, unsigned *fresh, unsigned *changes);

/*
 * Whether a shoulder has ever reported a level that is neither off nor fully on, which is the only
 * evidence that pressure sensitivity was granted.
 */
int rc_pad_analog_triggers_seen(void);

/*
 * How many times the in-session menu's chord (SELECT and START together) has been completed. The
 * caller watches for a change. Chord buttons are withheld briefly so they do not reach the console on
 * the way; see rc_chord.h.
 */
unsigned rc_pad_chord_edges(void);

void rc_pad_close(void);

#endif /* RC_PAD_PS3_H */
