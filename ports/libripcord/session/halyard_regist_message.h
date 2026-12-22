/*
 * ripcord - the structural half of PIN registration: HTTP framing, the request field, and parsing the
 * console's reply into a pairing record.
 *
 * No secrets and no crypto here: the transport key and the field cipher are halyard_registration.h.
 *
 * The flow:
 *
 *   1. UDP search probe (SRC3 for PS5, SRC2 for PS4) to :9295 (halyard_control_arm.h). Required: the
 *      console refuses a registration POST from a client it has not just heard from, with 80108bff.
 *   2. Build a random 0x1e0 context, wrap the material into it, encrypt the field, POST the lot to
 *      /sie/ps5/rp/sess/rgst on TCP 9295.
 *   3. Decrypt the reply with the same key and read the registkey and companion out of it.
 *
 * The User-Agent is the string the session path sends; the console validates it (halyard_sess_fields.h).
 */
#ifndef HALYARD_REGIST_MESSAGE_H
#define HALYARD_REGIST_MESSAGE_H

#include <stddef.h>
#include <stdint.h>

/* Registration is HTTP/1.1 over TCP on this port. */
#define HALYARD_REGIST_PORT 9295

/*
 * The Client-Type value: a fixed 64-hex-character client identifier, identical for every client and
 * tied to no account or console (NOTICE). Its home is the bundle's clientType,
 * engine/data/halyard-v1-constants.json; this literal is a copy so the message builder can concatenate
 * it at compile time, and BundledInteropConstantsTests holds it to the bundle.
 */
#define HALYARD_REGIST_CLIENT_TYPE_HEX \
    "dabfa2ec873de5839bee8d3f4c0239c4282c07c25c6077a2931afcf0adc0d34f"

/* The /sie/{family}/rp/sess/rgst path. Returns a pointer to a small internal static buffer. */
const char *halyard_regist_path(int is_ps5);

/*
 * The request field's plaintext: the Client-Type and Np-AccountId lines the field cipher then encrypts.
 * `account_id` is the PSN account id as the console expects it. Returns bytes written, 0 if too small.
 */
size_t halyard_regist_field_plaintext(const char *account_id, char *buf, size_t buf_size);

/*
 * The full HTTP request: head plus the already-encrypted body. `client_ip` is this machine's own LAN
 * address, which goes in an uppercase HOST header with no port, as the vendor client sends it.
 * Returns bytes written, or 0 if the buffer is too small.
 */
size_t halyard_regist_build_request(int is_ps5, const char *client_ip,
                                    const uint8_t *encrypted_body, size_t body_length,
                                    uint8_t *buf, size_t buf_size);

/*
 * Splits a raw HTTP response into its status and body, and reports the console's
 * RP-Application-Reason, a hex application code, when it sends one.
 *
 * Returns 1 when the response parsed, whatever the status. `out_reason` is left empty when absent.
 */
int halyard_regist_split_response(const uint8_t *response, size_t response_length,
                                  int *out_status, const uint8_t **out_body, size_t *out_body_length,
                                  char *out_reason, size_t reason_size);

/* What the console sends back, once decrypted. */
typedef struct {
    uint8_t  registration_key[16];
    size_t   registration_key_length;
    uint8_t  companion[16];
    int      key_type;
    int      is_ps5;          /* the console names the field by its own family, so the reply says which */
} halyard_regist_record;

/*
 * Parses the decrypted reply. Returns 1 on success.
 *
 * The RegistKey field is the hex encoding of the raw key bytes, which are themselves ASCII hex digits:
 * a key reading "1a2b3c4d" arrives as the 16 characters "3161326233633464". The record holds the raw 8
 * bytes, which /sess/init re-encodes for RP-Registkey. Storing the hex string instead double-encodes
 * it, and the console answers 403.
 */
int halyard_regist_parse_record(const uint8_t *decrypted, size_t length, halyard_regist_record *out);

#endif /* HALYARD_REGIST_MESSAGE_H */
