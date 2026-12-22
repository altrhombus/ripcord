/*
 * ripcord-ps3 - Opus decode and playback.
 *
 * The console sends 48 kHz stereo Opus in 10 ms frames (480 samples per channel). PSL1GHT's audio port
 * takes interleaved 32-bit float in fixed blocks of 256 samples per channel, in a ring of 8, 16 or 32
 * blocks that the hardware walks continuously. A sample ring between the decoder and the port absorbs
 * both mismatches.
 *
 * Everything here runs on the receive thread. There is no audio thread and no event queue.
 */
#ifndef RC_AUDIO_PS3_H
#define RC_AUDIO_PS3_H

#include <stddef.h>
#include <stdint.h>

/* Fixed by the protocol; the console does not vary them. */
#define RC_AUDIO_SAMPLE_RATE   48000
#define RC_AUDIO_CHANNELS      2
#define RC_AUDIO_FRAME_SAMPLES 480    /* 10 ms, per channel */

/* Ring capacity in samples per channel (170 ms). The margin covers a busy receive loop. */
#define RC_AUDIO_RING_SAMPLES  8192

/*
 * RC_AUDIO_BLOCKS_AHEAD is the hardware lead, in blocks. RC_AUDIO_TARGET_SAMPLES is the backlog past
 * which the ring is trimmed: a runaway guard against clock drift, not a latency target. The ring depth
 * is the jitter buffer, so do not lower the trim toward the normal fluctuation: that discards audio
 * and stutters.
 */
#define RC_AUDIO_BLOCKS_AHEAD  6u
#define RC_AUDIO_TARGET_SAMPLES 4800u   /* 100 ms - a ceiling, not a target */

typedef struct {
    int ready;                  /* the port opened and the decoder was created */
    int last_error;             /* whatever failed most recently */

    unsigned frames_in;         /* Opus frames handed over */
    unsigned frames_decoded;
    unsigned decode_errors;

    unsigned blocks_written;    /* blocks handed to the hardware */
    unsigned silence_written;   /* blocks that had to be filled with silence - the audible fault */
    unsigned ring_overflows;    /* decoded audio dropped because the ring was full */
    unsigned worst_ring;        /* deepest the ring ever got, in samples per channel */
    unsigned trims;             /* times the backlog was discarded down to the target */
    unsigned trimmed_samples;

    /* Whether audioPortConfig.readIndex turned out to be an address rather than an index. See
     * rc_audio_ps3.c. */
    int read_index_is_address;
} rc_audio_stats;

/* Opens the audio port and creates the decoder. Returns 1 on success. Audio is optional: on failure
 * the stream continues without it. */
int  rc_audio_init(void);

/* One Opus frame, exactly as stream_demux emits it. Decodes into the ring. */
void rc_audio_submit(const uint8_t *frame, size_t length);

/* Moves whatever the ring holds into the hardware's blocks. Call often; it does nothing when there is
 * nothing to do. */
void rc_audio_service(void);

void rc_audio_stats_get(rc_audio_stats *out);
void rc_audio_shutdown(void);

#endif /* RC_AUDIO_PS3_H */
