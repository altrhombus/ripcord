/*
 * ripcord-3ds - Opus decode to NDSP.
 *
 * The format is fixed (docs/protocol/ps5-remoteplay-v1-spec.md §6): Opus, 48 kHz, stereo, 480 samples
 * per frame (10 ms), CELT-only fullband. Audio packets are type 0x03.
 *
 * Decode only unit 0 of a packet. A payload packs `total_units` equal-size units: unit 0 is the source
 * Opus frame and the rest are redundant copies for loss concealment. Handing the decoder the whole
 * payload corrupts the output. stream_demux already strips them, so this module receives one frame.
 *
 * NDSP plays from a queue of ndspWaveBuf entries in linear memory and reads them by DMA, so each one
 * must be flushed after it is written. A wave buffer cannot be refilled while it is playing, hence a
 * ring of them.
 *
 * Runs on the receive thread.
 */
#ifndef RC_AUDIO_H
#define RC_AUDIO_H

#include <stddef.h>
#include <stdint.h>

/* Fixed by the protocol; the console does not vary it. */
#define RC_AUDIO_SAMPLE_RATE 48000
#define RC_AUDIO_CHANNELS    2
#define RC_AUDIO_FRAME_SAMPLES 480

/*
 * Ring capacity in samples per channel. The ring decouples Opus's 10 ms frames from NDSP's wave
 * buffers.
 */
#define RC_AUDIO_RING_SAMPLES 8192

/*
 * How much audio one NDSP buffer holds, and the ring level the rate loop steers towards. The target is
 * two buffers' worth: a ring that cannot cover one refill starves the next buffer.
 */
#define RC_AUDIO_WAVE_SAMPLES 960                             /* 20 ms; ~4 DSP mixer frames */
#define RC_AUDIO_TARGET_SAMPLES (RC_AUDIO_WAVE_SAMPLES * 2)   /* 40 ms */

typedef struct {
    int ready;
    long frames_decoded;
    long decode_errors;
    long queue_full;     /* frames dropped because the ring had no room - see the .c */
    /* Ring occupancy, which is what determines audio latency: each queued frame is 10 ms of lag. */
    int depth_peak;              /* peak ring occupancy, in samples */
    /* 64-bit: `long` is 32-bit on this ABI, and this sum overflows it within a long session. */
    long long depth_sum;
    long depth_samples;
    long starved;                /* times a wave buffer came due with too little audio to fill it */
    int first_error;     /* the first libopus error code, for diagnosis */
    int rate_trim_ppm;   /* last playback-rate correction, parts per million - see rc_audio.c */
} rc_audio;

/*
 * Brings up NDSP and the Opus decoder. Returns 1 on success, 0 having logged why. A failure is not
 * fatal to a session: it means no sound.
 */
int rc_audio_init(rc_audio *out);

/* Decodes one Opus frame (unit 0 of an audio packet) and queues it for playback. */
void rc_audio_submit(rc_audio *audio, const uint8_t *frame, size_t length);

void rc_audio_exit(rc_audio *audio);

#endif /* RC_AUDIO_H */
