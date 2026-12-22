/*
 * libripcord - Takion transport: DATA-chunk message reassembly.
 *
 * Tracks a single in-flight message: while one is pending, the next accepted DATA chunk is its
 * continuation, whatever channel that chunk names, and the completed message reports the first
 * fragment's channel. This is correct only while the peer never interleaves the fragments of two
 * messages.
 */
#ifndef TAKION_REASSEMBLER_H
#define TAKION_REASSEMBLER_H

#include <stddef.h>
#include <stdint.h>

#define TAKION_REASSEMBLER_MAX_MESSAGE 2048

typedef struct {
    int pending;
    unsigned channel;
    uint8_t buffer[TAKION_REASSEMBLER_MAX_MESSAGE];
    size_t length;
} takion_reassembler;

void takion_reassembler_init(takion_reassembler *r);

/*
 * Feeds a first-fragment payload for `channel`. If `ending` is set, returns 1 and fills *out_message
 * and *out_length, pointing at `payload` itself (no copy). If not, buffers the payload and returns 0.
 * Returns -1 if a message was already in flight or payload_length exceeds
 * TAKION_REASSEMBLER_MAX_MESSAGE.
 */
int takion_reassembler_first(takion_reassembler *r, unsigned channel, const uint8_t *payload,
                             size_t payload_length, int ending,
                             const uint8_t **out_message, size_t *out_length);

/*
 * Feeds a continuation-fragment payload, appending it to the pending message. If `ending` is set,
 * returns 1, fills *out_channel/out_message/out_length (pointing at the reassembler's own buffer, valid
 * until the next call), and clears the in-flight state. If not, appends and returns 0. Returns -1 if no
 * message was in flight, or the accumulated length would exceed TAKION_REASSEMBLER_MAX_MESSAGE.
 */
int takion_reassembler_continue(takion_reassembler *r, const uint8_t *payload, size_t payload_length,
                                int ending, unsigned *out_channel,
                                const uint8_t **out_message, size_t *out_length);

#endif /* TAKION_REASSEMBLER_H */
