/*
 * ripcord-ps3 - the session state, on the television.
 *
 * What the screen shows when there is no picture: before one arrives, and after one stops. Draws a card
 * into the overlay's bitmap, clears the back buffer behind it, queues the copy to the middle of the
 * screen and flips.
 */
#ifndef RC_STATUS_SCREEN_H
#define RC_STATUS_SCREEN_H

#include "rc_session_state.h"

/* Draws the state and flips. Call on each state change, not per frame. */
void rc_status_screen_draw(const rc_session_state *state);

/* True when this state should be drawn. False while streaming: the picture is the status. */
int rc_status_screen_wants_draw(const rc_session_state *state);

#endif /* RC_STATUS_SCREEN_H */
