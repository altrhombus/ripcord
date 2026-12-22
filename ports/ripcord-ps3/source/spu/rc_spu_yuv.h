/*
 * Colour conversion on the SPEs.
 *
 * The picture is split into horizontal strips, one per SPE, with nothing shared between them. The
 * threads are created once and told to work by a mailbox write; the PPE waits for every done flag.
 *
 * If the SPEs cannot be brought up, or a frame misses its deadline, the caller must convert on the PPE
 * instead. rc_spu_yuv_convert says which happened.
 */
#ifndef RC_SPU_YUV_H
#define RC_SPU_YUV_H

#include <stddef.h>
#include <stdint.h>

/*
 * How many SPEs this group asks for; lv2 may grant fewer. Three, which leaves three for cellVdec, whose
 * decoder also runs on SPEs. The group is created once and never released, so the decoder's SPEs must
 * be left free from the start.
 *
 * Never destroy the group: terminating it and joining it each locked the console. Teardown writes a
 * quit sentinel instead.
 */
#define RC_SPU_YUV_MAX_SPES 3

typedef struct {
    int  spes;              /* how many actually came up; 0 means the PPE path is the only path */
    int  init_failed_at;    /* which step refused, for the report */
    int  last_error;
    unsigned frames;        /* frames converted on the SPEs */
    unsigned fallbacks;     /* frames that timed out and went to the PPE instead */
    unsigned avg_us;
    unsigned worst_us;

    /* Summed across the SPEs of the last frame: `last_dma_us` is time spent waiting on MFC transfers,
     * `last_work_us` is the arithmetic. */
    unsigned last_dma_us;
    unsigned last_work_us;
    int      disabled;      /* the SPE path gave up and the PPE carried the rest of the run */
} rc_spu_yuv_stats;

/* Brings up the SPE threads. Returns the number running - zero is a valid answer and not an error. */
int rc_spu_yuv_init(void);

/*
 * Converts one picture into `dst`. Returns microseconds on success, 0 if the SPEs are not available or
 * did not finish - in which case the caller must convert on the PPE.
 */
unsigned rc_spu_yuv_convert(const uint8_t *y, const uint8_t *u, const uint8_t *v,
                            int y_stride, int uv_stride, int width, int height,
                            uint32_t *dst, int dst_pitch, int dst_width, int dst_height);

/* The same, for a picture the decoder has already converted to packed 32-bit RGB. Scales only. */
unsigned rc_spu_yuv_convert_argb(const uint8_t *argb, int src_stride, int width, int height,
                                 uint32_t *dst, int dst_pitch, int dst_width, int dst_height);

/*
 * 0 nearest, 1 interpolate along the row, 2 interpolate in both directions. Honoured by the packed-RGB
 * path only. Mode 2 does not fit a 60 fps budget.
 */
void rc_spu_yuv_set_bilinear(int mode);

void rc_spu_yuv_stats_get(rc_spu_yuv_stats *out);
void rc_spu_yuv_exit(void);

#endif /* RC_SPU_YUV_H */
