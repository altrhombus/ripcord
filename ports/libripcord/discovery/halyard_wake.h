/*
 * libripcord - the LAN wake datagram (rest mode -> awake).
 *
 * The companion to halyard_discovery.h: a console answering "HTTP/1.1 620 Server Standby" parses as
 * `is_awake == 0`, and this wakes it. The wake is purely local [V]: no cloud, no OAuth, no TLS.
 * Source: docs/protocol/ps5-local-discovery.md, "LAN wake (rest mode -> awake)".
 *
 * The sequence, all on the discovery port (9302 for PS5, 987 for PS4), never the
 * `host-request-port:997` the standby reply advertises:
 *
 *     client -> SRCH        broadcast
 *     console <- 620 Server Standby
 *     client -> WAKEUP      no reply, ever
 *     client -> SRCH        poll
 *     console <- 200 Ok     awake
 *
 * Nothing acknowledges the WAKEUP. The caller polls discovery until `is_awake` flips.
 *
 * WAKEUP lines end in bare line feeds, not CRLF, unlike SRCH. Do not make them consistent.
 *
 * The single-letter field values (client-type:vr, auth-type:R, model:w, app-type:r) are copied verbatim
 * and their meanings are not separately derived.
 */
#ifndef HALYARD_WAKE_H
#define HALYARD_WAKE_H

#include "halyard_discovery.h"

#include <stddef.h>
#include <stdint.h>

/* Decimal int32 is at most "-2147483648" - 11 characters - plus the NUL. */
#define HALYARD_WAKE_CREDENTIAL_MAX 12

/*
 * Derives `user-credential` from the registration key, as text ready to drop into the datagram.
 *
 * `registkey` is the raw key as the pairing record stores it (`record.registkey` / `registkey_length`),
 * which for a real key is 8 bytes of ASCII hex digits. The spec's derivation is
 *
 *     user-credential = int(ascii(hex_decode(RP-Registkey)), 16)
 *
 * so the bytes are read as hex text, and the result is rendered as a signed 32-bit decimal [W]. A key at
 * or above 0x80000000 rendered unsigned gives a credential the console does not recognise, and it does not
 * wake.
 *
 * Returns 1 on success, 0 on a key that is not all hex digits, a bad length, or a buffer under
 * HALYARD_WAKE_CREDENTIAL_MAX.
 */
int halyard_wake_credential(const uint8_t *registkey, size_t registkey_length,
                            char *out, size_t out_size);

/*
 * Builds the WAKEUP datagram for `profile` into `buf`, using a credential from the function above.
 * Returns the number of bytes written, or 0 if `buf` is too small.
 */
size_t halyard_wake_build_payload(const halyard_discovery_profile *profile, const char *credential,
                                  char *buf, size_t buf_size);

#endif /* HALYARD_WAKE_H */
