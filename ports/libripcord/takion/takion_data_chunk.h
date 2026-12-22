/*
 * libripcord - Takion transport: the DATA chunk.
 *
 * Carries SESSION_REQUEST/REPLY, STREAMINFO and input reliably (acked by SACK, see takion_sack_chunk.h).
 * The unreliable A/V, input and loss-report base types never use DATA chunks.
 *
 * Chunk header (SCTP-standard shape):
 *   offset 0, 1 byte : chunk type = TAKION_CHUNK_DATA (0x00)
 *   offset 1, 1 byte : flags - only bit 0x01 is used, the "ending" bit (this chunk completes the message)
 *   offset 2, 2 bytes: chunk length, big-endian, = 4 + the value length below
 *
 * Chunk value, first (or only) fragment:
 *   offset 0, 4 bytes: sequence number (TSN), big-endian
 *   offset 4, 2 bytes: channel - the per-message-class stream id (see the TAKION_CHANNEL_* constants)
 *   offset 6, 3 bytes: reserved
 *   offset 9         : payload
 *
 * Chunk value, continuation fragment (a message too large for one chunk):
 *   offset 0, 4 bytes: sequence number (TSN), big-endian
 *   offset 4, 2 bytes: channel - the same field as in a first fragment
 *   offset 6, 2 bytes: reserved (zero)
 *   offset 8         : payload
 *
 * No wire bit says which fragment is first: the receiver decides from its own reassembly state, so
 * there are two parse entry points. A continuation must carry the message's channel. One that says
 * channel 0 is ignored by the console.
 */
#ifndef TAKION_DATA_CHUNK_H
#define TAKION_DATA_CHUNK_H

#include <stddef.h>
#include <stdint.h>

#define TAKION_DATA_FLAG_ENDING 0x01u

/* Per-class channel ids, wire-confirmed. Server replies ride channel 0. */
#define TAKION_CHANNEL_SERVER_REPLY       0x0000u
#define TAKION_CHANNEL_SESSION            0x0001u
#define TAKION_CHANNEL_BANDWIDTH          0x0008u
#define TAKION_CHANNEL_STREAM_INFO        0x0009u
#define TAKION_CHANNEL_PROTOCOL_VERSION   0x0015u

/*
 * Builds a first-fragment DATA chunk. Returns the bytes written, or 0 if buf_size is too small.
 * `ending` should be 1 unless the message continues in a further build_continuation() call.
 */
size_t takion_data_build_first(uint32_t seq_num, unsigned channel, int ending,
                               const uint8_t *payload, size_t payload_length,
                               uint8_t *buf, size_t buf_size);

/*
 * Builds a continuation-fragment DATA chunk. `channel` must be the same channel as the first fragment,
 * never 0 by default.
 */
size_t takion_data_build_continuation(uint32_t seq_num, unsigned channel, int ending,
                                      const uint8_t *payload, size_t payload_length,
                                      uint8_t *buf, size_t buf_size);

/*
 * Parses a first-fragment DATA chunk. Returns 1 and fills the out-params on success (out_payload points
 * into data, not a copy), 0 if data is not a well-formed first-fragment DATA chunk.
 */
int takion_data_parse_first(const uint8_t *data, size_t length, uint32_t *out_seq_num,
                            unsigned *out_channel, int *out_ending,
                            const uint8_t **out_payload, size_t *out_payload_length);

/*
 * Parses a continuation-fragment DATA chunk. Returns 1 and fills the out-params on success, 0 if data
 * is not a well-formed continuation-fragment DATA chunk.
 */
int takion_data_parse_continuation(const uint8_t *data, size_t length, uint32_t *out_seq_num,
                                   unsigned *out_channel, int *out_ending,
                                   const uint8_t **out_payload, size_t *out_payload_length);

#endif /* TAKION_DATA_CHUNK_H */
