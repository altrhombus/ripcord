/*
 * libripcord - a minimal TCP client.
 *
 * Plain BSD sockets, for the control channel's connection to a console's port 9295
 * (docs/protocol/ps5-local-discovery.md). The port brings the platform's network stack up before any
 * call here. Deadlines read the clock and sleep through the platform seam (rc_time_ms, rc_sleep_ms).
 */
#ifndef RC_TCP_H
#define RC_TCP_H

#include <stddef.h>
#include <sys/types.h>

/* Opens a TCP connection to host:port and returns it as a blocking socket, or -1 on failure. `host`
 * must be a dotted-quad IPv4 address; there is no name resolution. Bounded: equivalent to
 * rc_tcp_connect_timeout(host, port, RC_TCP_CONNECT_TIMEOUT_MS). */
int rc_tcp_connect(const char *host, unsigned short port);

/* The default connect deadline, in milliseconds. */
#ifndef RC_TCP_CONNECT_TIMEOUT_MS
#define RC_TCP_CONNECT_TIMEOUT_MS 4000u
#endif

/*
 * As rc_tcp_connect, with an explicit deadline in milliseconds (0 takes RC_TCP_CONNECT_TIMEOUT_MS).
 *
 * The connect runs on a non-blocking socket and is awaited with select(); the socket is switched back
 * to blocking before it is returned. [X] select() has not been run on the 3DS or the Vita; both SDKs
 * declare it.
 */
int rc_tcp_connect_timeout(const char *host, unsigned short port, unsigned timeout_ms);

/* Sends the entire buffer, looping over short writes and retrying on EAGAIN/EWOULDBLOCK up to a
 * 5-second bound. Returns 0 on success, -1 on error, a closed connection, or exceeding that bound. */
int rc_tcp_send_all(int sock, const void *data, size_t length);

/* Reads up to buf_size bytes. Returns the number of bytes read (0 means the peer closed the
 * connection), or -1 on error. Blocks according to the socket's own receive-timeout setting, if any. */
ssize_t rc_tcp_recv(int sock, void *buf, size_t buf_size);

/*
 * Puts a socket into non-blocking mode, portably: fcntl(O_NONBLOCK) where it works, SO_NBIO on the PS3,
 * where fcntl reports success and leaves the socket blocking. Always use this instead of fcntl: a socket
 * left blocking hangs every poll loop in the core.
 *
 * Returns 1 on success, 0 if neither mechanism was available or accepted.
 */
int rc_socket_set_nonblocking(int sock);

#endif /* RC_TCP_H */
