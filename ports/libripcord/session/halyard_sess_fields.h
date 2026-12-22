/*
 * libripcord - the /sess/ctrl encrypted field plaintexts (spec sec 2.1).
 *
 * Each field's plaintext is built here, then sealed by the control-field cipher
 * (halyard_control_field_encrypt in ../halyard/halyard_v1.h) with the field's own counter, and
 * base64-encoded (rc_base64_encode) for the HTTP header. Field order fixes each counter:
 * RP-Auth=0, RP-Did=1, RP-OSType=2, RP-StartBitrate=3, RP-StreamingType=4.
 *
 * The counter is one running per-connection value. The login passcode submitted later on the binary
 * control channel continues it; never reset it on an established connection, or an IV is reused.
 *
 * Confidence: the registkey zero-padding, the RP-Did fixed-structure shape and the "WinX.Y" string are
 * wire-confirmed [V]. RP-StartBitrate/RP-StreamingType's little-endian 4-byte encoding is tentative
 * [X]: it appears in no verified vector, only in what the clients send.
 */
#ifndef HALYARD_SESS_FIELDS_H
#define HALYARD_SESS_FIELDS_H

#include <stddef.h>
#include <stdint.h>

#define HALYARD_SESS_COUNTER_AUTH             0u
#define HALYARD_SESS_COUNTER_DID              1u
#define HALYARD_SESS_COUNTER_OS_TYPE          2u
#define HALYARD_SESS_COUNTER_START_BITRATE    3u
#define HALYARD_SESS_COUNTER_STREAMING_TYPE   4u
#define HALYARD_SESS_COUNTER_LOGIN_PIN_START  5u

/*
 * The counter the login passcode is encrypted at: 5 for a PS5, 4 for a PS4.
 *
 * A PS5's /sess/ctrl carries five encrypted headers (RP-Auth..RP-StreamingType, counters 0-4). A PS4's
 * carries four: RP-StreamingType is not a PS4 header, it is a binary frame sent after the passcode.
 * Confirmed on hardware: a PS4 refuses the passcode at 5 and accepts it at 4.
 */
static inline uint64_t halyard_sess_login_pin_counter(int is_ps5)
{
    return is_ps5 ? HALYARD_SESS_COUNTER_LOGIN_PIN_START : HALYARD_SESS_COUNTER_STREAMING_TYPE;
}

/*
 * The console's own counter. Each direction counts independently: ours spends 0-4 on the /sess/ctrl
 * request fields, and the console's spends 0 on its /sess/ctrl response, so the next frame it encrypts
 * is 1. Only payload-carrying frames spend a counter; heartbeats and the login prompt spend nothing.
 */
#define HALYARD_SESS_COUNTER_CONSOLE_START    1u

#define HALYARD_SESS_AUTH_PLAINTEXT_SIZE 16
#define HALYARD_SESS_DID_PLAINTEXT_SIZE 32

/* RP-Auth plaintext: the raw registration key (up to 16 bytes; the real key is always 8) zero-padded to
 * 16 bytes. */
void halyard_sess_field_auth_plaintext(const uint8_t *registration_key, size_t registration_key_length,
                                       uint8_t out[HALYARD_SESS_AUTH_PLAINTEXT_SIZE]);

/*
 * RP-Did plaintext: a fixed 32-byte structure, not length-prefixed. A 10-byte marker prefix, then up to
 * 16 identifying bytes supplied by the caller (a device id), then 6 zero bytes. The console treats the
 * middle as an opaque client id.
 */
void halyard_sess_field_did_plaintext(const uint8_t *device_id, size_t device_id_length,
                                      uint8_t out[HALYARD_SESS_DID_PLAINTEXT_SIZE]);

/*
 * RP-OSType plaintext: the ASCII string "Win{major}.{minor}" with a trailing NUL, e.g. major=10,
 * minor=0 gives "Win10.0\0" (8 bytes). Returns the plaintext length (including the trailing NUL), or 0
 * if buf_size is too small.
 *
 * **[V]** The console validates both this field and the plaintext `User-Agent: remoteplay Windows`
 * header: a value it does not recognise is rejected and the session does not open. Do not change "Win".
 */
size_t halyard_sess_field_os_type_plaintext(int major, int minor, char *buf, size_t buf_size);

/* RP-StartBitrate / RP-StreamingType plaintext: a 4-byte little-endian integer - see the [X] note above. */
void halyard_sess_field_int32le_plaintext(int32_t value, uint8_t out[4]);

/*
 * A bound this core sets, not one the protocol states: the plaintext is just the digits, and nothing in
 * the wire format caps their number. If a console asks for more, raise it here.
 */
#define HALYARD_SESS_LOGIN_PIN_MAX 32u

/* The login passcode plaintext: its digits as ASCII characters, nothing more (e.g. "1234" -> 31 32 33
 * 34). Returns the plaintext length (equal to pin_length), or 0 if pin contains a non-digit or
 * buf_size is too small. */
size_t halyard_sess_field_login_pin_plaintext(const char *pin, size_t pin_length, uint8_t *buf, size_t buf_size);

#endif /* HALYARD_SESS_FIELDS_H */
