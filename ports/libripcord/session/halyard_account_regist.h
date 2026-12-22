/*
 * ripcord - the account ("web"/no-PIN) route's /sess/rgst: building the request and opening the reply.
 *
 * The PIN route's equivalents are halyard_regist_message.h and halyard_regist_flow.c. This route differs
 * in three ways:
 *
 *   - the transport key is seed XOR registration_table[selector], with no passcode;
 *   - the material is wrapped with the account transform (halyard_registration.h);
 *   - the request travels over UDP 9303, inside the control association the cloud rendezvous set up,
 *     not TCP 9295. A console reached this way answers a 9295 registration with 403 / 80108bff.
 *
 * The 0x1e0 context, the Client-Type / Np-AccountId field, the HTTP head and the pairing-record reply
 * are the PIN route's.
 *
 * Pure: the caller supplies the random context and material. halyard_account_regist_flow.h draws the
 * randomness and hands the bytes to a transport.
 */
#ifndef HALYARD_ACCOUNT_REGIST_H
#define HALYARD_ACCOUNT_REGIST_H

#include "halyard_regist_message.h"
#include "../halyard/halyard_registration.h"
#include "../halyard/halyard_v1.h"

#include <stddef.h>
#include <stdint.h>

/* The UDP port the account route's control plane runs on (rgst, init and ctrl). A required on-wire value. */
#define HALYARD_ACCOUNT_CONTROL_PORT 9303

/*
 * The field plaintext is two short header lines; the body is the context plus that. The reply is the
 * encrypted pairing record: 195 and 276 bytes have been seen.
 */
#define HALYARD_ACCOUNT_REGIST_MAX_FIELD 256
#define HALYARD_ACCOUNT_REGIST_MAX_BODY  (HALYARD_REGISTRATION_CONTEXT_LENGTH + HALYARD_ACCOUNT_REGIST_MAX_FIELD)
#define HALYARD_ACCOUNT_REGIST_MAX_RECORD 1024

/*
 * The account route's statuses. There is no PIN here: a reply that will not parse means the seed, and
 * so the key, was not the one the console used.
 */
typedef enum {
    HALYARD_ACCOUNT_REGIST_OK = 0,
    HALYARD_ACCOUNT_REGIST_ERR_NO_TABLES,   /* this build carries no registration constants         */
    HALYARD_ACCOUNT_REGIST_ERR_BAD_PARAMS,  /* no account id or client address, or a buffer too small */
    HALYARD_ACCOUNT_REGIST_ERR_NO_RANDOM,   /* the platform could not produce random bytes           */
    HALYARD_ACCOUNT_REGIST_ERR_TRANSPORT,   /* the 9303 exchange did not return a reply              */
    HALYARD_ACCOUNT_REGIST_ERR_MALFORMED,   /* not an HTTP response this understands                 */
    HALYARD_ACCOUNT_REGIST_ERR_REFUSED,     /* non-2xx; http_status and the console's reason say more */
    HALYARD_ACCOUNT_REGIST_ERR_BAD_RECORD   /* 2xx, but it does not decrypt to a pairing record      */
} halyard_account_regist_status;

/* A short, user-facing sentence for a status. Never NULL. */
const char *halyard_account_regist_status_text(halyard_account_regist_status status);

/*
 * What one exchange keeps between building the request and reading the reply; the same key protects
 * both directions. It holds a seed-derived key: treat it as secret, and clear it when done.
 */
typedef struct {
    int                  is_ps5;
    uint8_t              context[HALYARD_REGISTRATION_CONTEXT_LENGTH];  /* as sent, material scattered in */
    uint8_t              material[HALYARD_MATERIAL_LENGTH];
    halyard_control_field field;
} halyard_account_regist_exchange;

/*
 * Builds the request body: `random_context` with the account-wrapped `random_material` scattered into it,
 * then the Client-Type / Np-AccountId field encrypted under the seed key. Fills `exchange` for the reply.
 *
 * `seed` is the 16 bytes from halyard_account_seed_recover. `account_id` is the PSN account id, encoded
 * as on the PIN route.
 *
 * Returns the body length, or 0 if the tables are absent, a parameter is missing, or `body_size` is too
 * small (HALYARD_ACCOUNT_REGIST_MAX_BODY always suffices).
 */
size_t halyard_account_regist_build_body(halyard_account_regist_exchange *exchange, int is_ps5,
                                         const uint8_t seed[16], const char *account_id,
                                         const uint8_t random_context[HALYARD_REGISTRATION_CONTEXT_LENGTH],
                                         const uint8_t random_material[16],
                                         uint8_t *body, size_t body_size);

/*
 * The whole HTTP request: the body above behind the PIN route's head (halyard_regist_build_request).
 * `client_ip` is this machine's own address toward the console, a plain dotted quad, sent as the HOST
 * header. The console validates it and answers 403 otherwise. Returns the request length, or 0.
 */
size_t halyard_account_regist_build_request(halyard_account_regist_exchange *exchange, int is_ps5,
                                            const uint8_t seed[16], const char *account_id,
                                            const char *client_ip,
                                            const uint8_t random_context[HALYARD_REGISTRATION_CONTEXT_LENGTH],
                                            const uint8_t random_material[16],
                                            uint8_t *buf, size_t buf_size);

/*
 * Opens the console's reply: splits the HTTP, requires 2xx, decrypts the body under the exchange's key
 * and parses the pairing record. `out_http_status` and `out_reason` (the console's
 * RP-Application-Reason, when present) are filled whenever the head parsed; either may be NULL.
 *
 * `response` must already be a complete reply (halyard_dgram_http_complete in halyard_dgram.h). A body
 * longer than HALYARD_ACCOUNT_REGIST_MAX_RECORD is refused as a bad record, not truncated.
 */
halyard_account_regist_status halyard_account_regist_open_response(
    const halyard_account_regist_exchange *exchange,
    const uint8_t *response, size_t response_length,
    int *out_http_status, char *out_reason, size_t reason_size,
    halyard_regist_record *out_record);

#endif /* HALYARD_ACCOUNT_REGIST_H */
