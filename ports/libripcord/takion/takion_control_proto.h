/*
 * libripcord - the control-plane protobuf envelope: SESSION_REQUEST and SESSION_REPLY, and the other
 * ControlMessage types the client builds or reads (DISCONNECT, STREAM_INFO, the protocol-version pair,
 * the bandwidth-probe commands, CONNECTION_QUALITY).
 *
 * Hand-written from docs/protocol/stream_control.proto and docs/protocol/bandwidth_probe.proto, which
 * are the authority for field numbers and wire types. The session pair rides the Takion reliable channel
 * (TAKION_CHANNEL_SESSION, 0x0001) after the SCTP handshake and before GMAC sealing is switched on; see
 * takion_session_negotiator.h for the sequence.
 *
 * Wire types 0 (varint), 1 (64-bit), 2 (length-delimited) and 5 (32-bit) are understood. Parsing skips
 * unknown field numbers. Groups (wire types 3/4) are rejected.
 *
 * Proto2 `required` is enforced both ways: building emits every required field, and parsing fails if
 * one is missing.
 *
 * Strings and bytes are not copied on parse. Every out-pointer points into the caller's buffer and is
 * not NUL-terminated. Copy what you need to keep before the receive buffer is reused.
 */
#ifndef TAKION_CONTROL_PROTO_H
#define TAKION_CONTROL_PROTO_H

#include <stddef.h>
#include <stdint.h>

/*
 * ControlMessage.MessageType. Only the values this port acts on are named; parsing reports the raw
 * number for anything else.
 */
#define TAKION_CONTROL_SESSION_REQUEST 0u
#define TAKION_CONTROL_SESSION_REPLY   1u
#define TAKION_CONTROL_HEARTBEAT       3u
#define TAKION_CONTROL_DISCONNECT      8u
#define TAKION_CONTROL_STREAM_INFO     13u
#define TAKION_CONTROL_STREAM_INFO_ACK 14u
#define TAKION_CONTROL_BANDWIDTH_PROBE 12u

/* The version negotiation pair. 31 is the request the client sends; 32 is what the console answers
 * with, and its payload names the version it actually chose. */
#define TAKION_CONTROL_PROTOCOL_VERSION_REQUEST 31u
#define TAKION_CONTROL_PROTOCOL_VERSION_ACK     32u
#define TAKION_CONTROL_IDR_REQUEST     25u
#define TAKION_CONTROL_CONNECTION_QUALITY 16u

/* Uncompressed SEC1 point sizes, for callers sizing buffers. See rc_ecdh.h for the curve selection. */
#define TAKION_ECDH_PUBKEY_MAX 133u
#define TAKION_ECDH_SIGNATURE_LENGTH 32u

/*
 * SESSION_REQUEST inputs. Pointer fields are borrowed for the duration of the build call only.
 *
 * `launch_spec_json` is the already-encrypted, already-base64 launch spec, not plaintext JSON
 * (halyard_control_streaminfo_crypt does the encryption). It is required: it is the only channel through
 * which the console learns the handshakeKey that authenticates the ECDH exchange (spec sec4.3/sec5.1).
 *
 * `ecdh_public_key`/`ecdh_signature` are proto2-optional and may be NULL/0 to omit them, for tests. A
 * real request carries both.
 */
typedef struct {
    uint32_t client_version;
    const char *session_key;
    size_t session_key_length;
    const char *launch_spec_json;
    size_t launch_spec_json_length;
    const uint8_t *encrypted_key;
    size_t encrypted_key_length;
    const uint8_t *ecdh_public_key;
    size_t ecdh_public_key_length;
    const uint8_t *ecdh_signature;
    size_t ecdh_signature_length;
    /* Field 7: optional, NULL omits it. */
    const uint8_t *session_id;
    size_t session_id_length;
} takion_session_request;

/*
 * SESSION_REPLY, as parsed. Every pointer aims into the buffer passed to the parser.
 *
 * `has_ecdh` is clear when the reply carried no ECDH fields, in which case the exchange cannot proceed.
 */
typedef struct {
    uint32_t server_version;
    uint32_t token;
    int encrypted_key_accepted;
    int version_accepted;
    const char *session_key;
    size_t session_key_length;
    const char *server_version_string; /* optional; NULL when absent */
    size_t server_version_string_length;
    const uint8_t *ecdh_public_key;
    size_t ecdh_public_key_length;
    const uint8_t *ecdh_signature;
    size_t ecdh_signature_length;
    int has_ecdh;
} takion_session_reply;

/*
 * Builds a complete ControlMessage{type=SESSION_REQUEST, sessionRequestPayload=...}, fields in
 * field-number order.
 *
 * Returns the number of bytes written, or 0 if `req` is incomplete (a required field is NULL) or the
 * buffer is too small.
 */
size_t takion_control_build_session_request(const takion_session_request *req,
                                            uint8_t *buf, size_t buf_size);

/*
 * Reads just the envelope's `type` field, so a receiver can dispatch before committing to a payload
 * shape. Returns 1 and sets *out_type on success, 0 if the message is malformed or carries no type.
 */
int takion_control_peek_type(const uint8_t *data, size_t length, uint32_t *out_type);

/*
 * Parses a ControlMessage{type=SESSION_REPLY, sessionReplyPayload=...} into `out_reply`.
 *
 * Returns 1 on success, 0 if the message is malformed, is not a SESSION_REPLY, carries no reply payload,
 * or omits one of that payload's five required fields. On failure `out_reply` is left indeterminate.
 */
int takion_control_parse_session_reply(const uint8_t *data, size_t length,
                                       takion_session_reply *out_reply);

/*
 * Extracts DISCONNECT's reason string. Returns 1 and points *out_reason into `data` on success. The
 * reason says why the console hung up, so log it.
 */
int takion_control_parse_disconnect(const uint8_t *data, size_t length,
                                    const char **out_reason, size_t *out_reason_length);

/*
 * Walks every field of a ControlMessage without interpreting it. Returns 1 if the whole message is
 * well-formed protobuf, 0 otherwise. For checking hand-written literals, where peeking the type is not
 * enough: field 31 length-delimited needs a two-byte tag, and a one-byte tag leaves the first field
 * readable and the rest garbage.
 */
int takion_control_validate(const uint8_t *data, size_t length);

/*
 * STREAM_INFO, as parsed. Pointers aim into the caller's buffer.
 *
 * `video_header` is the SPS/PPS parameter-set blob from the first resolution entry. The parameter sets
 * are not in the video stream itself; hand them to stream_demux_set_video_header. The console sends
 * STREAM_INFO unprompted once the session is sealed; the client only acks.
 */
typedef struct {
    uint32_t width;
    uint32_t height;
    const uint8_t *video_header;
    size_t video_header_length;
    const uint8_t *audio_header;
    size_t audio_header_length;
    int has_resolution;
} takion_stream_info;

/*
 * Parses a ControlMessage{type=STREAM_INFO, streamInfoPayload=...}. Returns 1 on success, 0 if the
 * message is malformed or is not a STREAM_INFO. A message with no resolution entry parses successfully
 * with has_resolution clear.
 */
int takion_control_parse_stream_info(const uint8_t *data, size_t length,
                                     takion_stream_info *out_info);

/*
 * Builds a bare ControlMessage carrying only `type` and no payload, the shape HEARTBEAT and the
 * acknowledgements use. Returns bytes written, or 0 if the buffer is too small.
 */
size_t takion_control_build_bare(uint32_t type, uint8_t *buf, size_t buf_size);

/*
 * Builds the DISCONNECT that ends a session. DisconnectPayload.reason is a required string, so the
 * payload is always present; a NULL or empty `reason` builds an empty reason field.
 *
 * DISCONNECT does not carry the rest bit. Resting the console is a separate frame on the binary control
 * channel (HALYARD_CTRL_TYPE_REST_MODE).
 *
 * Returns bytes written, or 0 if the buffer is too small or the reason will not fit.
 */
size_t takion_control_build_disconnect(const char *reason, uint8_t *buf, size_t buf_size);

/*
 * PROTOCOL_VERSION_REQUEST carrying the versions we are willing to speak, highest last.
 *
 * The curve the session's ECDH runs on follows the negotiated version, not the requested one, so read
 * the answer (takion_control_parse_protocol_version_ack) before generating a key.
 */
size_t takion_control_build_protocol_version_request(const uint32_t *versions, size_t version_count,
                                                     uint8_t *buf, size_t buf_size);

/*
 * Reads the version the console chose out of a PROTOCOL_VERSION_ACK. Returns 1 if the field was present.
 * When it is absent the caller falls back to the version it requested.
 */
int takion_control_parse_protocol_version_ack(const uint8_t *data, size_t length, uint32_t *out_version);

/*
 * Builds ControlMessage{type=BANDWIDTH_PROBE, bandwidthProbePayload={command=ECHO_COMMAND,
 * echoCommand={state}}}, which puts the console into echo mode and takes it back out. Send it on
 * TAKION_CHANNEL_BANDWIDTH (0x0008), not the session channel.
 *
 * Field numbers from docs/protocol/bandwidth_probe.proto: BandwidthProbePayload.command = 1 (ECHO_COMMAND
 * = 0), .echoCommand = 2, EchoCommand.state = 1. The payload hangs off ControlMessage field 14.
 * `command` is required, so it is emitted even though its value is zero.
 *
 * Returns bytes written, or 0 if the buffer is too small.
 */
size_t takion_control_build_echo_command(int enabled, uint8_t *buf, size_t buf_size);

/*
 * The two MTU legs, spec 6.4's MTU-in and MTU-out. Both go on TAKION_CHANNEL_BANDWIDTH.
 *
 * Downstream: MTU_COMMAND{id, mtuReq, num} asks the console to send `num` datagrams of `mtuReq` bytes.
 * Their arrival intact is the result; the contents are not inspected. The console's reply reports what
 * it sent, not what arrived.
 *
 * Upstream: CLIENT_MTU_COMMAND{id, mtuReq, state} puts the console into echo mode for one large packet;
 * we send it in the echo format at that size and it comes back. state=false closes the test and must be
 * sent on every exit path: nothing else takes the console out of client-MTU mode.
 *
 * Field numbers from docs/protocol/bandwidth_probe.proto: MtuCommand{id=1, mtuReq=2, num=4} under
 * BandwidthProbePayload field 3; ClientMtuCommand{id=1, mtuReq=2, state=3, mtuDown=4} under field 5.
 */
size_t takion_control_build_mtu_command(uint32_t id, uint32_t mtu_req, uint32_t num,
                                        uint8_t *buf, size_t buf_size);
/*
 * CONNECTION_QUALITY (type 16): tells the console the rate the client wants.
 *
 * Three fields inside ConnectionQualityPayload at field 17: targetBitrate (1, varint), rtt (5, double)
 * and lossPercent (7, double). The doubles are IEEE-754, written little-endian.
 *
 * [X] The units of targetBitrate are not confirmed. kbps is sent to match the launch spec's bwKbpsSent;
 * bps is equally plausible. Callers should gate this behind an opt-in.
 */
size_t takion_control_build_connection_quality(uint32_t target_bitrate_kbps,
                                               double rtt_ms, double loss_percent,
                                               uint8_t *buf, size_t buf_size);

size_t takion_control_build_client_mtu_command(uint32_t id, uint32_t mtu_req, int state,
                                               uint8_t *buf, size_t buf_size);

#endif /* TAKION_CONTROL_PROTO_H */
