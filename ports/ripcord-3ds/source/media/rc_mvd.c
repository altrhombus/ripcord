/*
 * See rc_mvd.h. The call sequence follows devkitPro's MVD example and 3dbrew's MVD_Services and
 * MVDSTD:* pages, the hardware documentation libctru's header cites.
 *
 * What the hardware enforces:
 *
 *   1. The input buffer must be 0x40-aligned (linearMemAlign). Otherwise MVD rejects every NAL unit.
 *   2. MVD does not scale. With output dimensions other than the input's, each keyframe is a render
 *      error.
 *   3. Output goes through the config's physaddr_outdata0. mvdstdSetupOutputBuffers is not called: an
 *      entry list diverts output away from the config path, and with one registered nothing was
 *      written.
 *   4. The console refuses a 400x240 stream, so the frame reaches the screen through an intermediate
 *      buffer and an ARM11 scale (blit_to_screen).
 */

#include "rc_mvd.h"

#include "util/rc_log.h"
#include "../util/rc_profile.h"

#include <3ds.h>

#include <stdint.h>
#include <string.h>

/* One NAL unit's staging buffer. A larger unit is counted and dropped. */
#define MVD_INPUT_STAGING 0x40000

/* Written by stamp_sentinel; blit_to_screen's probe skips it. */
#define MVD_SENTINEL 0x1111u

/* Required: MVD reads the buffer through a physical address and rejects every unit without it. */
#define MVD_BUFFER_ALIGN 0x40

/* The top screen is 400x240 to look at and 240x400 in memory (column-major, see blit_to_screen). */
#define SCREEN_WIDTH 400
#define SCREEN_HEIGHT 240

/*
 * Widescreen: gfxSetWide gives all 800 subpixel columns to one 2D image, so a 640-wide stream is
 * upscaled and no column is dropped. Pixels are half-width, so the letterbox height is still computed
 * against the 400-wide aspect.
 */
#define SCREEN_WIDTH_MAX 800

/* Output tile edge for the blit, sized so a tile's source region stays in the ARM11 L1 cache. */
#define BLIT_TILE 32

static int s_screen_w = SCREEN_WIDTH;
static int s_smooth;

void rc_mvd_set_widescreen(int enabled)
{
    gfxSetWide(enabled ? true : false);
    s_screen_w = gfxIsWide() ? SCREEN_WIDTH_MAX : SCREEN_WIDTH;
    if (enabled && s_screen_w == SCREEN_WIDTH)
        rc_log("  widescreen refused by this model - staying at 400x240\n");
}

void rc_mvd_set_smoothing(int enabled)
{
    s_smooth = enabled;
}

/* Output buffers are page-aligned, as a framebuffer is. */
#define MVD_OUTPUT_ALIGN 0x1000

/*
 * MVD reports success as 0x17000 (MVD_STATUS_OK) from some entry points and as plain 0 from others
 * (mvdstdInit). Check every MVD result through here.
 */
static int mvd_ok(Result res)
{
    return res == 0 || res == (Result)MVD_STATUS_OK;
}


static u32 s_workbuf_size;
static u8 *s_staging;
/*
 * Two output buffers, alternating: decode writes s_output_buf[s_decode_index] while the scale worker
 * reads the other. With one buffer the worker reads a picture MVD is already overwriting.
 */
static u8 *s_output_buf[2];
static int s_decode_index;
#define s_output (s_output_buf[s_decode_index])
static size_t s_output_size;
static MVDSTD_Config s_config;
/* Set on loss, cleared by the next keyframe. See rc_mvd_signal_loss. */
static int s_awaiting_keyframe;
static int s_reported_output;
static volatile int s_refused_geometry;

/* Probe results handed from the scale worker to the receive core, which is the only thread that logs. */
static struct {
    volatile int pending;
    int frame, distinct;
    unsigned detail;
    uint16_t lo, hi, corner[4];
} s_probe;
/* Set by rc_mvd_init. While set, the first keyframe's access unit is fed twice. */
static int s_first_sequence;
static unsigned s_last_detail;
static int s_reported_setconfig;
static long s_setconfig_failures;
static int s_units_logged;
/* Owned by the caller; NULL until rc_mvd_set_profile is called. */
static rc_profile *s_profile;

int rc_mvd_init(rc_mvd *out, int input_width, int input_height, int rgb565)
{
    bool is_new_3ds = false;
    Result res;

    if (out == NULL)
        return 0;
    memset(out, 0, sizeof(*out));
    out->input_width = input_width;
    out->input_height = input_height;

    /* The original 3DS has no MVD block. */
    APT_CheckNew3DS(&is_new_3ds);
    if (!is_new_3ds) {
        rc_log("\x1b[31mFAIL\x1b[0m MVD needs a New 3DS - this hardware has no video decoder\n");
        return 0;
    }

    if (input_width <= 0 || input_height <= 0) {
        return 0;
    }
    /* 16-bit output, with the height rounded up to a macroblock: the decoder pads 360 rows to 368. */
    s_output_size = (size_t)input_width * (size_t)(((input_height + 15) / 16) * 16) * 2u;

    s_staging = (u8 *)linearMemAlign(MVD_INPUT_STAGING, MVD_BUFFER_ALIGN);
    s_output_buf[0] = (u8 *)linearMemAlign(s_output_size, MVD_OUTPUT_ALIGN);
    s_output_buf[1] = (u8 *)linearMemAlign(s_output_size, MVD_OUTPUT_ALIGN);
    s_decode_index = 0;
    if (s_staging == NULL || s_output_buf[0] == NULL || s_output_buf[1] == NULL) {
        rc_log("\x1b[31mFAIL\x1b[0m could not allocate aligned MVD buffers\n");
        rc_mvd_exit(out);
        return 0;
    }
    memset(s_output_buf[0], 0, s_output_size);
    memset(s_output_buf[1], 0, s_output_size);

    /*
     * MVD accepts linear memory from the 0x30* region only (3dbrew, MVD_Services). A buffer in the 0x14*
     * mapping is refused silently: mvdstdRenderVideoFrame still reports MVD_STATUS_OK. Which mapping
     * linearAlloc returns depends on the kernel and the launch method, so it is logged, with the linear
     * headroom.
     */
    rc_log("linear free: %u KB before MVD allocations\n", (unsigned)(linearSpaceFree() / 1024u));

    rc_log("MVD buffers: staging vaddr %p, output vaddr %p%s\n",
        (void *)s_staging, (void *)s_output,
        (((uintptr_t)s_output & 0xFF000000u) == 0x30000000u) ? " (0x30* - supported)"
            : (((uintptr_t)s_output & 0xFF000000u) == 0x14000000u) ? " \x1b[31m(0x14* - MVD REFUSES THIS)\x1b[0m"
            : " \x1b[33m(unexpected region)\x1b[0m");

    {
        MVDSTD_CalculateWorkBufSizeConfig calc;
        u32 needed = 0;

        memset(&calc, 0, sizeof(calc));
        /* Sized by level: 3.1 covers 640x360, and needs no reference-frame count from the SPS. */
        calc.level.enable = 1;
        calc.level.flag = MVD_CALC_WITH_LEVEL_FLAG_ENABLE_CALC;
        calc.level.level = MVD_H264_LEVEL_3_1;
        calc.width = (u32)input_width;
        calc.height = (u32)input_height;

        /*
         * The larger of the browser default and the calculated size. mvdstdCalculateBufferSize
         * under-reports: at 960x540 mvdstdInit accepts its figure, then a slice of the first keyframe
         * fails with 0xD86170CC (MVD, OutOfResource, Permanent). The browser default covers up to 720p.
         * Do not clamp down to either figure.
         */
        s_workbuf_size = MVD_DEFAULT_WORKBUF_SIZE;
        if (R_SUCCEEDED(mvdstdCalculateBufferSize(&calc, &needed))
            && needed > MVD_DEFAULT_WORKBUF_SIZE && needed <= MVD_DEFAULT_WORKBUF_SIZE * 2u) {
            s_workbuf_size = needed;
        }
        rc_log("MVD work buffer: %u KB (calculated floor %u KB, browser default %u KB)\n",
            (unsigned)(s_workbuf_size / 1024u), (unsigned)(needed / 1024u),
            (unsigned)(MVD_DEFAULT_WORKBUF_SIZE / 1024u));
    }

    /* BGR565 by default. If reds and blues come out swapped, RGB565 is the other option. */
    res = mvdstdInit(MVDMODE_VIDEOPROCESSING, MVD_INPUT_H264,
                     rgb565 ? MVD_OUTPUT_RGB565 : MVD_OUTPUT_BGR565,
                     s_workbuf_size, NULL);
    if (!mvd_ok(res)) {
        rc_log("\x1b[31mFAIL\x1b[0m mvdstdInit: 0x%08x\n", (unsigned)res);
        linearFree(s_staging);
        s_staging = NULL;
        return 0;
    }

    /*
     * Dimensions are rounded up to a multiple of 16 before they reach the config. Given the raw 360, MVD
     * accepts the config and then writes nothing. The buffer is already sized for the padded height.
     */
    {
        u32 aligned_w = (u32)((input_width + 15) & ~15);
        u32 aligned_h = (u32)((input_height + 15) & ~15);

        /* outdata0 and outdata1 alias one buffer. */
        mvdstdGenerateDefaultConfig(&s_config, aligned_w, aligned_h, aligned_w, aligned_h, NULL,
                                   (u32 *)s_output, (u32 *)s_output);
        rc_log("MVD config dims: %ux%u (source %dx%d, macroblock-aligned)\n",
            (unsigned)aligned_w, (unsigned)aligned_h, input_width, input_height);
    }


    /* Start awaiting a keyframe: a mid-stream inter-frame references pictures MVD has not seen. */
    s_awaiting_keyframe = 1;
    s_first_sequence = 1;
    s_reported_output = 0;
    s_reported_setconfig = 0;

    out->ready = 1;
    rc_log("MVD ready: %dx%d H.264 -> %s into a %u-byte config buffer, scaled to %dx%d\n",
        input_width, input_height, rgb565 ? "RGB565" : "BGR565",
        (unsigned)s_output_size, s_screen_w, SCREEN_HEIGHT);
    rc_log("linear free: %u KB after MVD allocations\n", (unsigned)(linearSpaceFree() / 1024u));
    rc_log("memory: MVD work %u KB + output %u KB + staging %u KB = %u KB in this module\n",
        (unsigned)(s_workbuf_size / 1024u), (unsigned)(s_output_size * 2u / 1024u),
        (unsigned)(MVD_INPUT_STAGING / 1024u),
        (unsigned)((s_workbuf_size + s_output_size + MVD_INPUT_STAGING) / 1024u));
    return 1;
}


/* Finds the next Annex-B start code at or after `from`, in its 4-byte (00 00 00 01) or 3-byte (00 00 01)
 * form. Returns the offset, or `length` if none. */
static size_t next_start_code(const uint8_t *data, size_t length, size_t from, size_t *out_prefix)
{
    size_t i;

    for (i = from; i + 3 <= length; i++) {
        if (data[i] == 0x00 && data[i + 1] == 0x00) {
            if (data[i + 2] == 0x01) {
                *out_prefix = 3;
                return i;
            }
            if (i + 4 <= length && data[i + 2] == 0x00 && data[i + 3] == 0x01) {
                *out_prefix = 4;
                return i;
            }
        }
    }
    return length;
}

/*
 * Scale tables, rebuilt only when the geometry changes. map_x[x] is the source column for output
 * column x. map_y[y] is the source row's offset in 16-bit pixels (sy * src_w), and map_y2[y] the same
 * for the next source row, which the vertical average reads.
 */
static uint16_t s_map_x[SCREEN_WIDTH_MAX];
static uint32_t s_map_y[SCREEN_HEIGHT];
static uint32_t s_map_y2[SCREEN_HEIGHT];
static int s_map_src_w, s_map_src_h, s_map_draw_h, s_map_y_offset, s_map_screen_w;

static void build_scale_maps(int src_w, int src_h, int draw_h, int y_offset, int screen_w)
{
    int i;

    if (src_w == s_map_src_w && src_h == s_map_src_h && draw_h == s_map_draw_h
        && y_offset == s_map_y_offset && screen_w == s_map_screen_w) {
        return;
    }

    for (i = 0; i < screen_w; i++)
        s_map_x[i] = (uint16_t)((i * src_w) / screen_w);
    for (i = 0; i < SCREEN_HEIGHT; i++) {
        int sy = 0, sy2 = 0;
        if (i >= y_offset && i < y_offset + draw_h && draw_h > 0) {
            sy = ((i - y_offset) * src_h) / draw_h;
            /* The next source row, clamped at the last row. */
            sy2 = (sy + 1 < src_h) ? sy + 1 : sy;
        }
        s_map_y[i] = (uint32_t)sy * (uint32_t)src_w;
        s_map_y2[i] = (uint32_t)sy2 * (uint32_t)src_w;
    }

    s_map_screen_w = screen_w;
    s_map_src_w = src_w;
    s_map_src_h = src_h;
    s_map_draw_h = draw_h;
    s_map_y_offset = y_offset;
}

/* Set by rc_mvd_decode_frame when a picture renders; taken by the inline path of rc_mvd_scale_begin. */
static int s_picture_ready;

/*
 * Nearest-neighbour scale of the decoded frame into the top framebuffer, letterboxed. The screen is
 * stored column-major: pixel (x, y) lives at fb[x * 240 + (239 - y)]. Table-driven because the ARM11 has
 * no hardware divider. y is innermost so the write walks the framebuffer sequentially.
 *
 * No gfx or GSP call may happen in here: with a scale worker this runs off the receive core, and
 * libctru's gfx API is not thread-safe. The caller resolves the framebuffer and passes it in, and cache
 * maintenance uses the kernel syscalls, which act on the calling core's own cache.
 */
static void blit_to_screen(const rc_mvd *mvd, const u8 *source, u8 *framebuffer)
{
    const uint16_t *src = (const uint16_t *)(const void *)source;
    uint16_t *dst = (uint16_t *)(void *)framebuffer;
    int src_w = mvd->input_width;
    int src_h = mvd->input_height;
    int draw_h, y_offset, x, y;

    if (framebuffer == NULL || src_w <= 0 || src_h <= 0)
        return;

    /* Bounds the read: a geometry larger than the output buffer is refused and logged. */
    if ((size_t)src_w * (size_t)src_h * 2u > s_output_size) {
        s_refused_geometry = 1;   /* logged on the receive core */
        return;
    }

    /* MVD wrote this through hardware, bypassing the ARM11 data cache: invalidate before reading. */
    svcInvalidateProcessDataCache(CUR_PROCESS_HANDLE, (u32)(uintptr_t)source, (u32)s_output_size);

    /*
     * Detail: the percentage of 256 samples whose luminance is more than a few levels from the frame's
     * mean. Luminance spread (max minus min) does not work: a flat grey field with a few bright pixels
     * has the same spread as a real picture.
     */
    {
        size_t total = s_output_size / 2u;
        size_t step = total / 256u ? total / 256u : 1u;
        unsigned long sum = 0;
        unsigned n = 0, detailed = 0, mean;
        size_t i;

        for (i = 0; i < total; i += step) {
            uint16_t v = src[i];
            sum += (unsigned long)(((v >> 11) & 0x1Fu) + ((v >> 5) & 0x3Fu) + (v & 0x1Fu));
            n++;
        }
        mean = n ? (unsigned)(sum / n) : 0u;

        for (i = 0; i < total; i += step) {
            uint16_t v = src[i];
            unsigned lum = (unsigned)(((v >> 11) & 0x1Fu) + ((v >> 5) & 0x3Fu) + (v & 0x1Fu));
            unsigned d = lum > mean ? lum - mean : mean - lum;

            if (d > 6u)
                detailed++;
        }
        s_last_detail = n ? (detailed * 100u) / n : 0u;
    }

    if (s_reported_output < 3) {
        /*
         * Picture or flat field: counts distinct sampled values. A real frame has hundreds, the
         * decoder's initialised state one or two. Corners are reported individually.
         */
        size_t total = s_output_size / 2u;
        size_t step = total / 1024u ? total / 1024u : 1u;
        uint16_t seen[64];
        int distinct = 0;
        uint16_t lo = 0xFFFFu, hi = 0u;
        size_t i;
        size_t w = (size_t)src_w, h = (size_t)src_h;

        for (i = 0; i < total; i += step) {
            uint16_t v = src[i];
            int j, known = 0;

            /* Skip the sentinel value, which would widen the range. */
            if (v == MVD_SENTINEL)
                continue;
            if (v < lo) lo = v;
            if (v > hi) hi = v;
            for (j = 0; j < distinct; j++) {
                if (seen[j] == v) { known = 1; break; }
            }
            if (!known && distinct < 64)
                seen[distinct++] = v;
        }

        /*
         * Captured here, logged on the receive core: this can run on the scale worker, and rc_log
         * (console and SD card) is not safe from two threads.
         */
        s_probe.frame = s_reported_output;
        s_probe.distinct = distinct;
        s_probe.lo = lo;
        s_probe.hi = hi;
        s_probe.detail = s_last_detail;
        s_probe.corner[0] = src[0];
        s_probe.corner[1] = src[w - 1];
        s_probe.corner[2] = src[(h - 1) * w];
        s_probe.corner[3] = src[(h - 1) * w + (w - 1)];
        s_probe.pending = 1;
        s_reported_output++;
    }

    /* Against the physical 400-wide aspect, not s_screen_w: widescreen pixels are half-width, so the
     * letterbox height is unchanged. */
    draw_h = (SCREEN_WIDTH * src_h) / src_w;
    if (draw_h > SCREEN_HEIGHT)
        draw_h = SCREEN_HEIGHT;
    y_offset = (SCREEN_HEIGHT - draw_h) / 2;

    build_scale_maps(src_w, src_h, draw_h, y_offset, s_screen_w);

    /* The letterbox bands, one run per column. */
    for (x = 0; x < s_screen_w; x++) {
        uint16_t *col = &dst[x * SCREEN_HEIGHT];

        for (y = y_offset + draw_h; y < SCREEN_HEIGHT; y++)
            col[SCREEN_HEIGHT - 1 - y] = 0;
        for (y = 0; y < y_offset; y++)
            col[SCREEN_HEIGHT - 1 - y] = 0;
    }

    /*
     * The picture, in tiles. The destination is column-major, so an untiled column walk reads the
     * row-major source at a different cache line for every pixel. A tile's source region stays in L1.
     */
    for (x = 0; x < s_screen_w; x += BLIT_TILE) {
        int x_end = (x + BLIT_TILE < s_screen_w) ? x + BLIT_TILE : s_screen_w;
        int ty;

        for (ty = y_offset; ty < y_offset + draw_h; ty += BLIT_TILE) {
            int y_end = (ty + BLIT_TILE < y_offset + draw_h) ? ty + BLIT_TILE : y_offset + draw_h;
            int tx;

            for (tx = x; tx < x_end; tx++) {
                uint16_t *col = &dst[tx * SCREEN_HEIGHT];
                unsigned sx = s_map_x[tx];

                if (s_smooth) {
                    /* Average of the two source rows. 0xF7DE clears the low bit of each 565 field, so
                     * each channel's carry stays inside its own field. */
                    for (y = ty; y < y_end; y++) {
                        uint16_t a = src[s_map_y[y] + sx];
                        uint16_t b = src[s_map_y2[y] + sx];
                        col[SCREEN_HEIGHT - 1 - y] = (uint16_t)((a & b) + (((a ^ b) & 0xF7DEu) >> 1));
                    }
                } else {
                    for (y = ty; y < y_end; y++)
                        col[SCREEN_HEIGHT - 1 - y] = src[s_map_y[y] + sx];
                }
            }
        }
    }
}

/*
 * stamp_sentinel and sentinel_changed are not called. They stay to give MVD_SENTINEL its meaning.
 *
 * Do not write into a buffer the decoder predicts from: the stamped pixels spread through every P-frame
 * until the next IDR. mvdstdRenderVideoFrame returning success is the picture-ready signal.
 */
static void stamp_sentinel(const rc_mvd *mvd) __attribute__((unused));

static void stamp_sentinel(const rc_mvd *mvd)
{
    uint16_t *out = (uint16_t *)(void *)s_output;
    /* Visible dimensions, not the padded ones: the padding rows may stay untouched. */
    size_t w = (size_t)mvd->input_width;
    size_t h = (size_t)mvd->input_height;

    out[0] = MVD_SENTINEL;
    out[w - 1] = MVD_SENTINEL;
    out[(h - 1) * w] = MVD_SENTINEL;
    out[(h - 1) * w + (w - 1)] = MVD_SENTINEL;
    /* A CPU write to a buffer the hardware reads: flush it to memory. */
    GSPGPU_FlushDataCache(s_output, (u32)s_output_size);
}

static int sentinel_changed(const rc_mvd *mvd) __attribute__((unused));

static int sentinel_changed(const rc_mvd *mvd)
{
    const uint16_t *out = (const uint16_t *)(const void *)s_output;

    size_t w = (size_t)mvd->input_width;
    size_t h = (size_t)mvd->input_height;

    /* Read fresh: MVD wrote through hardware, which does not go through the ARM11 data cache. */
    svcInvalidateProcessDataCache(CUR_PROCESS_HANDLE, (u32)(uintptr_t)s_output, (u32)s_output_size);

    return out[0] != MVD_SENTINEL
        || out[w - 1] != MVD_SENTINEL
        || out[(h - 1) * w] != MVD_SENTINEL
        || out[(h - 1) * w + (w - 1)] != MVD_SENTINEL;
}

/*
 * Points MVD at the output buffer. Call once per access unit, before its first slice: reconfiguring
 * between the slices of one picture keeps the IDR from completing. If SetConfig fails, decode and render
 * still succeed and nothing is written, so failures are counted and the first result is logged.
 */
static void apply_output_config(void)
{
    Result cfg;

    /* outdata0 only. outdata1 keeps what mvdstdGenerateDefaultConfig gave it. */
    s_config.physaddr_outdata0 = osConvertVirtToPhys(s_output);
    cfg = MVDSTD_SetConfig(&s_config);

    if (!mvd_ok(cfg))
        s_setconfig_failures++;
    if (!s_reported_setconfig) {
        rc_log("  MVDSTD_SetConfig -> 0x%08x%s\n", (unsigned)cfg,
            mvd_ok(cfg) ? "" : "  \x1b[31m<- NOT OK\x1b[0m");
        s_reported_setconfig = 1;
    }
}

/*
 * Feeds one NAL unit behind a three-byte 00 00 01 start code. MVD produces no pictures without the
 * prefix. The output config is applied before the unit is processed, not only at render time.
 */
static int feed_nal_unit(rc_mvd *mvd, const uint8_t *unit, size_t length)
{
    MVDSTD_ProcessNALUnitOut info;
    Result res;
    size_t total = length + 3u;

    if (length == 0 || total > MVD_INPUT_STAGING) {
        mvd->oversized_units++;
        return 0;
    }

    /*
     * Logs the first units fed. FRAMEREADY on every frame with a flat grey field means the parameter
     * sets (SPS, PPS) never arrived, or arrived after the IDR that needs them.
     * NAL types: 1 = non-IDR slice, 5 = IDR slice, 6 = SEI, 7 = SPS, 8 = PPS, 9 = access unit delimiter.
     */
    if (s_units_logged < 12) {
        unsigned nal_type = (unsigned)(unit[0] & 0x1Fu);
        static const char *names[] = {
            "?", "slice", "?", "?", "?", "IDR", "SEI", "\x1b[36mSPS\x1b[0m", "\x1b[36mPPS\x1b[0m",
            "AUD"
        };

        rc_log("    fed #%d: type %u (%s), %u bytes\n", s_units_logged, nal_type,
            nal_type < 10u ? names[nal_type] : "?", (unsigned)length);
        s_units_logged++;
    }

    s_staging[0] = 0x00;
    s_staging[1] = 0x00;
    s_staging[2] = 0x01;
    memcpy(s_staging + 3, unit, length);
    GSPGPU_FlushDataCache(s_staging, (u32)total);

    memset(&info, 0, sizeof(info));
    {
        uint64_t t = rc_profile_start();
        res = mvdstdProcessVideoFrame(s_staging, total, 0, &info);
        rc_profile_stop(s_profile, RC_STAGE_MVD_FEED, t);
    }
    mvd->nal_units_fed++;

    /*
     * libctru's success list is incomplete: hardware returns 0x17005, which mvd.h does not name. A
     * result outside the list is an error only if its level field is non-zero.
     */
    if (!MVD_CHECKNALUPROC_SUCCESS(res) && (((unsigned)res >> 27) & 0x1Fu) != 0u) {
        mvd->process_errors++;
        if (mvd->first_process_error == 0)
            mvd->first_process_error = (unsigned)res;
        if (mvd->process_errors <= 4) {
            rc_log("  MVD reject #%ld: NAL type %u, %u bytes, 0x%08x\n",
                mvd->process_errors, (unsigned)(unit[0] & 0x1Fu), (unsigned)length, (unsigned)res);
        }

        /*
         * Level 27 (Permanent) covers the OutOfResource a too-small work buffer produces. Feeding more
         * data after it ends in a system exception, so the decoder is shut down and the session carries
         * on headless.
         */
        if (((unsigned)res >> 27) == 27u && mvd->ready) {
            rc_log("\x1b[31mMVD DISABLED\x1b[0m permanent failure 0x%08x (summary %u) - decoder "
                   "stopped, caller continues\n",
                   (unsigned)res, (unsigned)(((unsigned)res >> 21) & 0x3Fu));
            mvd->ready = 0;
        }
        return 0;
    }

    if (res == MVD_STATUS_OK)
        mvd->status_ok++;
    else if (res == (Result)MVD_STATUS_PARAMSET)
        mvd->param_sets++;
    else if (res == (Result)MVD_STATUS_FRAMEREADY)
        mvd->status_frameready++;
    else if (res == (Result)MVD_STATUS_NALUPROCFLAG)
        mvd->status_nalucproc++;
    else
        mvd->status_other++;

    return (res != (Result)MVD_STATUS_PARAMSET && res != (Result)MVD_STATUS_INCOMPLETEPROCESSING);
}

/*
 * Drives rendering until MVD stops reporting MVD_STATUS_BUSY, in a bounded loop. Returns 1 if a picture
 * was rendered.
 *
 * The config pointer must be non-NULL, although mvd.h calls it optional: given NULL, the compiled
 * function returns 0xFFFFFFFF without touching the hardware.
 */
#define MVD_RENDER_POLL_LIMIT 16

static int render_until_frame(rc_mvd *mvd)
{
    int attempt;

    /*
     * Non-blocking and polled on BUSY, as mvd.h documents; a blocking call (wait=true) coincided with
     * system exceptions inside the MVD module. The config is re-applied before each retry, as 3dbrew's
     * MVD_Services page describes for status 0x17002.
     */
    for (attempt = 0; attempt < MVD_RENDER_POLL_LIMIT; attempt++) {
        Result res;
        uint64_t t = rc_profile_start();

        res = mvdstdRenderVideoFrame(&s_config, false);
        rc_profile_stop(s_profile, RC_STAGE_MVD_RENDER, t);

        if (res == (Result)MVD_STATUS_BUSY) {
            apply_output_config(); /* the documented retry re-applies the config first */
            continue;
        }
        if (mvd_ok(res)) {
            mvd->frames_rendered++;
            return 1;
        }

        if (!mvd_ok(res)) {
            mvd->render_errors++;
            if (mvd->first_render_error == 0)
                mvd->first_render_error = (unsigned)res;
            return 0;
        }
        if (res != (Result)MVD_STATUS_BUSY)
            break; /* finished without a picture */
    }
    return 0;
}

void rc_mvd_set_profile(rc_profile *profile)
{
    s_profile = profile;
}

/*
 * The scale can run on another core (rc_mvd_start_scale_thread): it reads MVD's output buffer, writes
 * the framebuffer and touches nothing else. The worker flushes the framebuffer before it signals,
 * because the core that dirtied the cache lines must flush them. The main thread only swaps.
 *
 * The decoder outruns a 60 Hz display, so the caller presents at display rate (rc_mvd_scale_begin).
 */
static Thread s_scale_thread;
static LightEvent s_scale_req, s_scale_done;
static volatile int s_scale_running;
static rc_mvd *s_scale_target;
static const u8 *s_scale_source;  /* the buffer handed to the worker; never the one decode is using */
static u8 *s_scale_framebuffer;   /* resolved by the receive core; the worker never calls gfx */
static volatile int s_scale_inflight;
static volatile int s_scale_swap_pending;  /* a completed blit the caller has not swapped yet */

static void scale_thread_main(void *arg)
{
    (void)arg;
    while (s_scale_running) {
        LightEvent_Wait(&s_scale_req);
        if (!s_scale_running)
            break;
        {
            uint64_t t = rc_profile_start();
            blit_to_screen(s_scale_target, s_scale_source, s_scale_framebuffer);
            rc_profile_stop(s_profile, RC_STAGE_SCALE, t);
        }
        /* Kernel syscall, not GSP: this core wrote those lines, so this core cleans them. */
        svcFlushProcessDataCache(CUR_PROCESS_HANDLE, (u32)(uintptr_t)s_scale_framebuffer,
                                 (u32)((size_t)s_screen_w * SCREEN_HEIGHT * 2u));
        LightEvent_Signal(&s_scale_done);
    }
}

int rc_mvd_start_scale_thread(unsigned core_mask)
{
    int core = -1;

    if (s_scale_thread != NULL)
        return 1;

    /* Prefer core 2, then 3. Core 1 is the system core and core 0 runs the receive loop. */
    if (core_mask & (1u << 2))
        core = 2;
    else if (core_mask & (1u << 3))
        core = 3;
    if (core < 0) {
        rc_log("scale: no spare core - staying inline on the receive thread\n");
        return 0;
    }

    LightEvent_Init(&s_scale_req, RESET_ONESHOT);
    LightEvent_Init(&s_scale_done, RESET_ONESHOT);
    s_scale_running = 1;
    s_scale_thread = threadCreate(scale_thread_main, NULL, 16 * 1024, 0x30, core, false);
    if (s_scale_thread == NULL) {
        s_scale_running = 0;
        rc_log("scale: threadCreate on core %d failed - staying inline\n", core);
        return 0;
    }
    rc_log("scale: running on core %d, off the receive thread\n", core);
    return 1;
}

static void stop_scale_thread(void)
{
    if (s_scale_thread == NULL)
        return;
    s_scale_running = 0;
    LightEvent_Signal(&s_scale_req);
    threadJoin(s_scale_thread, U64_MAX);
    threadFree(s_scale_thread);
    s_scale_thread = NULL;
}

unsigned rc_mvd_last_detail(void)
{
    return s_last_detail;
}

/* Called on the receive core only. Emits anything the scale worker captured but must not print itself. */
static void drain_worker_diagnostics(void)
{
    if (s_refused_geometry) {
        s_refused_geometry = 0;
        rc_log("\x1b[31mBLIT REFUSED\x1b[0m geometry does not fit the output buffer\n");
    }
    if (s_probe.pending) {
        s_probe.pending = 0;
        rc_log("  frame %d: %s%d distinct value(s)\x1b[0m in 1024 samples, range %04x..%04x\n",
            s_probe.frame, s_probe.distinct <= 4 ? "\x1b[31m" : "\x1b[32m",
            s_probe.distinct, s_probe.lo, s_probe.hi);
        rc_log("           corners TL %04x  TR %04x  BL %04x  BR %04x\n",
            s_probe.corner[0], s_probe.corner[1], s_probe.corner[2], s_probe.corner[3]);
        if (s_probe.detail < 25u) {
            rc_log("           \x1b[31m-> %u%% of the frame carries detail: FLAT FIELD\x1b[0m\n",
                s_probe.detail);
        } else {
            rc_log("           \x1b[32m-> %u%% of the frame carries detail: real picture\x1b[0m\n",
                s_probe.detail);
        }
    }
}

int rc_mvd_scale_begin(rc_mvd *mvd)
{
    drain_worker_diagnostics();

    if (mvd == NULL || !mvd->ready)
        return 0;

    if (s_scale_thread != NULL) {
        /* Threaded: reports a frame only when a blit has completed. Never blocks the receive loop. */
        if (s_scale_swap_pending) {
            s_scale_swap_pending = 0;
            return 1;
        }
        if (s_scale_inflight && LightEvent_TryWait(&s_scale_done)) {
            s_scale_inflight = 0;
            return 1;
        }
        return 0;
    }

    if (!s_picture_ready)
        return 0;
    s_picture_ready = 0;
    /* Inline: the blit ran inside rc_mvd_decode_frame. Flush it before the caller swaps. */
    gfxFlushBuffers();
    return 1;
}

int rc_mvd_scale_complete(void)
{
    if (s_scale_thread == NULL)
        return 1; /* the inline path already finished inside rc_mvd_scale_begin */
    return LightEvent_TryWait(&s_scale_done) ? 1 : 0;
}

/*
 * Whether a loss drops every frame until the next keyframe. Default off: decoding through the damage
 * keeps the picture moving, and the next IDR clears the corruption.
 */
static int s_skip_until_keyframe;

void rc_mvd_set_skip_until_keyframe(int enabled)
{
    s_skip_until_keyframe = enabled;
}

void rc_mvd_signal_loss(rc_mvd *mvd)
{
    (void)mvd;
    if (s_skip_until_keyframe)
        s_awaiting_keyframe = 1;
}


int rc_mvd_decode_frame(rc_mvd *mvd, const uint8_t *annexb, size_t length, int is_keyframe)
{
    size_t offset;
    size_t prefix = 0;
    int rendered = 0;
    int applied_config = 0;

    if (mvd == NULL || !mvd->ready || annexb == NULL || length == 0)
        return 0;

    if (s_awaiting_keyframe) {
        if (!is_keyframe) {
            mvd->frames_skipped++;
            return 0;
        }
        s_awaiting_keyframe = 0;
    }

    offset = next_start_code(annexb, length, 0, &prefix);
    if (offset == length)
        return 0;

    /* SetConfig is called below, after this access unit's parameter sets and before its first slice. */

    /*
     * The first keyframe's access unit is fed twice, whole, once per decoder lifetime. A cold decoder
     * otherwise renders a flat grey field with only moving macroblocks carrying content. Repeating only
     * the parameter sets does not fix it.
     */
    {
        int feed_pass;
        int feeds = (s_first_sequence && is_keyframe) ? 2 : 1;

        for (feed_pass = 0; feed_pass < feeds; feed_pass++) {
    offset = next_start_code(annexb, length, 0, &prefix);
    applied_config = 0;

    while (offset < length) {
        size_t unit_start = offset + prefix;
        size_t next_prefix = 0;
        size_t next = next_start_code(annexb, length, unit_start, &next_prefix);
        size_t unit_length = next - unit_start;
        unsigned nal_type = unit_length > 0 ? (unsigned)(annexb[unit_start] & 0x1Fu) : 0u;

        /* Configure after the parameter sets and before the first slice, the order 3dbrew's H.264
         * procedure gives. */
        if (!applied_config && (nal_type == 1u || nal_type == 5u)) {
            apply_output_config();
            applied_config = 1;
            s_first_sequence = 0; /* the parameter sets for this sequence are in */
        }

        (void)feed_nal_unit(mvd, annexb + unit_start, unit_length);

        /* A permanent failure clears ready. Stop now: feeding a stopped decoder ends in a data abort. */
        if (!mvd->ready)
            return rendered;

        offset = next;
        prefix = next_prefix;
    }
        }
        s_first_sequence = 0;
    }

    /*
     * One access unit is one picture: render once, after all of its units. The console sends one slice
     * per MTU, so a keyframe is about 20 NAL units, and rendering per unit keeps the IDR from completing.
     *
     * Render unconditionally: MVD clears the output buffer during processing, and a cleared buffer that
     * is never rendered reads as neutral grey. The render result is the picture-ready signal.
     */
    if (render_until_frame(mvd)) {
        if (s_scale_thread != NULL) {
            /* Hand the decoded buffer to the worker, then decode into the other. The wait is what makes
             * two buffers enough: a buffer is not reused until the worker has finished with it. */
            if (s_scale_inflight) {
                LightEvent_Wait(&s_scale_done);
                s_scale_inflight = 0;
                s_scale_swap_pending = 1;
            }
            s_scale_target = mvd;
            s_scale_source = s_output_buf[s_decode_index];
            s_scale_framebuffer = gfxGetFramebuffer(GFX_TOP, GFX_LEFT, NULL, NULL);
            s_scale_inflight = 1;
            LightEvent_Signal(&s_scale_req);
            s_decode_index ^= 1;
        } else {
            uint64_t t = rc_profile_start();
            blit_to_screen(mvd, s_output_buf[s_decode_index],
                           gfxGetFramebuffer(GFX_TOP, GFX_LEFT, NULL, NULL));
            rc_profile_stop(s_profile, RC_STAGE_SCALE, t);
        }
        s_picture_ready = 1;
        rendered = 1;
    }

    return rendered;
}

void rc_mvd_exit(rc_mvd *mvd)
{
    stop_scale_thread();

    if (mvd != NULL && mvd->ready) {
        /* Drain rendering before shutdown: 3dbrew's procedure loops the render command until it stops
         * returning BUSY, and libctru's mvdstdExit issues it once without looping. */
        {
            int drain;
            for (drain = 0; drain < 64; drain++) {
                if (mvdstdRenderVideoFrame(&s_config, false) != (Result)MVD_STATUS_BUSY)
                    break;
            }
        }
        mvdstdExit();
        mvd->ready = 0;
    }
    if (s_staging != NULL) {
        linearFree(s_staging);
        s_staging = NULL;
    }
    if (s_output_buf[0] != NULL) {
        linearFree(s_output_buf[0]);
        s_output_buf[0] = NULL;
    }
    if (s_output_buf[1] != NULL) {
        linearFree(s_output_buf[1]);
        s_output_buf[1] = NULL;
    }
}
