/*
 * libripcord - the cryptographic primitives.
 *
 * AES-128 (encrypt direction only, which is all CFB, OFB and CTR need), SHA-256, HMAC-SHA-256, and the
 * keystream cipher modes built on them. Nothing here is PlayStation-specific; the protocol layer in
 * halyard/ sits on top.
 *
 * Self-contained: implemented from FIPS-197 and FIPS 180-4 in rc_aes.c, rc_sha256.c and rc_modes.c, with
 * no library dependency and no build switch that replaces them. -DRC_CRYPTO_MBEDTLS selects the ECDH
 * backend in rc_ecdh.c and nothing in this header. Checked by tests/vector_runner.c against the
 * known-answer vectors and the NIST SP 800-38A mode vectors.
 */
#ifndef RC_CRYPTO_H
#define RC_CRYPTO_H

#include <stddef.h>
#include <stdint.h>

#define RC_AES_BLOCK_SIZE 16
#define RC_AES128_KEY_SIZE 16
#define RC_SHA256_DIGEST_SIZE 32
#define RC_SHA256_BLOCK_SIZE 64

/* ---- AES-128, forward direction ---- */

typedef struct {
    uint32_t round_keys[44]; /* 11 round keys of 4 big-endian words */
} rc_aes128;

/* Expand a 16-byte key into the round-key schedule. Expand once per session and reuse the context. */
void rc_aes128_init(rc_aes128 *ctx, const uint8_t key[RC_AES128_KEY_SIZE]);

/* Encrypt exactly one 16-byte block. `in` and `out` may alias. */
void rc_aes128_encrypt_block(const rc_aes128 *ctx,
                             const uint8_t in[RC_AES_BLOCK_SIZE],
                             uint8_t out[RC_AES_BLOCK_SIZE]);

/* ---- SHA-256 and HMAC-SHA-256 ---- */

typedef struct {
    uint32_t state[8];
    uint64_t bit_length;
    uint8_t buffer[RC_SHA256_BLOCK_SIZE];
    size_t buffered;
} rc_sha256;

void rc_sha256_init(rc_sha256 *ctx);
void rc_sha256_update(rc_sha256 *ctx, const uint8_t *data, size_t length);
void rc_sha256_final(rc_sha256 *ctx, uint8_t digest[RC_SHA256_DIGEST_SIZE]);

void rc_sha256_hash(const uint8_t *data, size_t length, uint8_t digest[RC_SHA256_DIGEST_SIZE]);

void rc_hmac_sha256(const uint8_t *key, size_t key_length,
                    const uint8_t *message, size_t message_length,
                    uint8_t mac[RC_SHA256_DIGEST_SIZE]);

/* ---- Keystream cipher modes (NIST SP 800-38A) ---- */

/*
 * AES-128-CFB with a 128-bit feedback segment. `encrypt` selects the direction, and the two are not the
 * same operation: the feedback register always takes the ciphertext. A partial final block ends the
 * stream and does not feed forward. `in` and `out` may alias.
 */
void rc_aes128_cfb128(const uint8_t key[RC_AES128_KEY_SIZE],
                      const uint8_t iv[RC_AES_BLOCK_SIZE],
                      const uint8_t *in, uint8_t *out, size_t length,
                      int encrypt);

/* AES-128-OFB. Symmetric: encrypt and decrypt are the same call. `in` and `out` may alias. */
void rc_aes128_ofb(const uint8_t key[RC_AES128_KEY_SIZE],
                   const uint8_t iv[RC_AES_BLOCK_SIZE],
                   const uint8_t *in, uint8_t *out, size_t length);

/*
 * AES-128-CTR over a caller-supplied 16-byte initial counter block.
 *
 * `little_endian_counter` picks which way the 128-bit counter increments. Standard CTR is big-endian;
 * the PS5 A/V stream cipher increments little-endian (byte 0 first, carry upward). The wrong choice
 * corrupts every block after the first.
 */
void rc_aes128_ctr(const uint8_t key[RC_AES128_KEY_SIZE],
                   const uint8_t initial_counter[RC_AES_BLOCK_SIZE],
                   const uint8_t *in, uint8_t *out, size_t length,
                   int little_endian_counter);

#endif /* RC_CRYPTO_H */
