/* See takion_session_negotiator.h. */

#include "takion_session_negotiator.h"

#include "../crypto/rc_crypto.h"
#include "../stream/stream_key_schedule.h"

#include <string.h>

/* The unused required `encryptedKey` field: present and empty (`22 00`), as the vendor sends it. */
static const uint8_t kUnusedEncryptedKey[1] = { 0 };

unsigned takion_session_curve_for_version(uint32_t protocol_version)
{
    return (protocol_version >= 0x0du && protocol_version <= 0x11u)
               ? RC_ECDH_CURVE_P521
               : RC_ECDH_CURVE_P256;
}

/* Constant-time compare, so a failed signature check does not leak how much of a forged tag was right.
 * Do not replace it with memcmp. */
static int fixed_time_equal(const uint8_t *a, const uint8_t *b, size_t length)
{
    uint8_t difference = 0;
    size_t i;

    for (i = 0; i < length; i++) {
        difference = (uint8_t)(difference | (uint8_t)(a[i] ^ b[i]));
    }
    return difference == 0;
}

size_t takion_session_negotiator_begin(takion_session_negotiator *ctx,
                                       uint32_t protocol_version,
                                       const uint8_t handshake_key[16],
                                       const char *launch_spec, size_t launch_spec_length,
                                       rc_rng_fn rng, void *rng_ctx,
                                       uint8_t *out_request, size_t out_request_size)
{
    return takion_session_negotiator_begin_with(ctx, protocol_version, handshake_key, launch_spec,
                                                launch_spec_length, NULL, 0, rng, rng_ctx,
                                                out_request, out_request_size);
}

size_t takion_session_negotiator_begin_with(takion_session_negotiator *ctx,
                                            uint32_t protocol_version,
                                            const uint8_t handshake_key[16],
                                            const char *launch_spec, size_t launch_spec_length,
                                            const uint8_t *session_id, size_t session_id_length,
                                            rc_rng_fn rng, void *rng_ctx,
                                            uint8_t *out_request, size_t out_request_size)
{
    takion_session_request request;
    uint8_t signature[RC_SHA256_DIGEST_SIZE];

    if (ctx == NULL || handshake_key == NULL || launch_spec == NULL || rng == NULL
        || out_request == NULL) {
        return 0;
    }

    memset(ctx, 0, sizeof(*ctx));
    ctx->curve = takion_session_curve_for_version(protocol_version);
    memcpy(ctx->handshake_key, handshake_key, sizeof(ctx->handshake_key));

    if (!rc_ecdh_generate(ctx->curve, rng, rng_ctx, &ctx->local_pair)) {
        memset(ctx, 0, sizeof(*ctx));
        return 0;
    }

    rc_hmac_sha256(ctx->handshake_key, sizeof(ctx->handshake_key),
                   ctx->local_pair.public_key, ctx->local_pair.public_key_length,
                   signature);

    memset(&request, 0, sizeof(request));
    request.client_version = protocol_version;
    request.session_key = TAKION_SESSION_KEY;
    request.session_key_length = strlen(TAKION_SESSION_KEY);
    request.launch_spec_json = launch_spec;
    request.launch_spec_json_length = launch_spec_length;
    request.encrypted_key = kUnusedEncryptedKey;
    request.encrypted_key_length = 0;
    request.ecdh_public_key = ctx->local_pair.public_key;
    request.ecdh_public_key_length = ctx->local_pair.public_key_length;
    request.ecdh_signature = signature;
    request.ecdh_signature_length = sizeof(signature);
    /* Field 7 only for an id the console issued. Whether the vendor sends the literal there is [X]. */
    if (session_id != NULL && session_id_length != 0u
        && !(session_id_length == strlen(TAKION_SESSION_KEY)
             && memcmp(session_id, TAKION_SESSION_KEY, session_id_length) == 0)) {
        request.session_key = (const char *)session_id;
        request.session_key_length = session_id_length;
        request.session_id = session_id;
        request.session_id_length = session_id_length;
    }

    return takion_control_build_session_request(&request, out_request, out_request_size);
}

int takion_session_negotiator_accept_reply(takion_session_negotiator *ctx,
                                           const uint8_t *reply, size_t reply_length,
                                           rc_rng_fn rng, void *rng_ctx)
{
    takion_session_reply parsed;
    uint8_t expected_signature[RC_SHA256_DIGEST_SIZE];
    uint8_t shared[RC_ECDH_SECRET_MAX];
    size_t shared_length = 0;
    rc_ecdh_diagnostics diag;
    int ok = 0;

    if (ctx == NULL || reply == NULL || rng == NULL) {
        if (ctx != NULL)
            ctx->last_reject_reason = TAKION_SESSION_REJECT_ARGUMENTS;
        return 0;
    }
    ctx->established = 0;
    ctx->last_reject_reason = TAKION_SESSION_REJECT_NONE;

    if (!takion_control_parse_session_reply(reply, reply_length, &parsed)) {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_PARSE;
        return 0;
    }
    /* A refused version is its own failure: no usable key material comes with it. */
    if (!parsed.version_accepted) {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_VERSION;
        return 0;
    }
    if (!parsed.has_ecdh) {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_NO_ECDH;
        return 0;
    }
    if (parsed.ecdh_signature_length != sizeof(expected_signature)) {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_SIG_LENGTH;
        return 0;
    }

    /* Authenticate the peer's public key before doing anything with it. */
    rc_hmac_sha256(ctx->handshake_key, sizeof(ctx->handshake_key),
                   parsed.ecdh_public_key, parsed.ecdh_public_key_length,
                   expected_signature);
    if (!fixed_time_equal(expected_signature, parsed.ecdh_signature, sizeof(expected_signature))) {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_SIGNATURE;
        return 0;
    }

    /* Record what arrived before trying to use it, so a curve disagreement (a negotiation fault several
     * steps earlier) can be told from a derivation that failed for any other reason. */
    ctx->last_peer_key_length = parsed.ecdh_public_key_length;
    ctx->last_peer_key_prefix = (parsed.ecdh_public_key_length > 0u) ? parsed.ecdh_public_key[0] : 0u;
    if (parsed.ecdh_public_key_length > 0u
        && parsed.ecdh_public_key_length <= sizeof(ctx->last_peer_key)) {
        memcpy(ctx->last_peer_key, parsed.ecdh_public_key, parsed.ecdh_public_key_length);
    }
    if (rc_ecdh_curve_for_public_key_length(parsed.ecdh_public_key_length) != ctx->curve) {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_CURVE;
        return 0;
    }

    /*
     * A diagnostic precheck: the same group load, point read and check_pubkey that rc_ecdh_derive_shared
     * is about to run, on the same pointer. If it accepts and the derivation still refuses, the fault is
     * inside the derivation; if it refuses too, the fault is the environment at this moment.
     *
     * The _diag variants keep this session's answers in its own record, not the process-wide one another
     * session's derivation could overwrite (rc_ecdh.h).
     */
    ctx->last_precheck_ok = rc_ecdh_check_peer_point_diag(ctx->curve, parsed.ecdh_public_key,
                                                          parsed.ecdh_public_key_length, &diag);
    ctx->last_precheck_step = diag.error_step;
    ctx->last_precheck_code = diag.error_code;

    /* rc_ecdh_derive_shared re-checks that the peer key is on our curve and on the curve at all; the
     * signature above only proves whoever sent it knew handshakeKey, not that the point is well-formed. */
    if (rc_ecdh_derive_shared_diag(&ctx->local_pair,
                                   parsed.ecdh_public_key, parsed.ecdh_public_key_length,
                                   rng, rng_ctx, shared, sizeof(shared), &shared_length, &diag)) {
        stream_key_schedule_derive_direction(shared, shared_length, ctx->handshake_key,
                                             STREAM_KEY_SCHEDULE_DIRECTION_CLIENT_TO_SERVER,
                                             ctx->send_aes_key, ctx->send_base_iv);
        stream_key_schedule_derive_direction(shared, shared_length, ctx->handshake_key,
                                             STREAM_KEY_SCHEDULE_DIRECTION_SERVER_TO_CLIENT,
                                             ctx->receive_aes_key, ctx->receive_base_iv);
        ctx->established = 1;
        ok = 1;
    } else {
        ctx->last_reject_reason = TAKION_SESSION_REJECT_DERIVE;
        ctx->last_ecdh_step = diag.error_step;
        ctx->last_ecdh_code = diag.error_code;
        ctx->last_derive_fingerprint = diag.peer_fingerprint;
        ctx->last_derive_private_length = diag.private_length;
        ctx->last_derive_curve = diag.curve;
    }

    memset(shared, 0, sizeof(shared));
    return ok;
}

void takion_session_negotiator_reset(takion_session_negotiator *ctx)
{
    if (ctx != NULL) {
        memset(ctx, 0, sizeof(*ctx));
    }
}
