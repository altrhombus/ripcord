/*
 * libripcord - the v1 Halyard control-plane crypto.
 *
 * The control-session KDF, the per-field IV derivation, and the field/streaminfo ciphers built on them
 * (docs/protocol/ps5-remoteplay-v1-spec.md section 2.1). Checked against known-answer vectors in
 * tests/vector_runner.c.
 *
 * The lookup tables live in a generated file (halyard_v1_constants.g.c, built from the committed
 * engine/data/halyard-v1-constants.json) and are the generic interoperability constants described in the
 * repository NOTICE. Per-console and per-account material (registration keys, pairing records, session
 * keys) never appears in this tree; it reaches a port as a pairing record.
 */
#ifndef HALYARD_V1_H
#define HALYARD_V1_H

#include <stddef.h>
#include <stdint.h>

#define HALYARD_KEY_LENGTH 16
#define HALYARD_MATERIAL_LENGTH 16
#define HALYARD_IV_LENGTH 16
#define HALYARD_CONTEXT_KEY_LENGTH 16

#define HALYARD_KDF_TABLE_ENTRY_COUNT 32
#define HALYARD_KDF_TABLE_ENTRY_SIZE 16
#define HALYARD_KDF_TABLE_LENGTH (HALYARD_KDF_TABLE_ENTRY_COUNT * HALYARD_KDF_TABLE_ENTRY_SIZE)

/* The console-family discriminator. It selects the KDF variant and takes part in context-key selection. */
#define HALYARD_VERSION_SELECTOR_PS4 0
#define HALYARD_VERSION_SELECTOR_PS5 1

/* ---- Bundled interoperability constants (generated; see tools/gen_constants.py) ---- */

extern const int halyard_v1_constants_bundled;
extern const int halyard_v1_has_ps4_tables;

extern const uint8_t halyard_v1_kdf_table1[HALYARD_KDF_TABLE_LENGTH];
extern const uint8_t halyard_v1_kdf_table2[HALYARD_KDF_TABLE_LENGTH];
extern const uint8_t halyard_v1_ps4_kdf_table1[HALYARD_KDF_TABLE_LENGTH];
extern const uint8_t halyard_v1_ps4_kdf_table2[HALYARD_KDF_TABLE_LENGTH];

extern const uint8_t halyard_v1_ctx_codec_in_high[HALYARD_CONTEXT_KEY_LENGTH];
extern const uint8_t halyard_v1_ctx_selector_one[HALYARD_CONTEXT_KEY_LENGTH];
extern const uint8_t halyard_v1_ctx_selector_zero[HALYARD_CONTEXT_KEY_LENGTH];
extern const uint8_t halyard_v1_ctx_fallback_zero[HALYARD_CONTEXT_KEY_LENGTH];

/*
 * The registration (PIN-pairing) tables, emitted only when gen_constants.py is given --registration.
 * Without it these link as zeros and `halyard_v1_registration_bundled` is 0, so check it before use.
 * Generic constants, covered by NOTICE like the control tables.
 */
#define HALYARD_REGISTRATION_TABLE_LENGTH   512
#define HALYARD_MATERIAL_WRAP_TABLE_LENGTH  512

extern const int halyard_v1_registration_bundled;
extern const int halyard_v1_has_ps4_registration;

/* Where the PIN selects its variant within the registration table. */
extern const int halyard_v1_selector_offset;

extern const uint8_t halyard_v1_registration_table[HALYARD_REGISTRATION_TABLE_LENGTH];
extern const uint8_t halyard_v1_material_wrap_table[HALYARD_MATERIAL_WRAP_TABLE_LENGTH];
extern const uint8_t halyard_v1_ps4_registration_table[HALYARD_REGISTRATION_TABLE_LENGTH];
extern const uint8_t halyard_v1_ps4_material_wrap_table[HALYARD_MATERIAL_WRAP_TABLE_LENGTH];

/* v2 PlayStation 5 registration-authentication key: the fixed value the console checks a v2 pairing request's
 * authentication code against (NOTICE, "Interoperability constants"). Emitted only with --registration, like the
 * tables above; the other console family's value is [X] and not bundled. Nothing in the C core reads it; it is
 * declared so the generated unit links. */
#define HALYARD_REGISTRATION_AUTH_KEY_LENGTH 16
extern const int halyard_v1_registration_auth_bundled;
extern const uint8_t halyard_v1_registration_auth_key[HALYARD_REGISTRATION_AUTH_KEY_LENGTH];

/*
 * Registration's field-cipher context key is halyard_v1_ctx_selector_one for a PS5 and
 * halyard_v1_ctx_selector_zero for a PS4, the same two the control plane uses. There is no separate
 * symbol for it.
 */

/* ---- Control-session key derivation ---- */

/*
 * Derive the control AES key and the IV material from the console's per-connect nonce (RP-Nonce) and the
 * stored per-pairing companion (RP-Key).
 *
 * The roles are not interchangeable: `key` is derived from the companion and is the AES-128 key;
 * `material` is derived from the nonce and is fed into halyard_field_iv_derive. It is not itself an IV.
 *
 * Returns 0 on success, non-zero if the requested family's tables are not bundled.
 */
int halyard_control_kdf_derive(const uint8_t nonce[HALYARD_KEY_LENGTH],
                               const uint8_t companion[HALYARD_KEY_LENGTH],
                               int version_selector,
                               uint8_t key[HALYARD_KEY_LENGTH],
                               uint8_t material[HALYARD_MATERIAL_LENGTH]);

/* ---- Per-field IV ---- */

/*
 * Select the field context key from the two negotiated selectors. The high-band codec cases (8, 9) are
 * checked first and win regardless of the version selector. Returns a pointer to one of the 16-byte
 * bundled constants; never NULL.
 */
const uint8_t *halyard_field_context_key(int codec_selector, int version_selector);

/*
 * IV = HMAC-SHA256(context_key, material || big-endian uint64 counter)[0:16].
 *
 * The counter is the field's position in the per-connection sequence: it increments once per
 * field-encrypt call, fixing the field order (RP-Auth = 0, RP-Did = 1, RP-OSType = 2,
 * RP-StartBitrate = 3, RP-StreamingType = 4).
 */
void halyard_field_iv_derive(const uint8_t context_key[HALYARD_CONTEXT_KEY_LENGTH],
                             const uint8_t material[HALYARD_MATERIAL_LENGTH],
                             uint64_t counter,
                             uint8_t iv[HALYARD_IV_LENGTH]);

/* ---- The field and streaminfo ciphers ---- */

/* Tagged so halyard_registration.h can forward-declare it without including this whole header. */
typedef struct halyard_control_field_tag {
    uint8_t key[HALYARD_KEY_LENGTH];
    uint8_t material[HALYARD_MATERIAL_LENGTH];
    uint8_t context_key[HALYARD_CONTEXT_KEY_LENGTH];
} halyard_control_field;

/* Build the field crypto for a session: run the KDF, then select the context key. Returns 0 on success. */
int halyard_control_field_init(halyard_control_field *ctx,
                               const uint8_t nonce[HALYARD_KEY_LENGTH],
                               const uint8_t companion[HALYARD_KEY_LENGTH],
                               int codec_selector,
                               int version_selector);

/* Encrypt/decrypt one control header field (AES-128-CFB128). `in` and `out` may alias. */
void halyard_control_field_encrypt(const halyard_control_field *ctx, uint64_t counter,
                                   const uint8_t *in, uint8_t *out, size_t length);
void halyard_control_field_decrypt(const halyard_control_field *ctx, uint64_t counter,
                                   const uint8_t *in, uint8_t *out, size_t length);

/* Encrypt/decrypt the streaminfo / launchSpec config (AES-128-OFB, so one call does both directions).
 * Shares the IV derivation with the fields above but not the cipher mode. */
void halyard_control_streaminfo_crypt(const halyard_control_field *ctx, uint64_t counter,
                                      const uint8_t *in, uint8_t *out, size_t length);

#endif /* HALYARD_V1_H */
