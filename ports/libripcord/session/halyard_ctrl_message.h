/*
 * libripcord - the binary control-channel frame.
 *
 * One message on the persistent binary control channel that follows the /sess/ctrl HTTP handshake on
 * the same connection. This is the v1 control plane's frame, which carries no "RPCS" magic; the frame
 * with that magic is the v2 control plane's (docs/protocol/ps5-v2-control-plane.md, section 9).
 *
 * Wire format (all big-endian):
 *   offset 0, 4 bytes: payload length (bytes after this 8-byte header)
 *   offset 4, 2 bytes: message type
 *   offset 6, 2 bytes: reserved, always 0
 *   offset 8, N bytes: payload (control-plane-encrypted when non-empty; heartbeats carry none)
 *
 * The console drives this channel. It sends TYPE_HEARTBEAT_REQ every few seconds and disconnects the
 * whole session if the client does not answer with TYPE_HEARTBEAT_REP. Both have empty payloads.
 */
#ifndef HALYARD_CTRL_MESSAGE_H
#define HALYARD_CTRL_MESSAGE_H

#include "../halyard/halyard_v1.h"
#include "halyard_sess_fields.h"

#include <stddef.h>
#include <stdint.h>

#define HALYARD_CTRL_HEADER_SIZE 8

/* Console -> client: the account is locked; a login passcode is required before the stream can open.
 * Until this is answered with TYPE_LOGIN_SUBMIT the console silently drops every stream handshake
 * attempt. */
#define HALYARD_CTRL_TYPE_LOGIN_PROMPT   0x0004u

/* Client -> console: the entered passcode, its ASCII digits encrypted at the control-field cipher's
 * counter 5 (HALYARD_SESS_COUNTER_LOGIN_PIN_START in halyard_sess_fields.h), the sixth field-encrypt
 * on the connection after the five /sess/ctrl headers. */
#define HALYARD_CTRL_TYPE_LOGIN_SUBMIT   0x8004u

/* Console -> client: login result (a single opaque byte). Informational - TYPE_SESSION_ID is the
 * reliable "you may stream now" signal. */
#define HALYARD_CTRL_TYPE_LOGIN          0x0005u

/*
 * LOGIN's payload: the console's one-byte verdict on the passcode. **[C]** on hardware: the right
 * passcode drew 0x00 and a deliberately wrong one drew 0x01.
 */
#define HALYARD_CTRL_LOGIN_ACCEPTED      0x00u
#define HALYARD_CTRL_LOGIN_REJECTED      0x01u

/* Console -> client: session-ready. After a login this is what gates bringing the stream up. */
#define HALYARD_CTRL_TYPE_SESSION_ID     0x0033u

/*
 * Client -> console: the report sent after the bandwidth probe. Required on the rendezvous route: the
 * console answers it (TYPE_PROBE_REPORT_ACK) before it will send TYPE_STREAM_READY, and without it
 * answers SESSION_REQUEST with no key. Its payload is a control field: four big-endian uint32 slots,
 * encrypted at the session's next counter (halyard_control_session_send_field). Structure from builder
 * FUN_1020c1c0. **[X]** which measurement each slot carries: [bitrate kbps, declared MTU, 0, rtt ms]
 * is what Ripcord sends, and the console was indifferent to the values.
 */
#define HALYARD_CTRL_TYPE_PROBE_REPORT     0x000du
#define HALYARD_CTRL_PROBE_REPORT_LENGTH   16u
/* Console -> client: the 8-byte answer to PROBE_REPORT. **[X]** contents. */
#define HALYARD_CTRL_TYPE_PROBE_REPORT_ACK 0x0010u

/*
 * Console -> client: the stream service is ready for its Takion association. Empty payload.
 *
 * A LAN port must not wait for it: a LAN console answers SESSION_REQUEST without ever sending it. On
 * the rendezvous route the console sends it after the client has probed the A/V leg;
 * ports/libripcord/client waits for it there for 10 s after PROBE_REPORT, non-fatally. **[X]** what the
 * console requires before sending it is unknown, beyond PROBE_REPORT.
 */
#define HALYARD_CTRL_TYPE_STREAM_READY   0x0034u

/* Client -> console: put the console into rest mode on this disconnect (empty payload); console acks
 * with TYPE_REST_MODE_ACK. Omit to leave the console awake. */
#define HALYARD_CTRL_TYPE_REST_MODE      0x0050u
#define HALYARD_CTRL_TYPE_REST_MODE_ACK  0x8050u

#define HALYARD_CTRL_TYPE_HEARTBEAT_REQ  0x00feu
#define HALYARD_CTRL_TYPE_HEARTBEAT_REP  0x01feu

/*
 * Serialize one frame (header + payload) into buf. Returns the total bytes written
 * (HALYARD_CTRL_HEADER_SIZE + payload_length), or 0 if buf_size is too small. `payload` may be NULL iff
 * payload_length is 0 (e.g. every heartbeat).
 */
size_t halyard_ctrl_message_build(unsigned type, const uint8_t *payload, size_t payload_length,
                                  uint8_t *buf, size_t buf_size);

/*
 * Parse one frame from the front of [data, data + length). Returns the number of bytes the frame
 * occupied (header + payload) and fills *out_type, *out_payload (a pointer into data, not a copy) and
 * *out_payload_length. Returns 0 if the frame has not fully arrived: wait for more data.
 */
size_t halyard_ctrl_message_parse(const uint8_t *data, size_t length,
                                  unsigned *out_type, const uint8_t **out_payload, size_t *out_payload_length);

/*
 * Builds the TYPE_LOGIN_SUBMIT payload: the passcode's ASCII digits, encrypted as a control field at
 * `counter`. Returns the payload length, or 0 if the passcode is not digits, is longer than
 * HALYARD_SESS_LOGIN_PIN_MAX, or `out` is too small.
 *
 * The caller owns the counter and must advance it on every submit, retries included: two passcodes at
 * the same counter reuse an IV. Ports should call halyard_control_session_submit_login, which does so.
 */
size_t halyard_ctrl_build_login_submit(const halyard_control_field *ctx, uint64_t counter,
                                       const char *pin, size_t pin_length,
                                       uint8_t *out, size_t out_size);

#endif /* HALYARD_CTRL_MESSAGE_H */
