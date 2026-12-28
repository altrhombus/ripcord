/* See halyard_control_session.h. */

#include "halyard_control_session.h"

#include "../net/rc_tcp.h"
#include "../util/rc_base64.h"
#include "../util/rc_hex.h"
#include "../util/rc_log.h"
#include "halyard_control_arm.h"
#include "halyard_ctrl_message.h"
#include "halyard_sess_fields.h"
#include "halyard_sess_request.h"

#include "rc_platform.h"

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/types.h>
#include <unistd.h>

#define SESS_RESPONSE_TIMEOUT_MS 5000u

/* ---- The TCP pipe ------------------------------------------------------------------------------------ */
static int tcp_open(void *ctx, const char *host, unsigned short port)
{
    int sock;

    (void)ctx;
    sock = rc_tcp_connect(host, port);
    if (sock < 0)
        return -1;
    rc_socket_set_nonblocking(sock);
    return sock;
}

static int tcp_send_all(void *ctx, int handle, const uint8_t *data, size_t length)
{
    (void)ctx;
    return rc_tcp_send_all(handle, data, length);
}

/* >0 bytes read, 0 nothing available right now (not an error), -1 real error, -2 peer closed. */
static long tcp_recv(void *ctx, int handle, uint8_t *buffer, size_t capacity)
{
    ssize_t n;

    (void)ctx;
    n = rc_tcp_recv(handle, buffer, capacity);
    if (n < 0) {
        if (errno == EAGAIN || errno == EWOULDBLOCK)
            return 0;
        return -1;
    }
    if (n == 0)
        return -2;
    return (long)n;
}

static void tcp_close(void *ctx, int handle, int polite)
{
    (void)ctx;
    (void)polite;
    close(handle);
}

const halyard_control_pipe halyard_control_pipe_tcp = {
    "TCP", tcp_open, tcp_send_all, tcp_recv, tcp_close, NULL
};

static const halyard_control_pipe *pipe_of(const halyard_control_session *s)
{
    return s->pipe != NULL ? s->pipe : &halyard_control_pipe_tcp;
}

static void pipe_close(halyard_control_session *s, int polite)
{
    const halyard_control_pipe *p = pipe_of(s);

    p->close(p->ctx, s->sock, polite);
}

static void buffer_consume(halyard_control_session *s, size_t n)
{
    memmove(s->buffer, s->buffer + n, s->buffered - n);
    s->buffered -= n;
}

/* >0 bytes read, 0 nothing available right now (not an error), -1 real error, -2 peer closed. */
static int buffer_fill(halyard_control_session *s)
{
    long n;

    if (s->buffered >= sizeof(s->buffer))
        return -1; /* no legitimate response or frame is this large - treat it as a protocol error */

    s->recv_calls++;
    {
        const halyard_control_pipe *p = pipe_of(s);

        n = p->recv(p->ctx, s->sock, s->buffer + s->buffered, sizeof(s->buffer) - s->buffered);
    }
    if (n == 0) {
        s->recv_would_block++;
        return 0;
    }
    if (n < 0)
        return n == -2 ? -2 : -1;
    s->buffered += (size_t)n;
    s->recv_bytes += n;
    return (int)n;
}

/*
 * Polls until a complete /sess response has arrived, bounded by SESS_RESPONSE_TIMEOUT_MS of no progress.
 * Returns bytes consumed, or 0 on close/error/timeout. The caller must read any headers it needs out of
 * s->buffer BEFORE consuming, which invalidates them.
 */
static size_t wait_for_response(halyard_control_session *s, halyard_sess_response *out)
{
    uint64_t start_ms = rc_time_ms();

    for (;;) {
        size_t consumed = halyard_sess_response_parse((const char *)s->buffer, s->buffered, out);
        int filled;

        if (consumed > 0)
            return consumed;

        filled = buffer_fill(s);
        if (filled < 0) {
            rc_log("\x1b[31mFAIL\x1b[0m connection closed or errored while waiting for a response\n");
            return 0;
        }
        if (filled == 0) {
            if (rc_time_ms() - start_ms > SESS_RESPONSE_TIMEOUT_MS) {
                rc_log("\x1b[31mFAIL\x1b[0m timed out waiting for a response\n");
                return 0;
            }
            rc_sleep_ms(20); /* 20 ms - the console answers at human timescale, not packet-rate */
        }
    }
}

/*
 * The console does not hold TCP 9295 open continuously; a 4-byte UDP probe opens it briefly. Best-effort:
 * sending the probe is what arms it, so a lost reply is not fatal. One probe covers both the /sess/init
 * and /sess/ctrl connections.
 */
static void arm_control_listener(const char *host, int is_ps5)
{
    if (halyard_control_arm_probe(host, is_ps5))
        rc_log("control listener armed (got %s)\n", is_ps5 ? "RES3" : "RES2");
}

/*
 * The id in a SESSION_ID payload: a length byte, then that many printable characters. It is self-evident,
 * so when the expected counter does not yield one the nearby counters are tried [X].
 */
static void read_session_id(halyard_control_session *s, const uint8_t *payload, size_t payload_length,
                            uint64_t expected)
{
    uint8_t plain[1 + HALYARD_CONTROL_SESSION_ID_MAX];
    int attempt;

    s->session_id_length = 0;
    if (payload == NULL || payload_length < 2u || payload_length > sizeof(plain))
        return;

    for (attempt = -1; attempt < 16; attempt++) {
        uint64_t counter = attempt < 0 ? expected : (uint64_t)attempt;
        size_t i;

        halyard_control_field_decrypt(&s->ctrl, counter, payload, plain, payload_length);
        if ((size_t)plain[0] != payload_length - 1u)
            continue;
        for (i = 1; i < payload_length; i++) {
            if (plain[i] < 0x21u || plain[i] > 0x7eu)
                break;
        }
        if (i == payload_length) {
            memcpy(s->session_id, plain + 1, payload_length - 1u);
            s->session_id_length = payload_length - 1u;
            break;
        }
    }
    memset(plain, 0, sizeof(plain));
}

/* RP-Server-Type: 16 bytes under the field cipher at the console's counter 0, the first the type and the
 * rest zero. Anything else is not read. */
static void read_server_type(halyard_control_session *s, const halyard_sess_response *resp)
{
    char b64[64];
    uint8_t sealed[16];
    uint8_t plain[16];
    size_t i;

    s->server_type_read = 0;
    if (!halyard_sess_response_header((const char *)s->buffer, resp, "RP-Server-Type", b64, sizeof(b64)))
        return;
    if (rc_base64_decode(b64, strlen(b64), sealed, sizeof(sealed)) != sizeof(sealed))
        return;
    halyard_control_field_decrypt(&s->ctrl, 0u, sealed, plain, sizeof(plain));
    for (i = 1; i < sizeof(plain); i++) {
        if (plain[i] != 0u)
            return;
    }
    s->server_type = plain[0];
    s->server_type_read = 1;
}

/* /sess/init: presents RP-Registkey in plaintext, returns the console's RP-Nonce. 1 on success. */
static int run_sess_init(halyard_control_session *s, const halyard_pairing_record *rec,
                         const halyard_control_open_options *o, uint8_t out_nonce[HALYARD_KEY_LENGTH])
{
    halyard_sess_request req;
    halyard_sess_response resp;
    char buf[1024];
    char regist_hex[RC_HEX_ENCODED_SIZE(HALYARD_PAIRING_REGISTKEY_MAX)];
    char nonce_b64[64];
    size_t n;
    int ok = 0;

    s->sock = pipe_of(s)->open(pipe_of(s)->ctx, rec->host, o->port);
    if (s->sock < 0) {
        rc_log("\x1b[31mFAIL\x1b[0m %s connect for /sess/init failed: %d\n", pipe_of(s)->name, errno);
        s->sock = -1;
        return 0;
    }

    rc_hex_encode(rec->registkey, rec->registkey_length, regist_hex);
    halyard_sess_request_init(&req, "GET", halyard_sess_path(rec->is_ps5, "init"));
    halyard_sess_request_add_header(&req, "Host", o->host_header);
    halyard_sess_request_add_header(&req, "User-Agent", "remoteplay Windows");
    halyard_sess_request_add_header(&req, "Connection", "close");
    halyard_sess_request_add_header(&req, "RP-Registkey", regist_hex);
    halyard_sess_request_add_header(&req, o->init_version_header, halyard_sess_version(rec->is_ps5));

    n = halyard_sess_request_serialize(&req, buf, sizeof(buf));
    if (n == 0 || pipe_of(s)->send_all(pipe_of(s)->ctx, s->sock, (const uint8_t *)buf, n) != 0) {
        rc_log("\x1b[31mFAIL\x1b[0m could not send /sess/init\n");
        goto done;
    }

    s->buffered = 0;
    n = wait_for_response(s, &resp);
    if (n == 0) {
        rc_log("\x1b[31mFAIL\x1b[0m /sess/init: no response\n");
        goto done;
    }
    rc_log("/sess/init -> %d\n", resp.status_code);
    if (resp.status_code < 200 || resp.status_code >= 300)
        goto done;

    if (!halyard_sess_response_header((const char *)s->buffer, &resp, "RP-Nonce",
                                      nonce_b64, sizeof(nonce_b64))) {
        rc_log("\x1b[31mFAIL\x1b[0m /sess/init carried no RP-Nonce\n");
        goto done;
    }
    if (rc_base64_decode(nonce_b64, strlen(nonce_b64), out_nonce, HALYARD_KEY_LENGTH)
        != HALYARD_KEY_LENGTH) {
        rc_log("\x1b[31mFAIL\x1b[0m RP-Nonce did not decode to 16 bytes\n");
        goto done;
    }
    ok = 1;

done:
    /* /sess/init is served Connection: close. The console has already closed its end, so this is not the
     * polite close, on a datagram pipe either. */
    pipe_close(s, 0);
    s->sock = -1;
    s->buffered = 0;
    return ok;
}

/* /sess/ctrl on a fresh connection, carrying the five encrypted fields. Leaves the socket open. */
static int run_sess_ctrl(halyard_control_session *s, const halyard_pairing_record *rec,
                         const halyard_control_open_options *o)
{
    halyard_sess_request req;
    halyard_sess_response resp;
    char buf[1024];
    char conpath[12];
    size_t n;

    s->sock = pipe_of(s)->open(pipe_of(s)->ctx, rec->host, o->port);
    if (s->sock < 0) {
        rc_log("\x1b[31mFAIL\x1b[0m %s connect for /sess/ctrl failed: %d\n", pipe_of(s)->name, errno);
        s->sock = -1;
        return 0;
    }

    snprintf(conpath, sizeof(conpath), "%d", o->connection_path);
    halyard_sess_request_init(&req, "GET", halyard_sess_path(rec->is_ps5, "ctrl"));
    halyard_sess_request_add_header(&req, "Host", o->host_header);
    halyard_sess_request_add_header(&req, "User-Agent", "remoteplay Windows");
    halyard_sess_request_add_header(&req, "Connection", "keep-alive");
    halyard_sess_request_add_header(&req, "RP-Version", halyard_sess_version(rec->is_ps5));
    halyard_sess_request_add_header(&req, "RP-ControllerType", "0");
    halyard_sess_request_add_header(&req, "RP-ClientType", "11");
    halyard_sess_request_add_header(&req, "RP-ConPath", conpath);
    halyard_sess_request_add_header(&req, "RP-PadProcNo", "2");
    halyard_sess_request_add_header(&req, "RP-SupportCmd", "060000");

    /* Each header's base64 buffer must outlive serialization, so they live in this scope. */
    {
        char auth_b64[32], did_b64[48], os_b64[32], bitrate_b64[16], streaming_b64[16];
        uint8_t plain16[16], plain32[32], plain4[4];
        char os_text[16];
        size_t os_plain_len;

        halyard_sess_field_auth_plaintext(rec->registkey, rec->registkey_length, plain16);
        halyard_control_field_encrypt(&s->ctrl, HALYARD_SESS_COUNTER_AUTH, plain16, plain16, sizeof(plain16));
        rc_base64_encode(plain16, sizeof(plain16), auth_b64, sizeof(auth_b64));
        halyard_sess_request_add_header(&req, "RP-Auth", auth_b64);

        halyard_sess_field_did_plaintext(rec->device_id, rec->device_id_length, plain32);
        halyard_control_field_encrypt(&s->ctrl, HALYARD_SESS_COUNTER_DID, plain32, plain32, sizeof(plain32));
        rc_base64_encode(plain32, sizeof(plain32), did_b64, sizeof(did_b64));
        halyard_sess_request_add_header(&req, "RP-Did", did_b64);

        os_plain_len = halyard_sess_field_os_type_plaintext(rec->os_major, rec->os_minor,
                                                           os_text, sizeof(os_text));
        halyard_control_field_encrypt(&s->ctrl, HALYARD_SESS_COUNTER_OS_TYPE,
            (const uint8_t *)os_text, (uint8_t *)os_text, os_plain_len);
        rc_base64_encode((const uint8_t *)os_text, os_plain_len, os_b64, sizeof(os_b64));
        halyard_sess_request_add_header(&req, "RP-OSType", os_b64);

        halyard_sess_field_int32le_plaintext(rec->start_bitrate, plain4);
        halyard_control_field_encrypt(&s->ctrl, HALYARD_SESS_COUNTER_START_BITRATE,
            plain4, plain4, sizeof(plain4));
        rc_base64_encode(plain4, sizeof(plain4), bitrate_b64, sizeof(bitrate_b64));
        halyard_sess_request_add_header(&req, "RP-StartBitrate", bitrate_b64);

        /*
         * RP-StreamingType is PS5-only. On PS5 the fifth /sess/ctrl header is a 4-byte StreamingType at
         * counter 4 and the login passcode is counter 5. On PS4 there are only four headers (Auth, Did,
         * OSType, StartBitrate at 0-3), the login passcode is counter 4, and the 16-byte field that would
         * have been the fifth header is sent after the passcode as a binary frame.
         */
        if (rec->is_ps5) {
            halyard_sess_field_int32le_plaintext(rec->streaming_type, plain4);
            halyard_control_field_encrypt(&s->ctrl, HALYARD_SESS_COUNTER_STREAMING_TYPE,
                plain4, plain4, sizeof(plain4));
            rc_base64_encode(plain4, sizeof(plain4), streaming_b64, sizeof(streaming_b64));
            halyard_sess_request_add_header(&req, "RP-StreamingType", streaming_b64);
        } else {
            (void)streaming_b64;
        }

        n = halyard_sess_request_serialize(&req, buf, sizeof(buf));
    }

    if (n == 0 || pipe_of(s)->send_all(pipe_of(s)->ctx, s->sock, (const uint8_t *)buf, n) != 0) {
        rc_log("\x1b[31mFAIL\x1b[0m could not send /sess/ctrl\n");
        pipe_close(s, 1);
        s->sock = -1;
        return 0;
    }

    s->buffered = 0;
    n = wait_for_response(s, &resp);
    if (n == 0) {
        rc_log("\x1b[31mFAIL\x1b[0m /sess/ctrl: no response\n");
        pipe_close(s, 1);
        s->sock = -1;
        return 0;
    }
    rc_log("/sess/ctrl -> %d\n", resp.status_code);
    if (resp.status_code < 200 || resp.status_code >= 300) {
        pipe_close(s, 1);
        s->sock = -1;
        return 0;
    }
    read_server_type(s, &resp);

    /* Whatever follows the response head is the first bytes of the binary channel. */
    buffer_consume(s, n);
    return 1;
}

int halyard_control_session_open(const halyard_pairing_record *record, halyard_control_session *out)
{
    return halyard_control_session_open_with(record, NULL, out);
}

int halyard_control_session_open_with(const halyard_pairing_record *record,
                                      const halyard_control_open_options *options,
                                      halyard_control_session *out)
{
    uint8_t nonce[HALYARD_KEY_LENGTH];
    int version_selector;
    halyard_control_open_options o;

    if (record == NULL || out == NULL)
        return 0;

    /* Every zero selects the LAN behaviour - see halyard_control_open_options. */
    memset(&o, 0, sizeof(o));
    if (options != NULL)
        o = *options;
    if (o.pipe == NULL)
        o.pipe = &halyard_control_pipe_tcp;
    if (o.port == 0)
        o.port = HALYARD_CONTROL_ARM_PORT;
    if (o.connection_path == 0)
        o.connection_path = 1;
    if (o.host_header == NULL)
        o.host_header = record->host;
    if (o.init_version_header == NULL)
        o.init_version_header = "RP-Version";

    memset(out, 0, sizeof(*out));
    out->sock = -1;
    out->pipe = o.pipe;

    if (!o.skip_arm_probe)
        arm_control_listener(record->host, record->is_ps5);

    if (!run_sess_init(out, record, &o, nonce))
        return 0;

    version_selector = record->is_ps5 ? HALYARD_VERSION_SELECTOR_PS5 : HALYARD_VERSION_SELECTOR_PS4;
    /* Codec selector 2 is the value our captures resolve to, confirmed against a real console. The full
     * RP-KeyType -> selector mapping is not derived here. */
    if (halyard_control_field_init(&out->ctrl, nonce, record->companion, 2, version_selector) != 0) {
        rc_log("\x1b[31mFAIL\x1b[0m control-field KDF failed\n");
        memset(nonce, 0, sizeof(nonce));
        return 0;
    }
    memset(nonce, 0, sizeof(nonce));

    if (!run_sess_ctrl(out, record, &o)) {
        memset(&out->ctrl, 0, sizeof(out->ctrl));
        return 0;
    }

    /* The next encrypt starts at the count of headers encrypted above: 5 on PS5, 4 on PS4. That counter
     * carries the login passcode. See the header's warning on restarting it. */
    out->next_counter = halyard_sess_login_pin_counter(record->is_ps5);
    out->recv_counter = HALYARD_SESS_COUNTER_CONSOLE_START;
    return 1;
}

int halyard_control_session_send(halyard_control_session *session, unsigned type,
                                 const uint8_t *payload, size_t payload_length)
{
    uint8_t frame[HALYARD_CTRL_HEADER_SIZE + 256];
    size_t frame_len;

    if (session == NULL || session->sock < 0)
        return 0;
    if (payload_length > sizeof(frame) - HALYARD_CTRL_HEADER_SIZE)
        return 0;

    frame_len = halyard_ctrl_message_build(type, payload, payload_length, frame, sizeof(frame));
    if (frame_len == 0)
        return 0;
    return pipe_of(session)->send_all(pipe_of(session)->ctx, session->sock, frame, frame_len) == 0;
}

int halyard_control_session_send_field(halyard_control_session *session, unsigned type,
                                       const uint8_t *plaintext, size_t length)
{
    uint8_t cipher[HALYARD_CONTROL_PLAINTEXT_MAX];
    uint64_t counter;
    int sent;

    if (session == NULL || session->sock < 0 || (plaintext == NULL && length > 0u) || length > sizeof(cipher))
        return 0;

    /* Taken and advanced together, as submit_login does: see the header on reusing a counter. */
    counter = session->next_counter++;
    halyard_control_field_encrypt(&session->ctrl, counter, plaintext, cipher, length);
    sent = halyard_control_session_send(session, type, cipher, length);
    memset(cipher, 0, sizeof(cipher));
    return sent;
}

/* Newest at index 0, oldest pushed off the end. See `recent` in the header for why this is kept. */
static void record_frame(halyard_control_session *s, unsigned type, size_t payload_length, size_t consumed)
{
    int i;

    for (i = HALYARD_CONTROL_RECENT - 1; i > 0; i--)
        s->recent[i] = s->recent[i - 1];
    s->recent[0].type = type;
    s->recent[0].payload_length = payload_length;
    s->recent[0].consumed = consumed;
    if (s->recent_count < HALYARD_CONTROL_RECENT)
        s->recent_count++;
}

/*
 * Logs a resync: the frames that preceded the junk, and the discarded bytes as hex. Call before the
 * recovered frame is recorded, so recent[0] is the frame parsed just before the junk.
 */
static void report_resync(const halyard_control_session *s, size_t discarded)
{
    size_t i;
    int k;

    rc_log("\x1b[33mctrl resync #%ld\x1b[0m discarded %u byte(s):", s->resyncs, (unsigned)discarded);
    for (i = 0; i < discarded && i < 16u; i++)
        rc_log(" %02x", s->buffer[i]);
    rc_log("%s\n", discarded > 16u ? " ..." : "");

    rc_log("  frames parsed just before, newest first:\n");
    for (k = 0; k < s->recent_count; k++) {
        rc_log("    [%d] type 0x%04x, declared payload %u, consumed %u%s\n",
               k, s->recent[k].type, (unsigned)s->recent[k].payload_length,
               (unsigned)s->recent[k].consumed,
               k == 0 ? "   <- under-consumed by 8 if the gap is constant" : "");
    }
}

int halyard_control_session_service(halyard_control_session *session, halyard_control_event *out_event)
{
    unsigned type;
    const uint8_t *payload;
    size_t payload_length;
    size_t consumed;

    if (out_event == NULL)
        return 0;
    out_event->kind = HALYARD_CONTROL_EVENT_NONE;
    out_event->type = 0;
    out_event->payload = NULL;
    out_event->payload_length = 0;

    if (session == NULL || session->sock < 0) {
        out_event->kind = HALYARD_CONTROL_EVENT_ERROR;
        return 0;
    }

    consumed = halyard_ctrl_message_parse(session->buffer, session->buffered,
                                          &type, &payload, &payload_length);

    /*
     * Resynchronise when the head of the buffer cannot be a frame. Seen on hardware: 8 bytes of junk (the
     * tail of an encrypted frame) ahead of valid heartbeat frames. Read as a header, its length is about
     * four gigabytes, and waiting for it stalls the heartbeat replies until the console drops the session
     * about 38 s later. The root cause is unknown.
     *
     * The scan looks for the frame shape the wire has: reserved bytes zero at offset 6..7, and a payload
     * length small enough to be real. That is weak evidence per byte, so each resync is logged with what
     * it discarded.
     */
    if (consumed == 0 && session->buffered >= HALYARD_CTRL_HEADER_SIZE) {
        uint32_t claimed = ((uint32_t)session->buffer[0] << 24) | ((uint32_t)session->buffer[1] << 16)
                         | ((uint32_t)session->buffer[2] << 8) | (uint32_t)session->buffer[3];

        if (claimed > HALYARD_CONTROL_SESSION_BUFFER) {
            size_t scan;

            for (scan = 1; scan + HALYARD_CTRL_HEADER_SIZE <= session->buffered; scan++) {
                uint32_t len = ((uint32_t)session->buffer[scan] << 24)
                             | ((uint32_t)session->buffer[scan + 1] << 16)
                             | ((uint32_t)session->buffer[scan + 2] << 8)
                             | (uint32_t)session->buffer[scan + 3];

                if (session->buffer[scan + 6] == 0 && session->buffer[scan + 7] == 0
                    && len <= HALYARD_CONTROL_SESSION_BUFFER) {
                    session->resyncs++;
                    session->resync_discarded += (long)scan;
                    /* Before the consume, while the junk is still in the buffer to be printed. */
                    report_resync(session, scan);
                    buffer_consume(session, scan);
                    consumed = halyard_ctrl_message_parse(session->buffer, session->buffered,
                                                          &type, &payload, &payload_length);
                    break;
                }
            }
        }
    }

    if (consumed == 0) {
        int filled = buffer_fill(session);
        if (filled == -2) {
            out_event->kind = HALYARD_CONTROL_EVENT_CLOSED;
            return 0;
        }
        if (filled == -1) {
            out_event->kind = HALYARD_CONTROL_EVENT_ERROR;
            return 0;
        }
        return 1; /* nothing complete yet - NONE */
    }

    out_event->type = type;
    out_event->payload = payload;
    out_event->payload_length = payload_length;

    /*
     * The console's counter is spent for every payload-carrying frame, whether or not it is decrypted
     * here: skipping one would shift every later frame onto the wrong counter. Empty payloads (heartbeats,
     * the login prompt) spend nothing.
     */
    out_event->counter = session->recv_counter;
    if (payload_length > 0u) {
        session->recv_counter++;

        if (payload_length <= sizeof(session->recv_plain)) {
            halyard_control_field_decrypt(&session->ctrl, out_event->counter,
                                          payload, session->recv_plain, payload_length);
            out_event->plaintext = session->recv_plain;
            out_event->plaintext_length = payload_length;
        }
    }

    /* Every frame, not just interesting ones: the under-consuming message is one that looks correctly
     * handled. */
    record_frame(session, type, payload_length, consumed);

    if (type == HALYARD_CTRL_TYPE_HEARTBEAT_REQ) {
        /* Answered here, not by the caller: an unanswered heartbeat makes the console reset the session
         * 15-30 s in. */
        if (!halyard_control_session_send(session, HALYARD_CTRL_TYPE_HEARTBEAT_REP, NULL, 0))
            session->heartbeat_send_failures++;
        out_event->kind = HALYARD_CONTROL_EVENT_MESSAGE;
    } else if (type == HALYARD_CTRL_TYPE_SESSION_ID) {
        session->session_ready = 1;
        read_session_id(session, payload, payload_length, out_event->counter);
        out_event->kind = HALYARD_CONTROL_EVENT_SESSION_READY;
    } else {
        out_event->kind = HALYARD_CONTROL_EVENT_MESSAGE;
    }

    /* The payload pointer aims into the buffer about to shift, so the caller must use it before the next
     * service() call. */
    buffer_consume(session, consumed);
    return 1;
}

int halyard_control_session_submit_login(halyard_control_session *session,
                                         const char *pin, size_t pin_length)
{
    /* Sized from the field encoding, not from an expected passcode length. */
    uint8_t plain[HALYARD_SESS_LOGIN_PIN_MAX];
    size_t plain_length;
    uint64_t counter;

    if (session == NULL || session->sock < 0 || pin == NULL)
        return 0;

    /* Take the counter and advance it together, so a retry cannot reuse one: a repeated counter is a
     * repeated IV under the same key. */
    counter = session->next_counter++;

    plain_length = halyard_ctrl_build_login_submit(&session->ctrl, counter, pin, pin_length,
                                                   plain, sizeof(plain));
    if (plain_length == 0u)
        return 0;

    {
        int sent = halyard_control_session_send(session, HALYARD_CTRL_TYPE_LOGIN_SUBMIT,
                                                plain, plain_length);
        /* The passcode was in this buffer in clear before it was encrypted in place. */
        memset(plain, 0, sizeof(plain));
        return sent;
    }
}

void halyard_control_session_close(halyard_control_session *session)
{
    if (session == NULL)
        return;
    if (session->sock >= 0) {
        pipe_close(session, 1);
        session->sock = -1;
    }
    memset(&session->ctrl, 0, sizeof(session->ctrl));
    session->buffered = 0;
    session->session_ready = 0;
    session->session_id_length = 0;
    session->server_type_read = 0;
}
