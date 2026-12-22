/*
 * ripcord-ps3 - the log channel that does not need a filesystem.
 *
 * One UDP datagram per line, sent to the development machine. It works where file logging does not,
 * such as a run launched by ps3load. Fire and forget: no retry, no acknowledgement, and no call can
 * fail the program.
 */
#ifndef RC_NETLOG_H
#define RC_NETLOG_H

#include <stdint.h>

/*
 * Brings up networking and opens the datagram socket. Returns 1 on success, 0 on failure. `ip` is
 * dotted-quad; there is no name resolution. Safe to call when nothing is listening.
 */
int rc_netlog_open(const char *ip, uint16_t port);

/* Sends one line. Never fails, never blocks on anything that matters, does nothing if not open. */
void rc_netlog_write(const char *text);

/* Closes the socket and tears down networking. Safe whether or not open succeeded. */
void rc_netlog_close(void);

/* Whether the channel is open. Open does not mean a datagram was sent or arrived. */
int rc_netlog_is_open(void);

/* No send attempted. Distinct from any value sendto can return. */
#define RC_NETLOG_SEND_UNTRIED (-999L)

/*
 * What the first sendto returned: the byte count on success, negative on failure, UNTRIED if no line
 * has been written.
 */
long rc_netlog_first_send_result(void);

#endif /* RC_NETLOG_H */
