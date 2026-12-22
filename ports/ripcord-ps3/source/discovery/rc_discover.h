/*
 * ripcord-ps3 - find a console on the LAN, from the console.
 *
 * libripcord builds the SRCH probe and parses the reply (halyard_discovery.h); this file supplies the
 * sockets, the broadcast address and the deadline. It also reports two platform socket questions
 * separately from whether discovery worked: whether bind() to port 0 is accepted, and whether sin_len
 * has to be set.
 */
#ifndef RC_DISCOVER_H
#define RC_DISCOVER_H

#include <stddef.h>

#include "halyard_discovery.h"

#ifdef __cplusplus
extern "C" {
#endif

#define RC_DISCOVER_MAX 4

typedef struct {
    /* Whether sin_len has to be set: the same SRCH probe is broadcast once with the field zeroed and
     * once with it set. libripcord leaves it unset. */
    int  sinlen_zero_send_ok;   /* sendto() succeeded with sin_len left at 0 */
    int  sinlen_set_send_ok;    /* sendto() succeeded with sin_len = sizeof  */

    int  bind_port0_ok;      /* 1 if bind() to port 0 was accepted - the [X] this probe tests   */
    int  bind_errno;         /* what it said if it was not                                  */
    int  socket_ok;          /* the socket was created and broadcast was enabled            */
    int  probes_sent;        /* SRCH datagrams put on the wire                              */
    int  datagrams_rx;       /* anything at all came back                                   */
    int  parsed;             /* how many were recognisable SRCH responses                   */
    halyard_discovered_console console[RC_DISCOVER_MAX];
} rc_discover_result;

/*
 * Broadcasts SRCH for `timeout_ms` and collects what answers. Returns the number of consoles found.
 * `out` is filled either way.
 */
int rc_discover(unsigned timeout_ms, rc_discover_result *out);

/*
 * The same without blocking, for a caller with a screen to keep drawing.
 *
 * rc_discover_open sends the probes and returns a socket, or -1. rc_discover_pump takes whatever has
 * arrived since the last call, without waiting, and returns the running count. rc_discover_close ends
 * it. `out` is filled progressively and belongs to the caller for the whole exchange.
 */
int  rc_discover_open(rc_discover_result *out);
int  rc_discover_pump(int sock, rc_discover_result *out, int found);
void rc_discover_close(int sock);

#ifdef __cplusplus
}
#endif

#endif /* RC_DISCOVER_H */
