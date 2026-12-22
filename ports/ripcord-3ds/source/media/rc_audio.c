/* See rc_audio.h for the format, the one-unit rule and why this runs on the receive thread. */

#include "rc_audio.h"

#include "util/rc_log.h"

#include <3ds.h>
#include <opus/opus.h>

#include <string.h>

/*
 * A ring of PCM, drained into a few large wave buffers. A channel's queue holds four buffers (3dbrew,
 * DSP_Memory_Region), so one ndspWaveBuf per 10 ms Opus frame overflows it and clicks, whatever the
 * queue depth or rate trim. The ring absorbs bursty arrival, and the rate loop steers ring occupancy
 * against long-run clock drift.
 *
 * Three buffers of 20 ms: one of the four slots stays spare so a refill never races the buffer that is
 * playing, and 20 ms is about four of the mixer's 160-sample frames. RC_AUDIO_WAVE_SAMPLES and the ring
 * target live in the header.
 */
#define RC_AUDIO_WAVE_BUFFERS 3
#define RC_AUDIO_WAVE_BYTES (RC_AUDIO_WAVE_SAMPLES * RC_AUDIO_CHANNELS * (int)sizeof(int16_t))

#define RC_AUDIO_CHANNEL 0

/* The rate loop's target, RC_AUDIO_TARGET_SAMPLES, lives in the header (callers report against it). */
#define RATE_ADJUST_INTERVAL 25       /* frames between corrections - 250 ms, far slower than the drift */
/* Integral gain: the fraction of the depth error added to the running trim each interval. */
#define RATE_ADJUST_GAIN 0.01f
/*
 * +/-0.5%. The limit is an audibility budget: a wider trim is heard as the pitch drifting. If drift
 * exceeds it, drop or duplicate a frame instead.
 */
#define RATE_ADJUST_LIMIT 0.005f

static int s_since_adjust;
static float s_trim;   /* running playback-rate correction; integrates, see rc_audio_submit */

static OpusDecoder *s_decoder;
static ndspWaveBuf s_wave[RC_AUDIO_WAVE_BUFFERS];
static int16_t *s_pcm;                 /* linear: the wave buffers NDSP reads by DMA */
static int16_t s_ring[RC_AUDIO_RING_SAMPLES * RC_AUDIO_CHANNELS];  /* plain RAM: the CPU-side queue */
static int s_ring_write, s_ring_read, s_ring_fill;
static int s_ndsp_up;

int rc_audio_init(rc_audio *out)
{
    int err = 0;
    int i;

    if (out == NULL)
        return 0;
    memset(out, 0, sizeof(*out));

    if (R_FAILED(ndspInit())) {
        /* Missing DSP firmware is the usual cause: NDSP needs a dsp1.bin dumped from the handheld. */
        rc_log("\x1b[33mNOTE\x1b[0m ndspInit failed - no audio. Is dsp1.bin dumped to the SD card?\n");
        return 0;
    }
    s_ndsp_up = 1;

    ndspSetOutputMode(NDSP_OUTPUT_STEREO);
    /* Polyphase: the DSP runs at 32728 Hz, so this 48 kHz channel is resampled on every sample, and the
     * cheaper modes are audibly wrong. */
    ndspChnSetInterp(RC_AUDIO_CHANNEL, NDSP_INTERP_POLYPHASE);
    ndspChnSetRate(RC_AUDIO_CHANNEL, (float)RC_AUDIO_SAMPLE_RATE);
    ndspChnSetFormat(RC_AUDIO_CHANNEL, NDSP_FORMAT_STEREO_PCM16);

    /* DMA'd by the DSP, so linear memory and an explicit flush after every write. */
    s_pcm = (int16_t *)linearAlloc((size_t)RC_AUDIO_WAVE_BYTES * RC_AUDIO_WAVE_BUFFERS);
    if (s_pcm == NULL) {
        rc_log("\x1b[33mNOTE\x1b[0m no linear memory for audio buffers - no audio\n");
        ndspExit();
        s_ndsp_up = 0;
        return 0;
    }
    memset(s_pcm, 0, (size_t)RC_AUDIO_WAVE_BYTES * RC_AUDIO_WAVE_BUFFERS);
    memset(s_ring, 0, sizeof(s_ring));
    s_ring_write = s_ring_read = s_ring_fill = 0;

    memset(s_wave, 0, sizeof(s_wave));
    for (i = 0; i < RC_AUDIO_WAVE_BUFFERS; i++) {
        s_wave[i].data_vaddr = s_pcm + (size_t)i * RC_AUDIO_WAVE_SAMPLES * RC_AUDIO_CHANNELS;
        s_wave[i].nsamples = RC_AUDIO_WAVE_SAMPLES;
        s_wave[i].status = NDSP_WBUF_DONE;   /* free from the start */
    }

    s_decoder = opus_decoder_create(RC_AUDIO_SAMPLE_RATE, RC_AUDIO_CHANNELS, &err);
    if (s_decoder == NULL || err != OPUS_OK) {
        rc_log("\x1b[33mNOTE\x1b[0m opus_decoder_create failed (%d) - no audio\n", err);
        linearFree(s_pcm);
        s_pcm = NULL;
        ndspExit();
        s_ndsp_up = 0;
        return 0;
    }

    s_since_adjust = 0;
    s_trim = 0.0f;
    out->ready = 1;
    rc_log("audio: Opus %d Hz stereo -> %d ms ring -> %d x %d ms NDSP buffers\n",
        RC_AUDIO_SAMPLE_RATE, RC_AUDIO_RING_SAMPLES * 1000 / RC_AUDIO_SAMPLE_RATE,
        RC_AUDIO_WAVE_BUFFERS, RC_AUDIO_WAVE_SAMPLES * 1000 / RC_AUDIO_SAMPLE_RATE);
    return 1;
}

/* Copies `samples` frames out of the ring into `dst`, wrapping. Caller has checked availability. */
static void ring_read(int16_t *dst, int samples)
{
    int first = RC_AUDIO_RING_SAMPLES - s_ring_read;

    if (first > samples)
        first = samples;
    memcpy(dst, s_ring + (size_t)s_ring_read * RC_AUDIO_CHANNELS,
           (size_t)first * RC_AUDIO_CHANNELS * sizeof(int16_t));
    if (samples > first) {
        memcpy(dst + (size_t)first * RC_AUDIO_CHANNELS, s_ring,
               (size_t)(samples - first) * RC_AUDIO_CHANNELS * sizeof(int16_t));
    }
    s_ring_read = (s_ring_read + samples) % RC_AUDIO_RING_SAMPLES;
    s_ring_fill -= samples;
}

/*
 * Refills any finished wave buffer from the ring. Called after every decode. A buffer that comes due
 * with less than a full load in the ring is left alone and counted as `starved`: a short buffer is a
 * click.
 */
static void service_wave_buffers(rc_audio *audio)
{
    int i;

    for (i = 0; i < RC_AUDIO_WAVE_BUFFERS; i++) {
        if (s_wave[i].status != NDSP_WBUF_DONE && s_wave[i].status != NDSP_WBUF_FREE)
            continue;
        if (s_ring_fill < RC_AUDIO_WAVE_SAMPLES) {
            audio->starved++;
            return;
        }
        ring_read((int16_t *)s_wave[i].data_vaddr, RC_AUDIO_WAVE_SAMPLES);
        s_wave[i].nsamples = RC_AUDIO_WAVE_SAMPLES;
        DSP_FlushDataCache(s_wave[i].data_vaddr, (u32)RC_AUDIO_WAVE_BYTES);
        ndspChnWaveBufAdd(RC_AUDIO_CHANNEL, &s_wave[i]);
    }
}

void rc_audio_submit(rc_audio *audio, const uint8_t *frame, size_t length)
{
    int16_t decoded_pcm[RC_AUDIO_FRAME_SAMPLES * RC_AUDIO_CHANNELS];
    int decoded, first;

    if (audio == NULL || !audio->ready || frame == NULL || length == 0)
        return;

    if (RC_AUDIO_RING_SAMPLES - s_ring_fill < RC_AUDIO_FRAME_SAMPLES) {
        /* Ring full: drop the frame, never overwrite audio that has not played. The rate loop below
         * pulls us back. */
        audio->queue_full++;
        service_wave_buffers(audio);
        return;
    }

    /* length is the source unit only (rc_audio.h). The whole packet payload corrupts everything above
     * about 5 kHz. */
    decoded = opus_decode(s_decoder, frame, (opus_int32)length,
                          decoded_pcm, RC_AUDIO_FRAME_SAMPLES, 0);
    if (decoded <= 0) {
        audio->decode_errors++;
        if (audio->first_error == 0)
            audio->first_error = decoded;
        return;
    }

    /* Into the ring, wrapping. */
    first = RC_AUDIO_RING_SAMPLES - s_ring_write;
    if (first > decoded)
        first = decoded;
    memcpy(s_ring + (size_t)s_ring_write * RC_AUDIO_CHANNELS, decoded_pcm,
           (size_t)first * RC_AUDIO_CHANNELS * sizeof(int16_t));
    if (decoded > first) {
        memcpy(s_ring, decoded_pcm + (size_t)first * RC_AUDIO_CHANNELS,
               (size_t)(decoded - first) * RC_AUDIO_CHANNELS * sizeof(int16_t));
    }
    s_ring_write = (s_ring_write + decoded) % RC_AUDIO_RING_SAMPLES;
    s_ring_fill += decoded;
    audio->frames_decoded++;

    service_wave_buffers(audio);

    audio->depth_sum += s_ring_fill;
    audio->depth_samples++;
    if (s_ring_fill > audio->depth_peak)
        audio->depth_peak = s_ring_fill;

    /* The rate loop: steers ring occupancy against clock drift. It integrates, because a
     * proportional-only loop cannot hold a steady offset at zero error. */
    if (++s_since_adjust >= RATE_ADJUST_INTERVAL) {
        float error = (float)(s_ring_fill - RC_AUDIO_TARGET_SAMPLES) / (float)RC_AUDIO_RING_SAMPLES;

        s_since_adjust = 0;
        s_trim += error * RATE_ADJUST_GAIN;
        if (s_trim > RATE_ADJUST_LIMIT)
            s_trim = RATE_ADJUST_LIMIT;
        if (s_trim < -RATE_ADJUST_LIMIT)
            s_trim = -RATE_ADJUST_LIMIT;
        ndspChnSetRate(RC_AUDIO_CHANNEL, (float)RC_AUDIO_SAMPLE_RATE * (1.0f + s_trim));
        audio->rate_trim_ppm = (int)(s_trim * 1000000.0f);
    }
}

void rc_audio_exit(rc_audio *audio)
{
    if (audio != NULL)
        audio->ready = 0;

    if (s_decoder != NULL) {
        opus_decoder_destroy(s_decoder);
        s_decoder = NULL;
    }
    if (s_ndsp_up) {
        ndspChnWaveBufClear(RC_AUDIO_CHANNEL);
        ndspExit();
        s_ndsp_up = 0;
    }
    if (s_pcm != NULL) {
        linearFree(s_pcm);
        s_pcm = NULL;
    }
}
