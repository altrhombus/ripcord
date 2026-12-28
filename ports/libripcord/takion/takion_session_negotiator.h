/*
 * libripcord - the stream key agreement (spec sec4.2/sec5.1-5.3).
 *
 * Turns a connected Takion transport into an encrypted one: each side sends an ephemeral ECDH public key
 * authenticated by an HMAC over it, and the agreed secret becomes the per-direction AES-128 keys and
 * base IVs that stream/stream_packet_crypto.h is initialised with.
 *
 * No socket: this module produces the bytes to send and consumes the bytes received, and the owner of
 * the reliable channel moves them. It does not build the launch spec or generate the handshakeKey.
 *
 * Where it sits in the connect sequence:
 *   1. /sess/ctrl control plane is up (it carries handshakeKey to the console).
 *   2. Takion SCTP handshake completes.
 *   3. The reliable channel is running, unsealed.
 *   4. This module: SESSION_REQUEST out, SESSION_REPLY in, per-direction keys out.
 *   5. GMAC sealing is switched on with those keys.
 * Both messages ride TAKION_CHANNEL_SESSION (0x0001) as reliable DATA.
 *
 * handshakeKey is 16 fresh random bytes the client generates per session. It is not derived from the
 * pairing record or the control-plane KDF. It reaches the console inside the launch spec, as the JSON
 * member "handshakeKey" (AES-128-OFB-encrypted under the control plane's "out1" key and base64'd,
 * halyard_control_streaminfo_crypt), and each side authenticates the other's public key with it. It
 * must be random: a fixed value removes the exchange's only protection against a man in the middle.
 */
#ifndef TAKION_SESSION_NEGOTIATOR_H
#define TAKION_SESSION_NEGOTIATOR_H

#include "takion_control_proto.h"

#include "../crypto/rc_ecdh.h"

#include <stddef.h>
#include <stdint.h>

/*
 * The negotiated client version. 17 (0x11) is what the vendor client sends and what this core claims;
 * it also selects P-521 over P-256, since the curve is chosen by version (0x0d-0x11 -> P-521).
 */
#define TAKION_CLIENT_VERSION 17u

/*
 * The largest peer point this code handles: an uncompressed P-521 point, 0x04 || X(66) || Y(66). Must
 * equal rc_ecdh.h's RC_ECDH_PUBKEY_MAX.
 */
#define TAKION_SESSION_PEER_KEY_MAX 133u

/*
 * The session-key string. A protocol constant: the vendor client sends exactly this literal on a direct
 * LAN session, and the console accepts it.
 */
#define TAKION_SESSION_KEY "InvalidSessionId"

typedef struct {
    /* Populated by takion_session_negotiator_begin(). */
    rc_ecdh_keypair local_pair;
    uint8_t handshake_key[16];
    unsigned curve;

    /* Populated by takion_session_negotiator_accept_reply() on success. */
    uint8_t send_aes_key[16];
    uint8_t send_base_iv[16];
    uint8_t receive_aes_key[16];
    uint8_t receive_base_iv[16];
    int established;
    /* Set by accept_reply on every call: TAKION_SESSION_REJECT_* below. Diagnostic only. */
    int last_reject_reason;

    /*
     * The peer's public key length and first byte as they arrived. Diagnostic only: 65 is P-256, 133 is
     * P-521, and an uncompressed point starts 0x04.
     */
    size_t last_peer_key_length;
    uint8_t last_peer_key_prefix;

    /* A copy of the peer's point. Diagnostic only. */
    uint8_t last_peer_key[TAKION_SESSION_PEER_KEY_MAX];

    /* When the refusal was DERIVE: which backend call failed and what it returned. RC_ECDH_STEP_* and
     * the backend's own code, unmapped - see rc_ecdh.h. */
    int last_ecdh_step;
    int last_ecdh_code;

    /* The same on-curve check, run from here immediately before the derivation - see the .c. */
    int last_precheck_ok;
    int last_precheck_step;
    int last_precheck_code;

    /* What the derivation was handed, recorded inside it. last_derive_fingerprint equals a fingerprint
     * of last_peer_key when the same bytes reached both. */
    unsigned long last_derive_fingerprint;
    size_t last_derive_private_length;
    unsigned last_derive_curve;
} takion_session_negotiator;

/* Maps a negotiated protocol version to its curve: 0x0d-0x11 -> P-521, anything else -> P-256. */
unsigned takion_session_curve_for_version(uint32_t protocol_version);

/*
 * Starts a negotiation: generates the ephemeral pair and builds the SESSION_REQUEST to send.
 *
 * `launch_spec` is the already-encrypted, already-base64 launch spec. `handshake_key` must be the same
 * 16 bytes embedded in its plaintext.
 *
 * Returns the number of bytes written to `out_request`, or 0 on failure (no ECDH backend, bad curve, RNG
 * refused, buffer too small).
 */
size_t takion_session_negotiator_begin(takion_session_negotiator *ctx,
                                       uint32_t protocol_version,
                                       const uint8_t handshake_key[16],
                                       const char *launch_spec, size_t launch_spec_length,
                                       rc_rng_fn rng, void *rng_ctx,
                                       uint8_t *out_request, size_t out_request_size);

/*
 * takion_session_negotiator_begin with the id the console sent on the control channel (spec sec4.3): it is
 * the request's session key, and is repeated in field 7. A NULL or empty id, or one equal to
 * TAKION_SESSION_KEY, builds what takion_session_negotiator_begin builds.
 */
size_t takion_session_negotiator_begin_with(takion_session_negotiator *ctx,
                                            uint32_t protocol_version,
                                            const uint8_t handshake_key[16],
                                            const char *launch_spec, size_t launch_spec_length,
                                            const uint8_t *session_id, size_t session_id_length,
                                            rc_rng_fn rng, void *rng_ctx,
                                            uint8_t *out_request, size_t out_request_size);

/*
 * Why accept_reply refused, recorded in last_reject_reason.
 *
 * SIGNATURE means the console signed under a different handshakeKey than the one we embedded, which
 * points at the launch spec's encryption.
 */
#define TAKION_SESSION_REJECT_NONE        0  /* no refusal recorded - either accepted, or never called */
#define TAKION_SESSION_REJECT_ARGUMENTS   1
#define TAKION_SESSION_REJECT_PARSE       2  /* not a well-formed SESSION_REPLY at all                 */
#define TAKION_SESSION_REJECT_VERSION     3  /* the console refused our protocol version               */
#define TAKION_SESSION_REJECT_NO_ECDH     4  /* accepted the version, carried no ECDH key              */
#define TAKION_SESSION_REJECT_SIG_LENGTH  5  /* the signature was not 32 bytes                         */
#define TAKION_SESSION_REJECT_SIGNATURE   6  /* it did not verify under handshakeKey                   */
#define TAKION_SESSION_REJECT_CURVE       7  /* the point's LENGTH names a different curve than ours   */
#define TAKION_SESSION_REJECT_DERIVE      8  /* the length agreed and the derivation still failed      */

/*
 * Consumes a SESSION_REPLY and, if it checks out, derives all four key/IV values into `ctx`.
 *
 * Returns 1 on success. Returns 0, leaving ctx->established clear, if the message is not a well-formed
 * SESSION_REPLY, if the console rejected our version, if it carried no ECDH key, if the peer key is not
 * on our curve or not on the curve at all, or if its ecdhSignature does not verify under handshakeKey.
 */
int takion_session_negotiator_accept_reply(takion_session_negotiator *ctx,
                                           const uint8_t *reply, size_t reply_length,
                                           rc_rng_fn rng, void *rng_ctx);

/* Wipes the key material. Call when the session ends. */
void takion_session_negotiator_reset(takion_session_negotiator *ctx);

#endif /* TAKION_SESSION_NEGOTIATOR_H */
