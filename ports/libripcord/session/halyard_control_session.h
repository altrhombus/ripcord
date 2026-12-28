/*
 * libripcord - the control-plane session, as a reusable object.
 *
 * Runs arm -> /sess/init -> /sess/ctrl -> the persistent binary channel, so a connect flow
 * (ports/libripcord/client, or a port's own) can run the sequence and keep servicing it into the
 * stream plane.
 *
 * Single-threaded and non-blocking: the socket is non-blocking once connected, and service() does at
 * most one unit of work per call. Keep calling it during the UDP stream work: a console that gets no
 * answer to HEARTBEAT_REQ resets the session about 15-30 s in.
 *
 * The counter: the control-field cipher runs one counter per connection, not per field or message
 * type. The five /sess/ctrl headers consume 0-4 (halyard_sess_fields.h), and anything encrypted later
 * on the same connection continues from `next_counter` below. Restarting it reuses an IV. Take the
 * value from the session; never hardcode one.
 */
#ifndef HALYARD_CONTROL_SESSION_H
#define HALYARD_CONTROL_SESSION_H

#include "../halyard/halyard_v1.h"
#include "halyard_pairing_file.h"

#include <stddef.h>
#include <stdint.h>

#define HALYARD_CONTROL_SESSION_BUFFER 4096

/*
 * How much of a frame's payload service() will decrypt for the caller. A larger payload still advances
 * the counter, and arrives with plaintext_length 0.
 */
#define HALYARD_CONTROL_PLAINTEXT_MAX 256

/* How many parsed frames of history the resync diagnostic keeps - see `recent` below. */
#define HALYARD_CONTROL_RECENT 4

/*
 * The byte pipe: what the control session asks of the transport underneath it.
 *
 * A LAN console serves /sess/init, /sess/ctrl and the binary frames on TCP 9295. A console reached
 * through the cloud rendezvous serves them over the UDP 9303 association (halyard_dgram_channel.h) and
 * refuses 9295 with a generic 403. HTTP, the frame format and the counters are the same on both.
 *
 *   open      one request connection; /sess/init and /sess/ctrl each get a fresh one. Returns a handle
 *             >= 0 (for TCP the socket, for the datagram pipe the UDP socket a host can wait on), or
 *             -1. May block, bounded by the transport's own deadline.
 *   send_all  every byte: 0 on success, -1 on failure.
 *   recv      must not block: > 0 bytes read into `buffer`; 0 nothing available right now; -1 an error;
 *             -2 the peer closed the connection.
 *   close     ends the connection. `polite` is 0 for /sess/init, which the console closes itself, and 1
 *             otherwise. On datagrams a polite close must say so on the wire: a console never told
 *             keeps the session live and refuses further cloud sessions until it is rebooted.
 *   name      for log lines only ("TCP", "datagram").
 */
typedef struct {
    const char *name;
    int (*open)(void *ctx, const char *host, unsigned short port);
    int (*send_all)(void *ctx, int handle, const uint8_t *data, size_t length);
    long (*recv)(void *ctx, int handle, uint8_t *buffer, size_t capacity);
    void (*close)(void *ctx, int handle, int polite);
    void *ctx;
} halyard_control_pipe;

/* TCP to the console, the LAN default and the hardware-validated path. `ctx` is unused (NULL). */
extern const halyard_control_pipe halyard_control_pipe_tcp;

/*
 * How to open, beyond the pairing record. A zeroed struct, or NULL, is halyard_control_session_open():
 * TCP 9295, the arm probe first, RP-ConPath 1, the record's host as the Host header, and "RP-Version"
 * on /sess/init.
 *
 * The datagram route sets four of them:
 *
 *   skip_arm_probe       1 on the rendezvous route: the probe arms the TCP listener, which that route
 *                        does not use.
 *   connection_path      RP-ConPath: 1 LOCAL, 3 RENDEZVOUS ([W] both seen on the wire; 2 unclaimed). The
 *                        console runs a different A/V bring-up for each.
 *   host_header          the three-column form from halyard_dgram_host_header. A LAN console accepts
 *                        the record's host as written.
 *   init_version_header  "Rp-Version" on /sess/init for the datagram route. The TCP path sends
 *                        "RP-Version", which is hardware-validated.
 *
 * `port` lets a test run the TCP pipe against a loopback console.
 */
typedef struct {
    const halyard_control_pipe *pipe;   /* NULL: halyard_control_pipe_tcp */
    unsigned short port;                /* 0: HALYARD_CONTROL_ARM_PORT (9295) */
    int skip_arm_probe;
    int connection_path;                /* 0: 1 */
    const char *host_header;            /* NULL: record->host */
    const char *init_version_header;    /* NULL: "RP-Version" */
} halyard_control_open_options;

/* What service() observed on this call. */
typedef enum {
    HALYARD_CONTROL_EVENT_NONE = 0,     /* nothing happened; the common case, call again */
    HALYARD_CONTROL_EVENT_MESSAGE,      /* a frame arrived; type/payload are set */
    HALYARD_CONTROL_EVENT_SESSION_READY,/* SESSION_ID seen - the console is willing to stream */
    HALYARD_CONTROL_EVENT_CLOSED,       /* the console closed the connection */
    HALYARD_CONTROL_EVENT_ERROR         /* socket or protocol error; the session is unusable */
} halyard_control_event_kind;

/* The longest session id kept. A PS4's is 74 characters. */
#define HALYARD_CONTROL_SESSION_ID_MAX 128

/* RP-Server-Type of a PS4 that is not a Pro [W]; a Pro answered 1 and a PS5 2. */
#define HALYARD_SERVER_TYPE_PS4 0

typedef struct {
    halyard_control_event_kind kind;
    unsigned type;                 /* the frame's message type, for MESSAGE/SESSION_READY */
    const uint8_t *payload;        /* points into the session's buffer; valid until the next service() */
    size_t payload_length;

    /*
     * The payload decrypted, for frames that carry one. Points into the session; same lifetime as
     * `payload`. Zero-length when there was nothing to decrypt, the payload was larger than
     * HALYARD_CONTROL_PLAINTEXT_MAX, or the field cipher is not established.
     */
    const uint8_t *plaintext;
    size_t plaintext_length;
    uint64_t counter;              /* the console-direction counter this frame was decrypted at */
} halyard_control_event;

typedef struct {
    int sock;                      /* the /sess/ctrl connection, non-blocking, kept open */
    halyard_control_field ctrl;    /* the field/streaminfo cipher for this connection */
    uint64_t next_counter;         /* the next unused cipher counter - see the header note */

    /* The console's direction has its own counter (HALYARD_SESS_COUNTER_CONSOLE_START). */
    uint64_t recv_counter;
    uint8_t recv_plain[HALYARD_CONTROL_PLAINTEXT_MAX];

    int session_ready;

    /*
     * Heartbeat replies that failed to send. A console that stops hearing replies closes the session
     * about 37 s later.
     */
    long heartbeat_send_failures;

    /* Receive activity, to tell "the console sent nothing" from "we failed to read it". */
    long recv_calls;
    long recv_bytes;
    long recv_would_block;

    /* Control-frame resynchronisations, and how many bytes they discarded. Should be zero. */
    long resyncs;
    long resync_discarded;             /* set once SESSION_ID has been seen */

    /* The last few frames parsed, newest at index 0, so a resync can name what preceded it. */
    struct {
        unsigned type;
        size_t payload_length;         /* as declared by the header */
        size_t consumed;               /* header + declared payload - what we actually advanced by */
    } recent[HALYARD_CONTROL_RECENT];
    int recent_count;
    uint8_t buffer[HALYARD_CONTROL_SESSION_BUFFER];
    size_t buffered;

    /* The transport `sock` belongs to (halyard_control_pipe). Set by open; NULL reads as TCP. Kept
     * last so the fields above keep their offsets. */
    const halyard_control_pipe *pipe;

    /* The id SESSION_ID carried, 0 long when none was read: the stream request's session key. */
    uint8_t session_id[HALYARD_CONTROL_SESSION_ID_MAX];
    size_t session_id_length;

    /* RP-Server-Type from the /sess/ctrl answer (spec sec2.1). `server_type` means nothing until
     * `server_type_read` is set: the header may be absent or not read. */
    int server_type_read;
    int server_type;
} halyard_control_session;

/*
 * Runs arm -> /sess/init -> /sess/ctrl and leaves the binary channel open and ready to service().
 * Returns 1 on success, 0 on failure (having logged where it stopped). On failure nothing is left open.
 *
 * On success `ctrl` is initialised from the console's RP-Nonce and the record's companion, and
 * `next_counter` is positioned after the five /sess/ctrl fields.
 */
int halyard_control_session_open(const halyard_pairing_record *record, halyard_control_session *out);

/*
 * halyard_control_session_open over a chosen pipe and with the route's request differences - see
 * halyard_control_open_options. NULL options is halyard_control_session_open exactly. The pipe must
 * outlive the session.
 */
int halyard_control_session_open_with(const halyard_pairing_record *record,
                                      const halyard_control_open_options *options,
                                      halyard_control_session *out);

/*
 * One non-blocking step. Answers HEARTBEAT_REQ automatically and reports anything else through
 * `out_event`. Returns 1 if the session is still healthy, 0 if it has ended; out_event then says
 * whether that was a clean close or an error.
 *
 * Call it in the main loop, including during the UDP stream work.
 */
int halyard_control_session_service(halyard_control_session *session, halyard_control_event *out_event);

/*
 * Answers the sign-in prompt: encrypts `pin` as a control field and sends it as TYPE_LOGIN_SUBMIT.
 *
 * A console whose account is locked sends TYPE_LOGIN_PROMPT and drops every stream handshake until
 * this is answered: the session stays healthy and never reaches SESSION_ID.
 *
 * The counter is taken from the session and advanced on every call, retries included, so no IV is
 * reused. Start watching for the answer before submitting: TYPE_LOGIN carries the verdict, SESSION_ID
 * means success, and on a LAN the console replies in milliseconds.
 *
 * `pin` is ASCII digits. Returns 1 if the frame was sent, 0 on a bad passcode, a session without
 * established control crypto, or a send failure.
 */
int halyard_control_session_submit_login(halyard_control_session *session,
                                         const char *pin, size_t pin_length);

/* Sends a binary control frame. Returns 1 on success, 0 on failure. */
int halyard_control_session_send(halyard_control_session *session, unsigned type,
                                 const uint8_t *payload, size_t payload_length);

/*
 * Sends a frame whose payload is a control field: `plaintext` encrypted at the session's next counter,
 * which is taken and advanced here. The rendezvous route's PROBE_REPORT uses it. At most
 * HALYARD_CONTROL_PLAINTEXT_MAX bytes. Returns 1 if the frame was sent.
 */
int halyard_control_session_send_field(halyard_control_session *session, unsigned type,
                                       const uint8_t *plaintext, size_t length);

/* Closes the connection and wipes the key material. Safe on an already-closed session. */
void halyard_control_session_close(halyard_control_session *session);

#endif /* HALYARD_CONTROL_SESSION_H */
