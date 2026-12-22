/*
 * Getting a picture onto the television.
 *
 * Two display buffers in RSX memory, flipped on vsync. No shaders, no textures, no render target. A
 * picture reaches the back buffer one of three ways: the RSX's 2D engine scales it there, the SPEs
 * scale it there, or the PPE converts it there.
 *
 * The resolution is the console's, read from videoGetState, not chosen here.
 */
#ifndef RC_VIDEO_PS3_H
#define RC_VIDEO_PS3_H

#include <stddef.h>
#include <stdint.h>

typedef struct {
    int width;
    int height;
    int pitch;          /* bytes per line, as configured; not necessarily width * 4 */
    int buffers;
    int ok;
    int video_state;    /* whatever videoGetState reported; see the .c */

    /* The negotiated mode: VIDEO_ASPECT_*, VIDEO_SCANMODE_* and the VIDEO_REFRESH_* bitfield. */
    int aspect;
    int scan_mode;
    int refresh_rates;

    /* sysModuleLoad's return for each PRX the display needs. "Already loaded" is an error return and
     * a good outcome. */
    int gcm_module;
    int sysutil_module;

    /* Which rsxInit size pair worked, and how many were tried - see the sweep in the .c. */
    int rsx_attempts;
    int cmd_size;
    int io_size;
    int last_error;
    const char *failed_at;  /* the step that refused; NULL on success */
} rc_video_info;

/*
 * Brings the display up. Returns 1 on success and fills `out`. On failure `out->failed_at` names the
 * step that refused.
 */
int rc_video_open(rc_video_info *out);

/* The back buffer: `pitch` bytes per line, `height` lines, XRGB8888. NULL if the display is not open. */
uint32_t *rc_video_back_buffer(void);

/* The open display's geometry. 0 if it is not open, in which case nothing in `out` is touched. */
int rc_video_info_get(rc_video_info *out);

/* Clears every buffer, not just the back one, and presents. */
void rc_video_clear_all(uint32_t colour);

/* Clears only the buffer about to be drawn into. */
void rc_video_clear_back(uint32_t colour);

/*
 * 1 when the previous flip has finished, so the back buffer is safe to write. Ask before converting a
 * picture, and drop the picture when the display is behind: waiting for vsync on the receive thread
 * overflows the socket buffer.
 */
int rc_video_present_ready(void);

/* Presents the back buffer. Does not wait for the flip - see rc_video_present_ready. */
void rc_video_flip(void);

/*
 * Converts one YUV 4:2:0 picture into the back buffer, scaled to fit the display with its aspect ratio
 * kept, and centred. The SPEs do it when they are up and finish inside their deadline; otherwise the
 * PPE does, with the same nearest-neighbour mapping.
 *
 * The colour matrix is BT.709 limited range. **[X]** - assumed, as what HD content normally uses; not
 * confirmed against the console.
 *
 * Returns the microseconds it took.
 */
unsigned rc_video_blit_yuv420(const uint8_t *y, const uint8_t *u, const uint8_t *v,
                              int y_stride, int uv_stride, int width, int height);

/* A picture the decoder already packed as 32-bit RGB: scaled and placed, never converted. Returns
 * microseconds, or 0 if the SPEs could not do it - there is no PPE scaler to fall back to. */
unsigned rc_video_blit_argb32(const uint8_t *argb, int src_stride, int width, int height);

/*
 * Hands the scaling to the RSX's 2D engine instead of the SPEs. `linear` selects bilinear
 * interpolation, nearest otherwise. Off until called, and it falls back on its own if the staging
 * buffer was refused at open.
 */
void rc_video_set_rsx_scale(int on, int linear);

/*
 * A block of RSX local memory, with the offset the RSX knows it by. Only for memory the RSX reads and
 * the PPE writes: Cell reads from it are roughly two orders of magnitude slower than writes. NULL if
 * the display is not open or the heap refused.
 */
void *rc_video_alloc_rsx(size_t bytes, uint32_t *offset);

/*
 * Scales straight out of memory the caller already holds an offset for, with no copy. Returns 0 if the
 * RSX scaler is not selected, in which case the caller still owns getting the picture up.
 */
unsigned rc_video_blit_rsx_offset(uint32_t src_offset, int width, int height);

/*
 * Queues an unscaled copy of an overlay bitmap over whatever is in the back buffer. Call it after the
 * picture has been queued, so the command lands behind the picture.
 *
 * `from_main` says the source is main memory that rc_video_map_main has given the RSX a window onto,
 * not the RSX's own memory.
 */
void rc_video_overlay_blit(uint32_t src_offset, int src_pitch, int w, int h, int x, int y,
                           int from_main);

/*
 * Gives the RSX an IO window onto a buffer in main memory and reports its offset. `addr` must be
 * megabyte-aligned and `bytes` a whole number of megabytes. Returns 0 if the mapping was refused.
 */
int rc_video_map_main(const void *addr, size_t bytes, uint32_t *offset);

/* available is 0 when the staging buffer could not be allocated, in which case nothing else is useful. */
void rc_video_rsx_scale_stats(int *available, unsigned *blits, unsigned *refused);

/*
 * Converts a synthetic picture on the SPEs and on the PPE, at several scale factors, and compares.
 * Returns 1 if the comparison was made, 0 if the SPEs were unavailable (which is not a mismatch). Run
 * it before streaming: it stalls the receive loop long enough to lose the Takion channel.
 */
int rc_video_self_test(void);

/* Which scale factor disagreed, or NULL if none did. */
const char *rc_video_self_test_failure(void);

/* The result of rc_video_self_test. `checked` is 0 until the comparison has been made. */
void rc_video_verify_get(int *checked, int *match, uint64_t *spu_hash, uint64_t *ppe_hash);

/* How the flip-readiness check has been answering - see rc_video_present_ready. */
void rc_video_flip_stats(unsigned *calls, unsigned *busy, unsigned *last_status);

/* The longest the display stayed busy without a break, in milliseconds. Seconds here means the RSX
 * stopped. */
unsigned rc_video_flip_worst_stall_ms(void);

/* The rectangle the last picture was scaled into, and the display it sits on. */
void rc_video_scale_info(int *scaled_w, int *scaled_h, int *display_w, int *display_h);

void rc_video_close(void);

#endif /* RC_VIDEO_PS3_H */
