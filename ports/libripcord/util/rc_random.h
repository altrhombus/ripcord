/*
 * libripcord - the random-bytes seam.
 *
 * Every caller needs real entropy, and a weak source produces no symptom: the session still comes up.
 * The callers include `handshakeKey`, the 16 bytes that authenticate the ECDH exchange
 * (takion_session_negotiator.h), and the ephemeral ECDH private scalar (rc_ecdh.h).
 *
 * On device, each port implements these four functions over its platform's own generator
 * (ports/ripcord-3ds/source/util/rc_random.c, ports/ripcord-ps3/source/platform/rc_random_ps3.c).
 *
 * Off device (the host test builds) the core has no implementation, so a host program that tries to
 * generate a real key fails to link. A host test that reaches these functions defines its own
 * deterministic ones, or passes a deterministic callback to rc_ecdh; that is for known-answer vectors
 * only.
 */
#ifndef RC_RANDOM_H
#define RC_RANDOM_H

#include <stddef.h>
#include <stdint.h>

/*
 * Brings up the entropy service. Returns 1 on success, 0 on failure. A caller that gets 0 must abort
 * the connection. Call once at startup.
 */
int rc_random_init(void);

/* Tears the service down. Safe to call whether or not init succeeded. */
void rc_random_exit(void);

/*
 * Fills `out` with `length` cryptographically secure bytes. Returns 1 on success, 0 on failure, with
 * `out` zeroed. Zeros are not a usable key: check the return value.
 */
int rc_random_bytes(uint8_t *out, size_t length);

/*
 * The adaptor to pass to rc_ecdh_generate(). `ctx` is unused. Returns 0 on success and non-zero on
 * failure, matching mbedtls's f_rng convention: the inverse of the two functions above.
 */
int rc_random_rng_callback(void *ctx, uint8_t *out, size_t length);

#endif /* RC_RANDOM_H */
