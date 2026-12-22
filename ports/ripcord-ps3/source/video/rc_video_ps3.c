#include "rc_video_ps3.h"

#include <malloc.h>
#include <string.h>
#include <unistd.h>

#include <rsx/rsx.h>
#include <sysutil/video.h>
#include <sysmodule/sysmodule.h>
#include "rc_platform.h"
#include "rc_spu_yuv.h"

#define RC_VIDEO_BUFFERS 2

/* The RSX IO region must be 1 MB-aligned and a whole number of megabytes (rsx.h), or rsxInit refuses. */
#define RC_VIDEO_MB      (1024u * 1024u)

/* The host buffer, allocated once. Every attempt's IO size in the sweep below must fit inside it. */
#define RC_VIDEO_IO_MAX  (2u * RC_VIDEO_MB)

/* The RSX scaler's staging buffer, sized for the largest source this port is handed. */
#define RC_VIDEO_STAGE_W     1920u
#define RC_VIDEO_STAGE_H     1088u
#define RC_VIDEO_STAGE_BYTES (RC_VIDEO_STAGE_W * RC_VIDEO_STAGE_H * 4u)

static gcmContextData *s_context;
static void *s_host_addr;

/*
 * The staging buffer for the RSX scaler. The 2D engine reads only RSX-addressable memory and the
 * decoder's output is main memory, so the picture is copied here 1:1 first.
 *
 * One buffer is enough only because the caller waits on rc_video_present_ready before converting a
 * picture: a completed flip means the blit queued before it has finished reading. A caller that blits
 * without waiting for the previous flip needs a second buffer.
 */
static uint32_t *s_stage;
static u32 s_stage_offset;
static int s_stage_ok;
static unsigned s_rsx_blits;
static unsigned s_rsx_refused;
static int s_rsx_scale;      /* set by rc_video_set_rsx_scale - off until asked for */
static int s_rsx_linear;
static uint32_t *s_buffer[RC_VIDEO_BUFFERS];
static u32 s_offset[RC_VIDEO_BUFFERS];
static int s_current;
static rc_video_info s_info;
static int s_open;
static int s_gcm_module;
/* Flip-status counters for the report: they tell a flip that never completes from a slow display. */
static unsigned s_ready_calls;
static uint64_t s_last_free_ms;
static unsigned s_stall_ms;
static unsigned s_stall_worst_ms;
static unsigned s_busy_calls;
static unsigned s_last_flip_status;
static int s_scaled_w, s_scaled_h;
static int s_sysutil_module;

static int fail(rc_video_info *out, const char *where, int code)
{
    out->ok = 0;
    out->failed_at = where;
    out->last_error = code;
    return 0;
}

int rc_video_open(rc_video_info *out)
{
    videoState state;
    videoConfiguration config;
    videoResolution resolution;
    s32 rc;
    int i;

    if (out == NULL)
        return 0;
    memset(out, 0, sizeof(*out));
    if (s_open) {
        *out = s_info;
        return 1;
    }

    /* Load the modules first: these libraries are PRX imports, and rsxInit fails without them. A
     * module that is already loaded returns an error, so the return is recorded and not fatal. */
    s_gcm_module = (int)sysModuleLoad(SYSMODULE_GCM_SYS);
    s_sysutil_module = (int)sysModuleLoad(SYSMODULE_SYSUTIL);
    out->gcm_module = s_gcm_module;
    out->sysutil_module = s_sysutil_module;

    /* 1 MB alignment and a whole number of megabytes: see RC_VIDEO_MB. */
    s_host_addr = memalign(RC_VIDEO_MB, RC_VIDEO_IO_MAX);
    if (s_host_addr == NULL)
        return fail(out, "memalign for the RSX IO region", 0);

    /* Try several size pairs, smallest command buffer first. The command buffer is carved out of the
     * IO region and rsxInit builds a heap in what remains, so the region must be the larger. */
    {
        static const struct { u32 cmd; u32 io; } kAttempts[] = {
            { 0x10000u,  1u * RC_VIDEO_MB },   /* 64 KB command buffer in 1 MB - PSL1GHT's usual shape */
            { 0x20000u,  1u * RC_VIDEO_MB },
            { 0x10000u,  2u * RC_VIDEO_MB },
            { 0x80000u,  1u * RC_VIDEO_MB },
            { 1u * RC_VIDEO_MB, 2u * RC_VIDEO_MB }
        };
        const int attempts = (int)(sizeof(kAttempts) / sizeof(kAttempts[0]));
        int a;

        rc = -1;
        for (a = 0; a < attempts; a++) {
            if (kAttempts[a].io > RC_VIDEO_IO_MAX)
                continue;
            s_context = NULL;
            rc = rsxInit(&s_context, kAttempts[a].cmd, kAttempts[a].io, s_host_addr);
            out->rsx_attempts++;
            if (rc == 0 && s_context != NULL) {
                out->cmd_size = (int)kAttempts[a].cmd;
                out->io_size = (int)kAttempts[a].io;
                break;
            }
            out->last_error = (int)rc;
        }
        if (rc != 0 || s_context == NULL)
            return fail(out, "rsxInit (every size combination refused)", (int)rc);
    }

    rc = videoGetState(0, 0, &state);
    if (rc != 0)
        return fail(out, "videoGetState", (int)rc);

    /* The state value is recorded and not judged: its polarity is ambiguous from PSL1GHT's headers. */
    out->video_state = (int)state.state;

    rc = videoGetResolution(state.displayMode.resolution, &resolution);
    if (rc != 0)
        return fail(out, "videoGetResolution", (int)rc);

    memset(&config, 0, sizeof(config));
    config.resolution = state.displayMode.resolution;
    config.format = VIDEO_BUFFER_FORMAT_XRGB;
    config.aspect = state.displayMode.aspect;
    config.pitch = (u32)resolution.width * 4u;

    rc = videoConfigure(0, &config, NULL, 0);
    if (rc != 0)
        return fail(out, "videoConfigure", (int)rc);

    /* On vsync: flipping immediately tears. */
    gcmSetFlipMode(GCM_FLIP_VSYNC);

    for (i = 0; i < RC_VIDEO_BUFFERS; i++) {
        u32 size = config.pitch * (u32)resolution.height;

        s_buffer[i] = (uint32_t *)rsxMemalign(64, size);
        if (s_buffer[i] == NULL)
            return fail(out, "rsxMemalign for a display buffer", i);
        if (rsxAddressToOffset(s_buffer[i], &s_offset[i]) != 0)
            return fail(out, "rsxAddressToOffset", i);
        if (gcmSetDisplayBuffer((u8)i, s_offset[i], config.pitch,
                                (u32)resolution.width, (u32)resolution.height) != 0)
            return fail(out, "gcmSetDisplayBuffer", i);
        memset(s_buffer[i], 0, size);
    }

    /* The staging buffer is optional: the SPE path does not need it, so a failure is not fatal. */
    s_stage = (uint32_t *)rsxMemalign(128, RC_VIDEO_STAGE_BYTES);
    s_stage_ok = (s_stage != NULL && rsxAddressToOffset(s_stage, &s_stage_offset) == 0);
    if (s_stage_ok)
        memset(s_stage, 0, RC_VIDEO_STAGE_BYTES);

    gcmResetFlipStatus();
    s_current = 0;

    /* What the television negotiated. Nothing here deinterlaces or converts the refresh rate, and
     * fit_into_display reads the aspect for displays whose pixels are not square. libRESC is not
     * used. */
    s_info.aspect = (int)state.displayMode.aspect;
    s_info.scan_mode = (int)state.displayMode.scanMode;
    s_info.refresh_rates = (int)state.displayMode.refreshRates;

    s_info.width = (int)resolution.width;
    s_info.height = (int)resolution.height;
    s_info.pitch = (int)config.pitch;
    s_info.buffers = RC_VIDEO_BUFFERS;
    s_info.video_state = out->video_state;
    s_info.gcm_module = s_gcm_module;
    s_info.sysutil_module = s_sysutil_module;
    /* Filled in on `out` during the sweep; the copy below would otherwise lose them. */
    s_info.rsx_attempts = out->rsx_attempts;
    s_info.cmd_size = out->cmd_size;
    s_info.io_size = out->io_size;
    s_info.ok = 1;
    s_info.failed_at = NULL;
    s_open = 1;
    *out = s_info;
    return 1;
}

void rc_video_clear_back(uint32_t colour)
{
    uint32_t *back = rc_video_back_buffer();
    int row, stride_px;

    if (back == NULL)
        return;
    stride_px = s_info.pitch / 4;
    for (row = 0; row < s_info.height; row++) {
        int col;
        uint32_t *p = back + (size_t)row * (size_t)stride_px;

        for (col = 0; col < s_info.width; col++)
            p[col] = colour;
    }
}

void rc_video_clear_all(uint32_t colour)
{
    int i;

    if (!s_open)
        return;
    for (i = 0; i < RC_VIDEO_BUFFERS; i++) {
        size_t pixels = (size_t)(s_info.pitch / 4) * (size_t)s_info.height;
        size_t n;

        /* Not memset: the colour need not be byte-uniform. */
        for (n = 0; n < pixels; n++)
            s_buffer[i][n] = colour;
    }
        /* Present one of them so the screen clears immediately. */
    rc_video_flip();
}

int rc_video_present_ready(void)
{
    u32 status;

    if (!s_open)
        return 0;

    status = gcmGetFlipStatus();
    s_last_flip_status = (unsigned)status;
    s_ready_calls++;

    /* How long the display has been busy without a break. A flip that has not completed in seconds
     * means the RSX command processor has stopped, not that it is slow. */
    if (status == 0u) {
        s_last_free_ms = rc_time_ms();
        s_stall_ms = 0u;
    } else {
        uint64_t now = rc_time_ms();

        if (s_last_free_ms == 0u)
            s_last_free_ms = now;
        s_stall_ms = (unsigned)(now - s_last_free_ms);
        if (s_stall_ms > s_stall_worst_ms)
            s_stall_worst_ms = s_stall_ms;
    }

    /* Asking must not consume the answer. The status is reset with the flip: a caller that asks and
     * then declines to flip would otherwise see every later picture reported busy. */
    if (status != 0) {
        s_busy_calls++;
        return 0;
    }
    return 1;
}

unsigned rc_video_flip_worst_stall_ms(void)
{
    return s_stall_worst_ms;
}

void rc_video_flip_stats(unsigned *calls, unsigned *busy, unsigned *last_status)
{
    if (calls != NULL)
        *calls = s_ready_calls;
    if (busy != NULL)
        *busy = s_busy_calls;
    if (last_status != NULL)
        *last_status = s_last_flip_status;
}

int rc_video_info_get(rc_video_info *out)
{
    if (!s_open || out == NULL)
        return 0;
    *out = s_info;
    return 1;
}

uint32_t *rc_video_back_buffer(void)
{
    if (!s_open)
        return NULL;
    /* The one not on screen. */
    return s_buffer[s_current ^ 1];
}

void rc_video_flip(void)
{
    int back;

    if (!s_open)
        return;
    back = s_current ^ 1;

    if (gcmSetFlip(s_context, (u8)back) != 0)
        return;

    /* Reset here, once a flip is queued; rc_video_present_ready only asks. */
    gcmResetFlipStatus();
    rsxFlushBuffer(s_context);
    gcmSetWaitFlip(s_context);

    /* Not waited on: the caller asks rc_video_present_ready before it converts the next picture. */
    s_current = back;
}

void rc_video_close(void)
{
    if (!s_open)
        return;
    /* The buffers belong to the RSX heap and the context owns the rest. PSL1GHT offers nothing that
     * hands the IO region back, so this only marks the display closed. */
    s_open = 0;
    s_info.ok = 0;
}

/* Defined below, beside the blits that use it. */
static void fit_into_display(int src_width, int src_height,
                             int *dst_w, int *dst_h, int *ox, int *oy);

/* Defined below. */
static void convert_on_ppe(const uint8_t *y, const uint8_t *u, const uint8_t *v,
                           int y_stride, int uv_stride, int width, int height,
                           uint32_t *out_base, int stride_px, int dst_width, int dst_height);

/* The one-shot agreement check between the two conversions: see rc_video_self_test. */
static int s_verified;
static int s_verify_match;
static uint64_t s_verify_hash_spu;
static uint64_t s_verify_hash_ppe;
static const char *s_verify_failed_case;

/* FNV-1a over the converted pixels, to compare the two conversions. Not a security property. */
static uint64_t hash_region(const uint32_t *base, int stride_px, int width, int height)
{
    uint64_t h = 1469598103934665603ULL;
    int row, col;

    for (row = 0; row < height; row++) {
        const uint32_t *line = base + (size_t)row * (size_t)stride_px;

        for (col = 0; col < width; col++) {
            h ^= (uint64_t)line[col];
            h *= 1099511628211ULL;
        }
    }
    return h;
}

static inline uint32_t clamp255(int32_t v)
{
    if (v < 0)
        return 0u;
    if (v > 255)
        return 255u;
    return (uint32_t)v;
}

/*
 * The RSX's scaled blit (rsxSetTransferScaleSurface): arbitrary source and destination rectangles and
 * a fixed-function bilinear interpolator. Returns the time taken to queue it, in microseconds, never 0.
 *
 * The scaled-image object is documented in places as limited to a 1024-pixel source, and nothing here
 * works around that. If a wider source comes out torn or truncated, split the blit into strips.
 */
static unsigned blit_argb32_on_rsx_from(u32 src_offset, int width, int height,
                                        int dst_w, int dst_h, int ox, int oy, int linear)
{
    gcmTransferScale scale;
    gcmTransferSurface surface;
    uint64_t t0 = rc_tick();

    surface.format = GCM_TRANSFER_SURFACE_FORMAT_A8R8G8B8;
    surface.pitch = (u16)s_info.pitch;
    surface._pad0[0] = 0;
    surface._pad0[1] = 0;
    surface.offset = s_offset[s_current ^ 1];

    scale.conversion = GCM_TRANSFER_CONVERSION_TRUNCATE;
    /* X8R8G8B8: the alpha byte carries nothing meaningful and the display ignores it. */
    scale.format = GCM_TRANSFER_SCALE_FORMAT_X8R8G8B8;
    scale.operation = GCM_TRANSFER_OPERATION_SRCCOPY;

    /* The clip is the whole screen. The letterbox is the output rectangle, so the borders are not part
     * of this blit. */
    scale.clipX = 0;
    scale.clipY = 0;
    scale.clipW = (u16)s_info.width;
    scale.clipH = (u16)s_info.height;

    scale.outX = (s16)ox;
    scale.outY = (s16)oy;
    scale.outW = (u16)dst_w;
    scale.outH = (u16)dst_h;

    /* Source over destination: how much source each output pixel consumes, so upscaling is below 1. */
    scale.ratioX = rsxGetFixedSint32((float)width / (float)dst_w);
    scale.ratioY = rsxGetFixedSint32((float)height / (float)dst_h);

    scale.inW = (u16)width;
    scale.inH = (u16)height;
    scale.pitch = (u16)(width * 4);
    scale.origin = GCM_TRANSFER_ORIGIN_CORNER;
    scale.interp = linear ? GCM_TRANSFER_INTERPOLATOR_LINEAR : GCM_TRANSFER_INTERPOLATOR_NEAREST;
    scale.offset = src_offset;
    scale.inX = 0;
    scale.inY = 0;

    rsxSetTransferScaleMode(s_context, GCM_TRANSFER_LOCAL_TO_LOCAL, GCM_TRANSFER_SURFACE);
    rsxSetTransferScaleSurface(s_context, &scale, &surface);
    s_rsx_blits++;

    /* Not flushed and not waited on. The flip is queued into the same command buffer afterwards and
     * the RSX executes in order. */
    {
        uint64_t hz = rc_tick_hz();
        uint64_t ticks = rc_tick() - t0;

        /* Never zero on success: the caller reads 0 as "this path did not run". */
        unsigned us = (hz > 0u) ? (unsigned)((ticks * 1000000u) / hz) : 0u;
        return (us > 0u) ? us : 1u;
    }
}

/* The same placement and scaling as rc_video_blit_yuv420, for a picture already in packed 32-bit RGB.
 * There is no PPE fallback: returns 0 if the SPEs cannot do it, and the caller decides. */
unsigned rc_video_blit_argb32(const uint8_t *argb, int src_stride, int width, int height)
{
    uint32_t *back = rc_video_back_buffer();
    int stride_px;
    int ox, oy;
    int dst_w, dst_h;

    if (back == NULL || argb == NULL || width <= 0 || height <= 0)
        return 0u;

    stride_px = s_info.pitch / 4;
    fit_into_display(width, height, &dst_w, &dst_h, &ox, &oy);
    if (dst_w <= 0 || dst_h <= 0)
        return 0u;

    s_scaled_w = dst_w;
    s_scaled_h = dst_h;

    /* The RSX route: the SPEs copy the picture 1:1 into the staging buffer and the RSX scales it. If
     * the staging buffer was refused at open, or the SPEs are not up, fall through to the SPE scaler. */
    if (s_rsx_scale && s_stage_ok) {
        unsigned copy_us = rc_spu_yuv_convert_argb(argb, src_stride, width, height,
                                                   s_stage, (int)(width * 4), width, height);
        if (copy_us > 0u)
            return copy_us + blit_argb32_on_rsx_from(s_stage_offset, width, height,
                                                     dst_w, dst_h, ox, oy, s_rsx_linear);
        s_rsx_refused++;
    }

    {
        uint32_t *dst = back + (size_t)oy * (size_t)stride_px + (size_t)ox;

        return rc_spu_yuv_convert_argb(argb, src_stride, width, height,
                                       dst, s_info.pitch, dst_w, dst_h);
    }
}

/*
 * Fits the source into the display buffer, preserving its aspect and centring it, for pixels that are
 * not square. A 720x480 buffer is displayed as 4:3 or as 16:9, so the drawn rectangle's buffer-space
 * aspect is the source's aspect divided by the pixel aspect (the display's shape over the buffer's).
 * In 64-bit integers: the products reach 2.4e10 at 1080p.
 *
 * VIDEO_ASPECT_AUTO is treated as square.
 */
static void fit_into_display(int src_width, int src_height,
                             int *dst_w, int *dst_h, int *ox, int *oy)
{
    long long num, den;
    int disp_w = 16, disp_h = 9;
    int w, h;

    if (s_info.aspect == VIDEO_ASPECT_4_3) {
        disp_w = 4;
        disp_h = 3;
    } else if (s_info.aspect != VIDEO_ASPECT_16_9) {
        /* Unstated: assume the buffer's own shape is the shape it is shown at. */
        disp_w = s_info.width;
        disp_h = s_info.height;
    }

    num = (long long)src_width * (long long)s_info.width * (long long)disp_h;
    den = (long long)src_height * (long long)s_info.height * (long long)disp_w;
    if (num <= 0 || den <= 0) {
        *dst_w = 0;
        *dst_h = 0;
        return;
    }

    if ((long long)s_info.width * den <= (long long)s_info.height * num) {
        w = s_info.width;
        h = (int)(((long long)s_info.width * den) / num);
    } else {
        h = s_info.height;
        w = (int)(((long long)s_info.height * num) / den);
    }

    /* Even, so the chroma mapping lands the same way on both halves of a pair. */
    w &= ~1;
    h &= ~1;
    if (w > s_info.width)
        w = s_info.width;
    if (h > s_info.height)
        h = s_info.height;

    *dst_w = w;
    *dst_h = h;
    *ox = (s_info.width - w) / 2;
    *oy = (s_info.height - h) / 2;
}

unsigned rc_video_blit_yuv420(const uint8_t *y, const uint8_t *u, const uint8_t *v,
                              int y_stride, int uv_stride, int width, int height)
{
    uint32_t *back = rc_video_back_buffer();
    uint64_t t0;
    int stride_px;
    int ox, oy;
    int dst_w, dst_h;

    if (back == NULL || y == NULL || u == NULL || v == NULL)
        return 0u;
    if (width <= 0 || height <= 0)
        return 0u;

    stride_px = s_info.pitch / 4;

    /* Letterboxed, never cropped. */
    fit_into_display(width, height, &dst_w, &dst_h, &ox, &oy);
    if (dst_w <= 0 || dst_h <= 0)
        return 0u;

    s_scaled_w = dst_w;
    s_scaled_h = dst_h;

    /* The SPEs first, the PPE as fallback when they are not up or a frame misses its deadline. */
    {
        uint32_t *dst = back + (size_t)oy * (size_t)stride_px + (size_t)ox;
        unsigned spu_us = rc_spu_yuv_convert(y, u, v, y_stride, uv_stride, width, height,
                                             dst, s_info.pitch, dst_w, dst_h);
        if (spu_us > 0u)
            return spu_us;
    }

    t0 = rc_tick();
    convert_on_ppe(y, u, v, y_stride, uv_stride, width, height,
                   back + (size_t)oy * (size_t)stride_px + (size_t)ox, stride_px, dst_w, dst_h);

    {
        uint64_t hz = rc_tick_hz();
        uint64_t ticks = rc_tick() - t0;

        return (hz > 0u) ? (unsigned)((ticks * 1000000u) / hz) : 0u;
    }
}

/* The reference conversion. It must scale exactly as the SPEs do, since rc_video_self_test compares
 * their outputs: the same nearest-neighbour mapping, 16.16 stepping, constants and order of
 * operations. */
static void convert_on_ppe(const uint8_t *y, const uint8_t *u, const uint8_t *v,
                           int y_stride, int uv_stride, int width, int height,
                           uint32_t *out_base, int stride_px, int dst_width, int dst_height)
{
    const unsigned step = ((unsigned)width << 16) / (unsigned)dst_width;
    int out_row;

    for (out_row = 0; out_row < dst_height; out_row++) {
        int row = (int)(((long long)out_row * height) / dst_height);
        const uint8_t *yr;
        const uint8_t *ur;
        const uint8_t *vr;
        uint32_t *out = out_base + (size_t)out_row * (size_t)stride_px;
        unsigned acc = 0u;
        int x;

        if (row >= height)
            row = height - 1;
        yr = y + (size_t)row * (size_t)y_stride;
        ur = u + (size_t)(row >> 1) * (size_t)uv_stride;
        vr = v + (size_t)(row >> 1) * (size_t)uv_stride;

        for (x = 0; x < dst_width; x++) {
            int col = (int)(acc >> 16);
            int32_t d = (int32_t)ur[col >> 1] - 128;
            int32_t e = (int32_t)vr[col >> 1] - 128;
            int32_t y0 = 1192 * ((int32_t)yr[col] - 16);

            out[x] = (clamp255((y0 + 1836 * e) >> 10) << 16)
                   | (clamp255((y0 - 218 * d - 546 * e) >> 10) << 8)
                   |  clamp255((y0 + 2163 * d) >> 10);
            acc += step;
        }
    }
}

void rc_video_verify_get(int *checked, int *match, uint64_t *spu_hash, uint64_t *ppe_hash)
{
    if (checked != NULL)
        *checked = s_verified;
    if (match != NULL)
        *match = s_verify_match;
    if (spu_hash != NULL)
        *spu_hash = s_verify_hash_spu;
    if (ppe_hash != NULL)
        *ppe_hash = s_verify_hash_ppe;
}

void rc_video_scale_info(int *scaled_w, int *scaled_h, int *display_w, int *display_h)
{
    if (scaled_w != NULL)
        *scaled_w = s_scaled_w;
    if (scaled_h != NULL)
        *scaled_h = s_scaled_h;
    if (display_w != NULL)
        *display_w = s_info.width;
    if (display_h != NULL)
        *display_h = s_info.height;
}

/*
 * The agreement check. It runs once, before streaming, on a small synthetic picture: run on a stream's
 * first frame it stalls the receive loop long enough to lose the Takion channel. It scales, because
 * the scaler is part of what has to agree.
 */
#define RC_VERIFY_SRC_W 64
#define RC_VERIFY_SRC_H 32
#define RC_VERIFY_DST_W 160    /* widest destination any case below uses */
#define RC_VERIFY_DST_H 80

/* Several scale factors. A non-integer one is where the 16.16 stepping and the reference can disagree
 * about which source pixel an output pixel takes; 1:1 takes its own branch in the kernel. */
static const struct { int dw, dh; const char *what; } kVerifyCases[] = {
    { 128, 64, "2x, the integer case" },
    {  96, 48, "1.5x, what 720p on a 1080p display actually needs" },
    {  64, 32, "1:1, which takes its own branch" },
    {  48, 24, "0.75x, a shrink" }
};

int rc_video_self_test(void)
{
    static uint8_t yp[RC_VERIFY_SRC_W * RC_VERIFY_SRC_H] __attribute__((aligned(128)));
    static uint8_t up[(RC_VERIFY_SRC_W / 2) * (RC_VERIFY_SRC_H / 2)] __attribute__((aligned(128)));
    static uint8_t vp[(RC_VERIFY_SRC_W / 2) * (RC_VERIFY_SRC_H / 2)] __attribute__((aligned(128)));
    static uint32_t spu_out[RC_VERIFY_DST_W * RC_VERIFY_DST_H] __attribute__((aligned(128)));
    static uint32_t ppe_out[RC_VERIFY_DST_W * RC_VERIFY_DST_H] __attribute__((aligned(128)));
    int x, ynd;

    s_verified = 0;
    s_verify_match = 0;

    /* Gradients over the full range of luma and both chroma channels, including values that clamp. */
    for (ynd = 0; ynd < RC_VERIFY_SRC_H; ynd++) {
        for (x = 0; x < RC_VERIFY_SRC_W; x++)
            yp[ynd * RC_VERIFY_SRC_W + x] = (uint8_t)((x * 255) / (RC_VERIFY_SRC_W - 1));
    }
    for (ynd = 0; ynd < RC_VERIFY_SRC_H / 2; ynd++) {
        for (x = 0; x < RC_VERIFY_SRC_W / 2; x++) {
            up[ynd * (RC_VERIFY_SRC_W / 2) + x] = (uint8_t)((x * 255) / ((RC_VERIFY_SRC_W / 2) - 1));
            vp[ynd * (RC_VERIFY_SRC_W / 2) + x] =
                (uint8_t)((ynd * 255) / ((RC_VERIFY_SRC_H / 2) - 1));
        }
    }

    s_verify_match = 1;
    for (x = 0; x < (int)(sizeof(kVerifyCases) / sizeof(kVerifyCases[0])); x++) {
        int dw = kVerifyCases[x].dw;
        int dh = kVerifyCases[x].dh;
        uint64_t hs, hp;

        memset(spu_out, 0, sizeof(spu_out));
        memset(ppe_out, 0, sizeof(ppe_out));

        if (rc_spu_yuv_convert(yp, up, vp, RC_VERIFY_SRC_W, RC_VERIFY_SRC_W / 2,
                               RC_VERIFY_SRC_W, RC_VERIFY_SRC_H,
                               spu_out, RC_VERIFY_DST_W * 4, dw, dh) == 0u)
            return 0;   /* no SPEs, or they refused - not a mismatch, and the caller is told apart */

        convert_on_ppe(yp, up, vp, RC_VERIFY_SRC_W, RC_VERIFY_SRC_W / 2,
                       RC_VERIFY_SRC_W, RC_VERIFY_SRC_H,
                       ppe_out, RC_VERIFY_DST_W, dw, dh);

        hs = hash_region(spu_out, RC_VERIFY_DST_W, dw, dh);
        hp = hash_region(ppe_out, RC_VERIFY_DST_W, dw, dh);
        if (hs != hp) {
            s_verify_match = 0;
            s_verify_failed_case = kVerifyCases[x].what;
        }
        /* The last case's hashes are kept for the report; a mismatch keeps its own. */
        if (s_verify_match || s_verify_failed_case == kVerifyCases[x].what) {
            s_verify_hash_spu = hs;
            s_verify_hash_ppe = hp;
        }
    }
    s_verified = 1;
    return 1;
}

const char *rc_video_self_test_failure(void)
{
    return s_verify_failed_case;
}

/* A block of RSX local memory and its gcm offset. Cell writes into it are fast and Cell reads are
 * about a hundred times slower, so it must be written by the Cell and read by the RSX, never the
 * reverse. */
void *rc_video_alloc_rsx(size_t bytes, uint32_t *offset)
{
    void *p;
    u32 off = 0;

    if (!s_open || offset == NULL || bytes == 0u)
        return NULL;
    p = rsxMemalign(128, (u32)bytes);
    if (p == NULL)
        return NULL;
    if (rsxAddressToOffset(p, &off) != 0)
        return NULL;
    *offset = (uint32_t)off;
    return p;
}

/* The same scaled blit, straight from memory the caller already has an offset for. */
unsigned rc_video_blit_rsx_offset(uint32_t src_offset, int width, int height)
{
    int dst_w, dst_h, ox, oy;

    if (!s_open || !s_rsx_scale || width <= 0 || height <= 0)
        return 0u;

    fit_into_display(width, height, &dst_w, &dst_h, &ox, &oy);
    if (dst_w <= 0 || dst_h <= 0)
        return 0u;

    s_scaled_w = dst_w;
    s_scaled_h = dst_h;

    return blit_argb32_on_rsx_from(src_offset, width, height, dst_w, dst_h, ox, oy, s_rsx_linear);
}

/*
 * Maps main memory so the RSX can read it where it is (gcmMapMainMemory); a transfer then reads it
 * with GCM_TRANSFER_MAIN_TO_LOCAL. The address must be megabyte-aligned and the length a whole number
 * of megabytes. Returns 0 on refusal, which is not fatal: the caller keeps its copy into video memory.
 */
int rc_video_map_main(const void *addr, size_t bytes, uint32_t *offset)
{
    u32 off = 0;
    s32 rc;

    if (!s_open || addr == NULL || bytes == 0u || offset == NULL)
        return 0;
    rc = gcmMapMainMemory(addr, (u32)bytes, &off);
    if (rc != 0)
        return 0;
    *offset = (uint32_t)off;
    return 1;
}

/*
 * Queues an unscaled copy of the overlay bitmap over the picture (rsxSetTransferImage). Issued as a
 * command so that it runs after the picture blit queued before it.
 */
void rc_video_overlay_blit(uint32_t src_offset, int src_pitch, int w, int h, int x, int y,
                           int from_main)
{
    if (!s_open || w <= 0 || h <= 0)
        return;
    if (x < 0 || y < 0 || x + w > s_info.width || y + h > s_info.height)
        return;

    /*
     * A plain rectangular copy, so the panel is opaque. Never ask the 2D engine to blend: the scaled
     * blit with A8R8G8B8 and GCM_TRANSFER_OPERATION_BLEND_PREMULT stopped the RSX command processor,
     * and no later flip completed. Which of the two it rejects was not separated.
     */
    /* Orders the PPE's stores before the RSX reads main memory. Nothing has shown this to be needed:
     * see flush_for_rsx in rc_overlay.c. */
    if (from_main)
        __asm__ __volatile__("sync" : : : "memory");

    rsxSetTransferImage(s_context,
                        from_main ? GCM_TRANSFER_MAIN_TO_LOCAL : GCM_TRANSFER_LOCAL_TO_LOCAL,
                        s_offset[s_current ^ 1], (u32)s_info.pitch, (u32)x, (u32)y,
                        src_offset, (u32)src_pitch, 0, 0,
                        (u32)w, (u32)h, 4);
}

/* Selects the RSX scaler and its filter. Off until called. */
void rc_video_set_rsx_scale(int on, int linear)
{
    s_rsx_scale = on;
    s_rsx_linear = linear;
}

void rc_video_rsx_scale_stats(int *available, unsigned *blits, unsigned *refused)
{
    if (available != NULL)
        *available = s_stage_ok;
    if (blits != NULL)
        *blits = s_rsx_blits;
    if (refused != NULL)
        *refused = s_rsx_refused;
}
