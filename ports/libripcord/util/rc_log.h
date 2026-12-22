/*
 * libripcord - logging to the screen (or a line sink), to a log file, and to a ring of recent lines.
 *
 * Shared by the core and every port's programs. No protocol or networking knowledge.
 */
#ifndef RC_LOG_H
#define RC_LOG_H

/*
 * Opens <directory containing argv0>/filename for append, first rotating it to filename.prev if it has
 * passed RC_LOG_MAX_BYTES. Falls back to RC_PROGRAM_DIR_FALLBACK/filename if argv0 does not look like a
 * path (see rc_program_dir.h).
 *
 * A failure to open is reported on screen but is not fatal: rc_log() still reaches the console. Call
 * once at startup, after the port has set up whatever stdout prints to.
 */
void rc_log_open(const char *argv0, const char *filename);

/*
 * printf to the console and, if rc_log_open() succeeded, the same bytes to the log file. Flushed after
 * every call, so it is not for a per-packet hot path.
 */
void rc_log(const char *fmt, ...) __attribute__((format(printf, 1, 2)));

/*
 * A line sink, for a host with its own logger (reached through halyard_client's `log` callback).
 *
 * With a sink set, each complete line goes to `sink` instead of stdout, without its newline and with any
 * ANSI colour sequences removed. The ring and the log file still receive every line. A line split across
 * several rc_log() calls is delivered once, when its newline arrives. `sink` NULL restores the default.
 * The sink is process-wide and single-threaded, like the rest of this module.
 */
typedef void (*rc_log_sink_fn)(void *user, const char *line);

void rc_log_set_sink(rc_log_sink_fn sink, void *user);

/* The sink's `user`, or NULL, so a caller can clear a sink only if it is still its own. */
void *rc_log_sink_user(void);

/* Closes the log file if one was opened. Safe to call even if rc_log_open() was never called or failed. */
void rc_log_close(void);

/* How large the log may get before rc_log_open rotates it. One previous generation is kept. */
#ifndef RC_LOG_MAX_BYTES
#define RC_LOG_MAX_BYTES (128u * 1024u)
#endif

/*
 * A ring of recent lines, so the 3DS's bottom screen can be given to an overlay and redrawn afterwards.
 *
 * 30 lines is one bottom-screen page at the console's 8x8 font (40 columns by 30 rows). A line longer
 * than RC_LOG_RING_COLUMNS - 1 characters is truncated in the ring. The ring is a view: every line still
 * goes to the log file.
 */
#define RC_LOG_RING_LINES 30
#define RC_LOG_RING_COLUMNS 64

/* Clears the console and reprints the ring, oldest first. */
void rc_log_replay(void);

#endif /* RC_LOG_H */
