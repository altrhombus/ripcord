/*
 * libripcord - the A/V stream demuxer. Splits the multiplexed stream into video, audio and other by
 * packet type, authenticates and decrypts each media packet through the crypto seam below, and
 * reassembles video fragments into whole Annex-B frames, recovering lost source units via FEC when
 * enough units survive.
 *
 * Video units accumulate in one buffer (unit u at u * coded_length, spec sec6.2) while the frame index
 * is constant; the previous frame is flushed when a new index arrives (spec sec6.1). An audio packet
 * carries one Opus source frame plus redundant copies of the same 10ms; only the source unit is emitted.
 *
 * Nothing here allocates. A frame whose declared geometry exceeds STREAM_DEMUX_MAX_UNITS_PER_FRAME or
 * STREAM_DEMUX_MAX_CODED_LENGTH is skipped. A frame with more than FEC_MAX_TOTAL_UNITS units cannot be
 * recovered and is assembled from whatever arrived.
 */
#ifndef STREAM_DEMUX_H
#define STREAM_DEMUX_H

#include "stream_header.h"
#include "stream_packet_crypto.h"
#include "fec_reed_solomon.h"

#include <stdint.h>
#include <stddef.h>

#define STREAM_DEMUX_VIDEO_UNIT_PREFIX_LENGTH 2
#define STREAM_DEMUX_OPUS_CODEC 5

/* This core's own cap on one unit's coded length; not a protocol constant. */
#define STREAM_DEMUX_MAX_CODED_LENGTH 4096

/*
 * The most units one frame may occupy. This is not the FEC group size: FEC_MAX_TOTAL_UNITS bounds only
 * what can be recovered.
 *
 * The console's coding matrix limits a frame it can FEC-code to k + m <= 256 (spec sec6.2), though the
 * header's 11-bit total-units field could say up to 2048.
 *
 * Do not override this per port with -D: every translation unit must see the same value, or they
 * disagree about sizeof(stream_demux). See stream_demux_struct_size.
 */
#define STREAM_DEMUX_MAX_UNITS_PER_FRAME 256
#define STREAM_DEMUX_VIDEO_HEADER_CAPACITY 512
#define STREAM_DEMUX_ASSEMBLY_CAPACITY \
    (STREAM_DEMUX_MAX_UNITS_PER_FRAME * STREAM_DEMUX_MAX_CODED_LENGTH \
     + STREAM_DEMUX_VIDEO_HEADER_CAPACITY)

/*
 * The crypto seam: verify and decrypt one media packet in place. Must verify the packet's GMAC tag (AV:
 * offset STREAM_HEADER_TAG_OFFSET, keystream offset not zeroed) and, only on success, CTR-decrypt
 * packet[payload_offset..packet_length). Returns 1 on success (packet is now plaintext from
 * payload_offset on), 0 to drop it.
 */
typedef int (*stream_demux_open_packet_fn)(void *crypto_ctx, uint8_t *packet, size_t packet_length,
    uint32_t keystream_offset, int payload_offset);

typedef struct {
    stream_demux_open_packet_fn open_packet;
    void *ctx;
} stream_demux_crypto;

/* Identity stub: always succeeds, never touches the packet. For captures, synthetic data and tests. */
stream_demux_crypto stream_demux_passthrough_crypto(void);

/* The real crypto, over an already-initialised stream_packet_crypto. `crypto` must outlive the
 * stream_demux using it. */
stream_demux_crypto stream_demux_packet_crypto(stream_packet_crypto *crypto);

/* Callback sink. Any callback may be NULL to ignore that event. Pointers passed to a callback are valid
 * only for the duration of the call; copy what is needed afterwards. */
typedef struct {
    void *userdata;
    void (*video_frame_ready)(void *userdata, const uint8_t *data, size_t length, int is_keyframe);
    void (*audio_frame_ready)(void *userdata, const uint8_t *data, size_t length);
    /* Inclusive range of affected frame indices (the console's 16-bit values): either a frame flushed
     * incomplete or the frame index jumped forward. A subscriber reports these to the console
     * (CORRUPT_FRAME) and requests a fresh IDR. */
    void (*video_loss_detected)(void *userdata, int first_frame_index, int last_frame_index);
    void (*control_packet_received)(void *userdata, const stream_header *header, const uint8_t *data,
        size_t length);
} stream_demux_sink;

/*
 * About 2 MB (`units` and `assembly` are 1 MB each). Never declare one as a local: put it at file
 * scope, make it `static`, or put it on the heap. A 3DS main thread has a 32 KB stack.
 */
typedef struct {
    stream_demux_crypto crypto;
    stream_demux_sink sink;

    uint8_t video_header[STREAM_DEMUX_VIDEO_HEADER_CAPACITY]; /* SPS/PPS from STREAM_INFO */
    size_t video_header_length;
    int video_is_hevc;

    uint8_t assembly[STREAM_DEMUX_ASSEMBLY_CAPACITY];
    size_t assembly_length;
    int assembly_overflowed;

    int frame_index; /* -1 = no frame in progress */
    long frame_timestamp_ms;
    int frame_open;
    int source_count;
    int parity_count; /* as the header says; 0 = no parity, nothing to recover with */
    int source_arrived;
    int parity_arrived;
    int coded_length; /* what FEC codes over, and the spacing of units in `units` (spec sec6.2) */
    uint8_t units[STREAM_DEMUX_MAX_UNITS_PER_FRAME * STREAM_DEMUX_MAX_CODED_LENGTH];
    uint8_t arrived[STREAM_DEMUX_MAX_UNITS_PER_FRAME];
    int arrived_length[STREAM_DEMUX_MAX_UNITS_PER_FRAME]; /* each unit's payload length, as it arrived or as recovered */

    long stat_units_received;
    long stat_units_lost;
    /* Frames refused because they wanted more units than STREAM_DEMUX_MAX_UNITS_PER_FRAME. */
    long stat_frames_too_many_units;
    long auth_failures;
} stream_demux;

/*
 * sizeof(stream_demux) as the library was compiled. Compare it with the caller's own at startup to
 * catch translation units that disagree about the struct.
 */
size_t stream_demux_struct_size(void);

/* Zeroes *demux and installs the crypto seam and callback sink. */
void stream_demux_init(stream_demux *demux, stream_demux_crypto crypto, stream_demux_sink sink);

/* Supplies the SPS/PPS parameter sets from the console's STREAM_INFO, which are prepended to every
 * emitted IDR. Also classifies the stream as HEVC or H.264 from the sets. Truncates silently to
 * STREAM_DEMUX_VIDEO_HEADER_CAPACITY.
 */
void stream_demux_set_video_header(stream_demux *demux, const uint8_t *header, size_t length);

/* Feed one whole UDP payload from the stream port. */
void stream_demux_ingest(stream_demux *demux, const uint8_t *packet, size_t packet_length);

/* Reads and resets the unit stats (received, lost) since the last call, the input to the periodic loss
 * report. Not thread-safe: call from the thread that calls stream_demux_ingest, or lock. */
void stream_demux_take_packet_stats(stream_demux *demux, long *out_received, long *out_lost);

/* Whether the parameter sets given to stream_demux_set_video_header describe HEVC rather than H.264. */
int stream_demux_video_is_hevc(const stream_demux *demux);

#endif /* STREAM_DEMUX_H */
