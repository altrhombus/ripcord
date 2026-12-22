/*
 * libripcord - the stream-plane key schedule (spec sec5).
 *
 * Turns an ECDH shared secret into a per-direction AES-128 key and 16-byte base IV. The shared secret is
 * supplied by the caller (takion/takion_session_negotiator.c, via crypto/rc_ecdh.h).
 *
 * KDF (SP 800-108 counter mode, a single HMAC-SHA256 block):
 *   info  = 0x01 || direction || 0x00 || handshakeKey(16) || 0x01 0x00   (21 bytes; 0x0100 = 256 output bits)
 *   block = HMAC-SHA256(key = sharedSecret, msg = info)                  (32 bytes)
 *   aesKey = block[0:16] ; baseIv = block[16:32]
 *
 * The shared secret is the HMAC key as it stands, with no reduction, even at 66 bytes (P-521).
 *
 * Vectors: tests/vectors/stream-crypto.kat, the `streamkdf` lines.
 */
#ifndef STREAM_KEY_SCHEDULE_H
#define STREAM_KEY_SCHEDULE_H

#include <stddef.h>
#include <stdint.h>

#define STREAM_KEY_SCHEDULE_DIRECTION_CLIENT_TO_SERVER 2u
#define STREAM_KEY_SCHEDULE_DIRECTION_SERVER_TO_CLIENT 3u

/*
 * Derives the 16-byte AES key and 16-byte base IV for one direction. `shared_secret` may be any length
 * (32 bytes for P-256, 66 for P-521).
 */
void stream_key_schedule_derive_direction(const uint8_t *shared_secret, size_t shared_secret_length,
                                          const uint8_t handshake_key[16], unsigned direction,
                                          uint8_t out_aes_key[16], uint8_t out_base_iv[16]);

#endif /* STREAM_KEY_SCHEDULE_H */
