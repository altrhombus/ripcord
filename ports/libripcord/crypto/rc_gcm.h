/*
 * libripcord - AES-128-GMAC (NIST SP 800-38D), the authentication-only half of GCM.
 *
 * GHASH, the GHASH-based J0 derivation for a non-96-bit IV, and the single-block tag. There is no GCM
 * encrypt or decrypt path: the protocol computes the tag over AAD with an empty message, and encrypts
 * the payload separately with little-endian-counter AES-CTR (rc_aes128_ctr).
 *
 * Only the non-96-bit IV path is implemented, because this protocol's IV is always 16 bytes. A 12-byte
 * IV would not match the result standard GCM defines for that length.
 *
 * Checked against the `gmac` lines of tests/vectors/stream-crypto.kat.
 */
#ifndef RC_GCM_H
#define RC_GCM_H

#include <stddef.h>
#include <stdint.h>

#include "rc_crypto.h"

/*
 * A GMAC key with its GHASH multiplication tables built. The tables cost about 4.6 KB to build, so
 * build them once per key, not per packet.
 *
 * Do not put one on the stack in the 3DS build: it is over the 8 KB frame limit the build enforces.
 */
typedef struct {
    rc_aes128 aes;
    uint8_t h[16];
    uint32_t table[256][4];   /* table[b] = b * H, big-endian words, with b's MSB as the x^0 coefficient */
    uint16_t reduce[256];     /* the reduction produced by shifting byte 15 out, bytes 0..1 only */
    uint8_t key[16];
    int ready;
} rc_gmac_key;

/* Derives H from `key` and builds the tables. Call it when the key rotates, never per packet. */
void rc_gmac_key_init(rc_gmac_key *gk, const uint8_t key[16]);

/* 1 if `gk` is already prepared for exactly this key, so a caller can skip a rebuild. */
int rc_gmac_key_matches(const rc_gmac_key *gk, const uint8_t key[16]);

/*
 * Computes the 16-byte GMAC tag over `aad` under a prepared key and `iv`, with an empty message.
 * `iv_len` may be any length except 12 (see the file header). Callers needing the protocol's 4-byte
 * truncated tag take the first 4 bytes of `tag`.
 */
void rc_gmac_with_key(const rc_gmac_key *gk, const uint8_t *iv, size_t iv_len,
                      const uint8_t *aad, size_t aad_len, uint8_t tag[16]);

#endif /* RC_GCM_H */
