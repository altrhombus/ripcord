/*
 * libripcord - Takion transport: the common 13-byte message header.
 *
 * Takion is essentially SCTP (RFC 4960) carried in UDP datagrams, with this header in front of every one
 * (docs/protocol/ps5-remoteplay-v1-spec.md sec8).
 *
 * Wire format (all big-endian):
 *   offset  0, 1 byte : base type - which of control/video/audio/input/loss report this is. The SCTP
 *                       handshake and DATA/SACK chunks all ride base type 0 (TAKION_BASE_TYPE_CONTROL).
 *   offset  1, 4 bytes: verification tag - the peer's tag from the handshake, not your own. Zero before
 *                       a tag has been negotiated (as in the client's own INIT).
 *   offset  5, 4 bytes: GMAC tag - zero before stream keys exist. Written by the caller: this module
 *                       stores the field and computes nothing.
 *   offset  9, 4 bytes: keystream offset - a running byte counter tied to the stream cipher; zero before
 *                       stream keys exist.
 *   offset 13          : one or more SCTP-shaped chunks (see takion_handshake.h / takion_data_chunk.h /
 *                        takion_sack_chunk.h).
 *
 * Vectors: tests/takion_test.c.
 */
#ifndef TAKION_MESSAGE_H
#define TAKION_MESSAGE_H

#include <stddef.h>
#include <stdint.h>

#define TAKION_HEADER_SIZE 13

#define TAKION_BASE_TYPE_CONTROL 0x00u /* SCTP handshake + DATA/SACK */

typedef struct {
    unsigned base_type;
    uint32_t verification_tag;
    uint32_t gmac_tag;
    uint32_t keystream_offset;
} takion_message_header;

/*
 * Serializes `header` followed by `chunk_data`/`chunk_length` into buf. Returns the total bytes
 * written, or 0 if buf_size is too small.
 */
size_t takion_message_build(const takion_message_header *header, const uint8_t *chunk_data,
                            size_t chunk_length, uint8_t *buf, size_t buf_size);

/*
 * Parses the 13-byte header from the front of [data, length). On success, returns
 * TAKION_HEADER_SIZE, fills *out_header, and sets *out_chunk and *out_chunk_length to the remaining bytes
 * (a pointer into data, not a copy). Returns 0 if fewer than TAKION_HEADER_SIZE bytes are present.
 */
size_t takion_message_parse(const uint8_t *data, size_t length, takion_message_header *out_header,
                            const uint8_t **out_chunk, size_t *out_chunk_length);

#endif /* TAKION_MESSAGE_H */
