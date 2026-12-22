/*
 * ripcord-ps3 - the openh264 file probe, and the live-decode seam both decoders sit behind.
 *
 * The probe reads an Annex-B stream off the console's disk, decodes it with openh264 on the PPE, and
 * hashes each decoded frame with FNV-1a so the output can be compared with a reference decode made on
 * the development machine. NAL units are split by rc_h264_annexb.c, the same splitter the live path
 * uses. See ports/ripcord-ps3/DECODE.md.
 */
#ifndef RC_DECODE_PROBE_H
#define RC_DECODE_PROBE_H

#include <stddef.h>
#include <stdint.h>

/* The implementation is C++ (openh264's decoder is a C++ class); every caller is C99. */
#ifdef __cplusplus
extern "C" {
#endif

/* How many frames get hashed. */
#define RC_DECODE_PROBE_FRAMES 8

typedef struct {
    int      opened;                              /* the stream was found and read            */
    size_t   bytes;                               /* how much of it                           */
    int      initialised;                         /* openh264 accepted Initialize()           */
    int      nals_fed;                            /* NAL units handed to the decoder          */
    int      frames_out;                          /* frames it produced                       */
    int      width, height;                       /* as the decoder reported them             */
    uint64_t hash[RC_DECODE_PROBE_FRAMES];        /* FNV-1a 64 per frame, in output order     */
    int      hashes;                              /* how many of the above are filled         */
    int32_t  last_error;                          /* whatever failed, as openh264 reported it */

    /* In rc_tick() units. `decode_ticks` excludes the hashing, which is timed separately. */
    uint64_t decode_ticks;
    uint64_t hash_ticks;

    /* The first frame, hashed per plane, with the decoder's strides. */
    uint64_t hash_y, hash_u, hash_v;
    int      stride_y, stride_uv;

    /* The first 16 luma bytes of the first frame's first and second rows. */
    uint8_t  first_luma[16];
    uint8_t  second_row_luma[16];
} rc_decode_probe_result;

/*
 * Decodes up to RC_DECODE_PROBE_FRAMES frames from the Annex-B stream at `path`. Returns 1 if the
 * decoder produced at least one frame, 0 otherwise. `out` is filled either way.
 */
int rc_decode_probe(const char *path, int max_frames, rc_decode_probe_result *out);

/*
 * The first picture's luma, kept whole so another decoder's output can be diffed against it. Stored
 * packed at `rc_decode_reference_width` bytes per row, whatever stride the decoder used.
 */
#define RC_DECODE_REFERENCE_MAX (1280 * 720)
extern uint8_t rc_decode_reference_luma[RC_DECODE_REFERENCE_MAX];
extern int rc_decode_reference_width;
extern int rc_decode_reference_height;

/*
 * The live decoder: one decoder that stays open and takes frames in order as they arrive. Frames are
 * whole access units in Annex-B form, exactly as stream_demux emits them.
 */
typedef struct {
    int  frames_in;        /* access units handed to the decoder */
    int  pictures_out;     /* pictures it produced; can differ from frames_in */
    int  width;
    int  height;
    int  last_error;       /* openh264's own return from the last failing call, 0 if none */
    int  errors;
    uint64_t decode_ticks; /* decode calls only - not the demux, not the copy */

    /* The darkest and brightest luma seen in the delivered pictures. An all-black picture decodes
     * without error, so this is the check that content arrived. */
    unsigned luma_min, luma_max;
} rc_decode_live_stats;

/* Opens a decoder that stays open. Returns 1 on success. */
int rc_decode_live_open(void);

/* Feeds one whole access unit. Returns 1 if a picture came out. Statistics accumulate into `stats`,
 * which the caller owns and may read at any time. */
int rc_decode_live_feed(const uint8_t *access_unit, size_t length, rc_decode_live_stats *stats);

/*
 * Called with each decoded picture, inside rc_decode_live_feed. The planes belong to the decoder and
 * are valid for the duration of the call only: use them during the call or copy them.
 */
typedef void (*rc_decode_picture_fn)(void *ctx, const unsigned char *y, const unsigned char *u,
                                     const unsigned char *v, int y_stride, int uv_stride,
                                     int width, int height);

void rc_decode_live_set_sink(rc_decode_picture_fn fn, void *ctx);

void rc_decode_live_close(void);

/*
 * The backend in use. The console's own decoder (cellVdec, on the SPEs) is tried first and openh264 on
 * the PPE is the fallback. The choice is made at open time.
 *
 * Call rc_decode_live_hint() before opening when the stream's size is known: the hardware decoder
 * refuses to open for a picture larger than its output buffers. 1280x720 is assumed when no hint is
 * given. The size does not choose the H.264 level, which is always 42.
 */
typedef enum {
    RC_DECODE_BACKEND_NONE = 0,
    RC_DECODE_BACKEND_VDEC,      /* cellVdec, on the SPEs */
    RC_DECODE_BACKEND_OPENH264   /* openh264, on the PPE */
} rc_decode_backend;

/*
 * A picture already packed as 32-bit RGB, which only the hardware decoder can produce. When set, the
 * vdec backend asks for ARGB32 instead of YUV420P and calls here instead of the plane sink. openh264
 * always uses the plane sink.
 */
typedef void (*rc_decode_picture_rgb_fn)(void *ctx, const unsigned char *argb, int stride,
                                         int width, int height);
void rc_decode_live_set_rgb_sink(rc_decode_picture_rgb_fn fn, void *ctx);

void rc_decode_live_hint(int width, int height);
rc_decode_backend rc_decode_live_backend(void);
const char *rc_decode_live_backend_name(void);

/* The openh264 backend. Reach it through the seam above, not directly. */
int  rc_decode_openh264_open(void);
void rc_decode_openh264_set_sink(rc_decode_picture_fn fn, void *ctx);
int  rc_decode_openh264_feed(const uint8_t *access_unit, size_t length, rc_decode_live_stats *stats);
void rc_decode_openh264_close(void);

/* The probe's hash (FNV-1a), exposed so a reference can be computed identically. */
uint64_t rc_decode_probe_hash_plane(const uint8_t *plane, int stride, int width, int height,
                                    uint64_t seed);

#ifdef __cplusplus
}
#endif

#endif /* RC_DECODE_PROBE_H */
