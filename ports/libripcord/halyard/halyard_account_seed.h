/*
 * ripcord - the account ("web"/no-PIN) registration seed: recovering it from what the console publishes.
 *
 * Source: docs/protocol/ps5-cloud-session-api.md ("The no-PIN registration seed") and
 * ps5-remoteplay-v1-spec.md section 2.0.2.
 *
 * On the account route the console generates a 16-byte seed and delivers it, encrypted, over the account
 * service:
 *
 *   1. The client makes two ephemeral 16-byte values and sends them in the cloud `commands` call as
 *      data1 (the field-cipher key) and data2 (the field-cipher material).
 *   2. The console field-encrypts the seed under them (the control-plane field cipher, counter 0) and
 *      publishes the ciphertext as customData1 on the push channel, double-base64: the base64 of an
 *      ASCII base64 string.
 *   3. The client decodes twice and decrypts. The seed then keys /sess/rgst (see
 *      halyard_registration_derive_account_key).
 *
 * Steps 1 and 2 are cloud traffic and belong to the client's cloud tier. This file takes the 32 bytes of
 * data1/data2 and the customData1 string, and returns the seed. No sockets, no clock, no randomness:
 * generating data1/data2 is halyard_account_regist_flow.h's job.
 *
 * Status: [C] against captured pairings, [V] live on a PS5. The PS4 family is [X]: it uses the PS4
 * registration context key, and no PS4 account pairing has been run.
 */
#ifndef HALYARD_ACCOUNT_SEED_H
#define HALYARD_ACCOUNT_SEED_H

#include <stddef.h>
#include <stdint.h>

#define HALYARD_ACCOUNT_SEED_LENGTH 16

/*
 * The largest customData1 ciphertext this accepts. Observed values are 17 bytes for the 16-byte seed
 * (only the first 16 matter); the rest is headroom.
 */
#define HALYARD_ACCOUNT_SEED_MAX_CIPHERTEXT 64

/*
 * Decode customData1's double base64 to the raw ciphertext. `text` need not be NUL-terminated.
 * Returns the ciphertext length, or 0 if either layer is not valid base64 or the result does not fit.
 * Strict: embedded whitespace is rejected.
 */
size_t halyard_account_seed_decode_custom_data1(const char *text, size_t text_length,
                                                uint8_t *out, size_t out_size);

/*
 * Recover the seed from the decoded ciphertext. `is_ps5` picks the context key the console encrypted
 * under: the family's registration context key, the same one /sess/rgst uses.
 *
 * Returns 1 on success, 0 if the ciphertext is shorter than the seed. A wrong data1/data2 is not
 * detectable here: the field cipher has no tag, so it yields sixteen bytes of noise.
 */
int halyard_account_seed_recover(int is_ps5, const uint8_t data1[16], const uint8_t data2[16],
                                 const uint8_t *ciphertext, size_t ciphertext_length,
                                 uint8_t out_seed[16]);

/* Both steps at once, from the customData1 string as the push channel delivered it. Returns 1 or 0. */
int halyard_account_seed_recover_custom_data1(int is_ps5, const uint8_t data1[16], const uint8_t data2[16],
                                              const char *custom_data1, size_t custom_data1_length,
                                              uint8_t out_seed[16]);

/*
 * The console's side, for tests and a console emulation: field-encrypt `seed` under data1/data2, and
 * encode a ciphertext as the double-base64 wire value (NUL-terminated; returns its length, or 0 if
 * `out_size` is too small).
 */
void halyard_account_seed_seal(int is_ps5, const uint8_t data1[16], const uint8_t data2[16],
                               const uint8_t seed[16], uint8_t out_ciphertext[16]);
size_t halyard_account_seed_encode_custom_data1(const uint8_t *ciphertext, size_t ciphertext_length,
                                                char *out, size_t out_size);

#endif /* HALYARD_ACCOUNT_SEED_H */
