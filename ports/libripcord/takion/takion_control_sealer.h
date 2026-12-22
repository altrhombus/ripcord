/*
 * GMAC sealing for outgoing Takion control packets, DATA chunks and SACKs alike, plus loss reports and
 * controller input, and the verifier for incoming control packets.
 *
 * A sealed control packet carries:
 *
 *   - the 32-bit GMAC tag at offset 5 and the 32-bit keystream offset at offset 9. **[V]**
 *   - a tag computed with both the tag and the keystream-offset field zeroed. **[V]**
 *
 * A/V packets zero only the tag and sit at different offsets.
 *
 * Every outgoing sealed packet (control DATA, SACK, loss report, input) must go through one sealer:
 * they share a single advancing keystream offset, and a second counter would repeat a GMAC nonce under
 * one key.
 */
#ifndef TAKION_CONTROL_SEALER_H
#define TAKION_CONTROL_SEALER_H

#include "../stream/stream_packet_crypto.h"

#include <stddef.h>
#include <stdint.h>

/* Where the two sealed fields live in a control packet's header. */
#define TAKION_CONTROL_TAG_OFFSET    5u
#define TAKION_CONTROL_KEYSTREAM_OFFSET_AT 9u

typedef struct {
    stream_packet_crypto crypto;

    /*
     * The send-direction keystream offset. A byte count, not a packet count: each packet advances it by
     * its own length rounded up to the cipher's 16-byte block.
     */
    uint64_t keystream_offset;
    int enabled;
} takion_control_sealer;

/* Arms the sealer with the send-direction stream key and base IV. Nothing is sealed until this is
 * called. */
void takion_control_sealer_init(takion_control_sealer *sealer,
                                const uint8_t aes_key[16], const uint8_t base_iv[16]);

/* Matches takion_seal_fn. Pass this and the sealer to takion_channel_enable_sealing. */
void takion_control_sealer_seal(void *ctx, uint8_t *packet, size_t length);

/*
 * Seals a loss report: tag at 7, keystream offset at 11, both [V]. As for control, the tag is computed
 * with both the tag and the keystream-offset field zeroed.
 */
#define TAKION_LOSS_REPORT_TAG_OFFSET    7u
#define TAKION_LOSS_REPORT_KEYSTREAM_OFFSET_AT 11u

#define TAKION_INPUT_KEYSTREAM_OFFSET_AT      4u
#define TAKION_INPUT_TAG_OFFSET         8u

void takion_control_sealer_seal_loss_report(takion_control_sealer *sealer,
                                           uint8_t *packet, size_t length);

/*
 * Seals a controller-input packet: keystream offset at 4, tag at 8. As for A/V, only the tag is zeroed
 * when computing it, not the keystream-offset field.
 *
 * Unlike the other two, this also encrypts (spec 6.3): the payload from `payload_offset`
 * (HALYARD_INPUT_HEADER_LENGTH for both packet types) is AES-CTR encrypted first, and the tag is
 * computed over the ciphertext.
 */
void takion_control_sealer_seal_input(takion_control_sealer *sealer,
                                      uint8_t *packet, size_t length, size_t payload_offset);

/*
 * Builds one loss report: 15 bytes, base type 5, carrying the A/V units received and lost since the
 * last one. Returns the length written, or 0 if the buffer is too small. The counts saturate at 65535.
 *
 *   offset 0     : type
 *   offset 1..2  : zero **[V]**
 *   offset 3..4  : received, big-endian u16 **[V]**
 *   offset 5..6  : lost, big-endian u16. The position is confirmed; the meaning is **[X]**, because
 *                  every observed report carried zero there.
 *   offset 7..10 : GMAC tag, written by the sealer
 *   offset 11..14: keystream offset, written by the sealer
 *
 * The size is protocol-version-specific. A 23-byte variant of the same base type also exists, with a
 * sequence at 1, a 90 kHz timestamp at 3, GMAC at 15 and keystream offset at 19. This core negotiates
 * only the version that uses the 15-byte form.
 */
#define TAKION_LOSS_REPORT_SIZE 15u

size_t takion_loss_report_build(unsigned long received, unsigned long lost,
                               uint8_t *buf, size_t buf_size);

/* Wipes the key material. */
void takion_control_sealer_reset(takion_control_sealer *sealer);

/*
 * The receive half: verifies the GMAC on incoming control packets. The keystream offset is read from
 * the packet, not from a local counter.
 */
typedef struct {
    stream_packet_crypto crypto;
    int enabled;

    /* Packets checked, and how many failed. */
    unsigned long checked;
    unsigned long failed;
} takion_control_verifier;

/* Arms the verifier with the receive-direction stream key and base IV. */
void takion_control_verifier_init(takion_control_verifier *verifier,
                                  const uint8_t aes_key[16], const uint8_t base_iv[16]);

/* Matches takion_verify_fn. Returns 1 if the packet's tag is good, 0 if it is not. A packet too short to
 * carry the fields fails. */
int takion_control_verifier_check(void *ctx, const uint8_t *packet, size_t length);

void takion_control_verifier_reset(takion_control_verifier *verifier);

#endif /* TAKION_CONTROL_SEALER_H */
