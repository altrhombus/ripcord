/*
 * ripcord-ps3 - the on-screen diagnostics overlay. See rc_overlay.h.
 *
 * It draws into its own bitmap, not the back buffer: the picture blit is queued, so the RSX runs it
 * after anything the PPE wrote there and paints over it. The bitmap is copied over the picture by a
 * command issued after the picture's.
 *
 * The bitmap is in main memory, because blending reads the destination and a read from RSX memory is
 * about a hundred times slower than a write. The RSX reads it there through rc_video_map_main; if that
 * mapping is refused, the bitmap is copied to RSX memory when it changes.
 *
 * Figures are fixed pitch and right-aligned, so a changing number does not shuffle its row.
 *
 * The text is rebuilt a few times a second. The copy is queued every frame, because the picture blit
 * clears the back buffer each time.
 */
#include "rc_overlay.h"

#include <stdarg.h>
#include <stdio.h>
#include <malloc.h>
#include <string.h>

#include "rc_font5x7.h"
#include "rc_font_prop.h"
#include "rc_log.h"
#include "rc_sysfont.h"
#include "rc_video_ps3.h"
/* For HALYARD_PAD_*: rc_overlay_glyph takes the same button bits a caller tests input against. */
#include "halyard_input.h"
#include "platform/rc_platform.h"

/* The panel, in design pixels against a 1920x1080 screen. rc_overlay_px converts to real ones. */
#define RC_OV_DESIGN_W     760
#define RC_OV_DESIGN_H     352
#define RC_OV_DESIGN_SCR_H 1080
#define RC_OV_REBUILD_MS   250u

/*
 * The surface is the whole screen, sized for 1080p at most: 8 MB of main memory and 8 MB of video
 * memory there, held for the run. Everything composites in it and one opaque copy reaches the screen.
 * Never hand a blend to the RSX (rc_video_overlay_blit).
 */
#define RC_OV_MAX_W        1920
#define RC_OV_MAX_H        1088

static int s_scr_h = RC_OV_DESIGN_SCR_H;
static int s_w = RC_OV_MAX_W;   /* the bitmap - the whole screen */
static int s_h = RC_OV_MAX_H;
static int s_panel_w = RC_OV_DESIGN_W;
static int s_panel_h = RC_OV_DESIGN_H;

int rc_overlay_px(int design)
{
    return (design * s_scr_h) / RC_OV_DESIGN_SCR_H;
}

static int s_on;
static int s_x = 48;
static int s_y = 40;

static uint32_t *s_bitmap;      /* main memory - drawn into, read from, blended in          */

/* The bitmap's offset in the RSX's main-memory window, and whether the RSX reads it there. */
static uint32_t s_main_offset;
static int s_from_main;

#define RC_OV_MB (1024u * 1024u)

/* Where drawing lands: the surface, or a caller's layer (rc_overlay_target). A layer starts transparent
 * and accumulates alpha; the surface starts opaque and stays opaque. The arithmetic is the same. */
static uint32_t *s_dst;
static int s_dst_pitch;

/* Called with the span each drawn row touched, so a caller caching a layer need not read it back. */
static void (*s_ink)(int y, int x0, int x1);

void rc_overlay_set_ink_hook(void (*hook)(int y, int x0, int x1))
{
    s_ink = hook;
}
static uint32_t *s_vram;        /* RSX memory  - what the per-frame copy actually reads     */
static uint32_t s_offset;
static int s_ready;
static int s_rebuilt;           /* a rebuild happened this frame and owes the RSX a copy    */
static uint64_t s_next_rebuild;

/* Coverage from the system font, one line's worth, cleared per run. */
#define RC_OV_COV_H 72
static unsigned char s_cov[RC_OV_MAX_W * RC_OV_COV_H];
static int s_sysfont;
static int s_want_sysfont;

/* Defined below. */
static float size_for(int scale);
static void blend_px(uint32_t *dst, uint32_t argb, unsigned cov);

/* The panel: what the diagnostics overlay and the status card lay out against. */
int rc_overlay_width(void)  { return s_panel_w; }
int rc_overlay_height(void) { return s_panel_h; }

/* The surface: the whole bitmap. */
int rc_overlay_surface_width(void)  { return s_w; }
int rc_overlay_surface_height(void) { return s_h; }

void rc_overlay_target(uint32_t *px, int pitch)
{
    s_dst = (px != NULL) ? px : s_bitmap;
    s_dst_pitch = (px != NULL && pitch > 0) ? pitch : s_w;
}

uint32_t *rc_overlay_pixels(int *pitch_px)
{
    if (!s_ready)
        return NULL;
    if (pitch_px != NULL)
        *pitch_px = s_w;
    return s_bitmap;
}

/* Preparing allocates the surface and rasterises the atlas, once, at session set-up. Showing only
 * decides whether to draw, so a toggle on the decode thread is cheap. */
static int s_shown;

void rc_overlay_show(int on)
{
    s_shown = on;
}

int rc_overlay_shown(void)
{
    return s_shown;
}

/* Whether the bitmap and atlas exist. */
int rc_overlay_prepared(void)
{
    return s_ready;
}

int rc_overlay_on(void)
{
    return s_on && s_ready && s_shown;
}

/* Straight ARGB in, premultiplied ARGB out. Divides by 255, not >>8, so full opacity stays exactly the
 * input colour. */
static uint32_t premul(uint32_t argb)
{
    unsigned a = (argb >> 24) & 0xffu;
    unsigned r = ((argb >> 16) & 0xffu) * a / 255u;
    unsigned g = ((argb >> 8) & 0xffu) * a / 255u;
    unsigned b = (argb & 0xffu) * a / 255u;

    return (a << 24) | (r << 16) | (g << 8) | b;
}

void rc_overlay_rect(int x, int y, int w, int h, uint32_t argb)
{
    uint32_t c = premul(argb);
    int row, col;

    if (!s_ready || w <= 0 || h <= 0)
        return;
    if (x < 0) { w += x; x = 0; }
    if (y < 0) { h += y; y = 0; }
    if (x + w > s_w) w = s_w - x;
    if (y + h > s_h) h = s_h - y;
    if (w <= 0 || h <= 0)
        return;

    for (row = 0; row < h; row++) {
        uint32_t *p = s_dst + (size_t)(y + row) * (size_t)s_dst_pitch + (size_t)x;

        if (s_ink != NULL)
            s_ink(y + row, x, x + w);
        for (col = 0; col < w; col++)
            p[col] = c;
    }
}

/* A blended fill. It reads every pixel it touches, so it is for the menu, not the stream. */
void rc_overlay_blend_rect(int x, int y, int w, int h, uint32_t argb)
{
    unsigned alpha = (argb >> 24) & 0xffu;
    int row, col;

    if (!s_ready || w <= 0 || h <= 0 || alpha == 0u)
        return;
    if (alpha == 255u) {
        rc_overlay_rect(x, y, w, h, argb);
        return;
    }
    if (x < 0) { w += x; x = 0; }
    if (y < 0) { h += y; y = 0; }
    if (x + w > s_w) w = s_w - x;
    if (y + h > s_h) h = s_h - y;
    if (w <= 0 || h <= 0)
        return;

    for (row = 0; row < h; row++) {
        uint32_t *p = s_dst + (size_t)(y + row) * (size_t)s_dst_pitch + (size_t)x;

        if (s_ink != NULL)
            s_ink(y + row, x, x + w);
        for (col = 0; col < w; col++)
            blend_px(&p[col], argb, alpha);
    }
}

/* ------------------------------------------------------------------------------------------------
 * The button glyphs, drawn from an exact distance to the shape's outline. rc_shell.c has its own
 * rasteriser for its footer, built around its cached layer; only the arithmetic is the same.
 * ------------------------------------------------------------------------------------------------ */

#define OV_SUB      64      /* sub-pixel steps per pixel, for the distance arithmetic */
#define OV_SUB_HALF 32

/* Integer square root. The seed must be a power of four: seeded at 1<<15 this answers sqrt(2v) and
 * saturates, which draws corners at the wrong radius. */
static int ov_isqrt(int v)
{
    int g = 1 << 30;
    int r = 0;

    if (v <= 0)
        return 0;
    while (g > v)
        g >>= 2;
    while (g != 0) {
        if (v >= r + g) {
            v -= r + g;
            r = (r >> 1) + g;
        } else {
            r >>= 1;
        }
        g >>= 2;
    }
    return r;
}

/* Coverage from a signed distance in OV_SUB-ths of a pixel: negative is inside the stroke. */
static unsigned ov_cov(int d)
{
    if (d <= -OV_SUB_HALF)
        return 255u;
    if (d >= OV_SUB_HALF)
        return 0u;
    return (unsigned)((OV_SUB_HALF - d) * 255 / OV_SUB);
}

int rc_overlay_glyph(uint32_t button, int x, int y, int size, uint32_t argb)
{
    unsigned alpha = (argb >> 24) & 0xffu;
    uint32_t rgb = argb & 0x00FFFFFFu;
    int half = (size * OV_SUB) / 2;
    int stroke = (size * OV_SUB * 11) / 100;   /* 11% of the box, which reads at ten feet */
    int radius = (size * OV_SUB * 36) / 100;
    int row, col;

    if (!s_ready || size <= 0 || alpha == 0u)
        return size > 0 ? size : 0;
    if (button != HALYARD_PAD_CIRCLE && button != HALYARD_PAD_CROSS)
        return size;
    if (stroke < OV_SUB)
        stroke = OV_SUB;

    for (row = 0; row < size; row++) {
        int vy = row * OV_SUB + OV_SUB_HALF - half;
        int py = y + row;
        uint32_t *p;

        if (py < 0 || py >= s_h)
            continue;
        p = s_dst + (size_t)py * (size_t)s_dst_pitch;
        if (s_ink != NULL) {
            /* Clipped to the surface: a caller recording ink bounds indexes its rows by these. */
            int ink0 = (x < 0) ? 0 : x;
            int ink1 = (x + size > s_w) ? s_w : x + size;

            if (ink1 > ink0)
                s_ink(py, ink0, ink1);
        }

        for (col = 0; col < size; col++) {
            int vx = col * OV_SUB + OV_SUB_HALF - half;
            int px = x + col;
            int d;
            unsigned c;

            if (px < 0 || px >= s_w)
                continue;

            if (button == HALYARD_PAD_CIRCLE) {
                int dist = ov_isqrt(vx * vx + vy * vy) - radius;

                if (dist < 0)
                    dist = -dist;
                d = dist - stroke / 2;
            } else {
                /* Two bars through the centre at forty-five degrees. The perpendicular distance to
                 * such a line is |vx -+ vy| / sqrt(2), and 181/256 is that divisor. The bars are then
                 * cut to length. */
                int a = vx - vy, b = vx + vy;
                int da, db, ext;

                if (a < 0) a = -a;
                if (b < 0) b = -b;
                da = (a * 181) / 256;
                db = (b * 181) / 256;
                d = (da < db) ? da : db;
                ext = (vx < 0 ? -vx : vx);
                if ((vy < 0 ? -vy : vy) > ext)
                    ext = (vy < 0 ? -vy : vy);
                if (ext - radius > d - stroke / 2)
                    d = ext - radius + stroke / 2;
                d -= stroke / 2;
            }

            c = ov_cov(d);
            if (c != 0u)
                blend_px(&p[px], rgb, (alpha * c) / 255u);
        }
    }
    return size;
}

void rc_overlay_set_system_font(int on)
{
    s_want_sysfont = on;
}

void rc_overlay_set(int on)
{
    rc_video_info info;

    s_on = on;
    if (on && !s_ready) {
        /* The display's height drives the atlas sizes, the panel and rc_overlay_px. Read once: it
         * cannot change without the display being reopened. */
        if (rc_video_info_get(&info) && info.height > 0) {
            s_scr_h = info.height;
            s_x = rc_overlay_px(48);
            s_y = rc_overlay_px(32);
            s_w = info.width;
            s_h = info.height;
            if (s_w > RC_OV_MAX_W)
                s_w = RC_OV_MAX_W;
            if (s_h > RC_OV_MAX_H)
                s_h = RC_OV_MAX_H;
            s_panel_w = rc_overlay_px(RC_OV_DESIGN_W);
            s_panel_h = rc_overlay_px(RC_OV_DESIGN_H);
            if (s_panel_w > s_w - s_x * 2)
                s_panel_w = s_w - s_x * 2;
            if (s_panel_h > s_h - s_y * 2)
                s_panel_h = s_h - s_y * 2;
        }
        if (s_w <= 0 || s_h <= 0)
            return;
        /* Megabyte-aligned and a whole number of megabytes, so rc_video_map_main can give the RSX a
         * window onto it. A refusal falls back to the copy into video memory. */
        {
            size_t want = (size_t)s_w * (size_t)s_h * 4u;
            size_t mapped = (want + (RC_OV_MB - 1u)) & ~(size_t)(RC_OV_MB - 1u);

            s_bitmap = (uint32_t *)memalign(RC_OV_MB, mapped);
            s_vram = (uint32_t *)rc_video_alloc_rsx(want, &s_offset);
            s_ready = (s_bitmap != NULL && s_vram != NULL);
            if (s_ready && rc_video_map_main(s_bitmap, mapped, &s_main_offset))
                s_from_main = 1;
            rc_log("overlay: the RSX %s read the bitmap where it is - the per-frame copy is %s\n",
                   s_from_main ? "will" : "will NOT",
                   s_from_main ? "gone" : "still needed");
        }
        s_dst = s_bitmap;
        s_dst_pitch = s_w;

        /* The console's own face if it was asked for and opens; the drawn one if not. */
        if (s_ready && s_want_sysfont)
            s_sysfont = rc_sysfont_open(size_for(1), size_for(2), size_for(3));
    }
}

int rc_overlay_using_system_font(void)
{
    return s_sysfont;
}

/* One glyph, from rows of bits. `msb` is the mask for the leftmost column: the two fonts pack from
 * opposite ends of the byte (5 wide in the low bits, up to 8 wide from the top). */
static void draw_bits(int x, int y, int scale, const unsigned char *rows, int nrows, int width,
                      unsigned msb, uint32_t premul_colour)
{
    int gy, gx, sy, sx;

    for (gy = 0; gy < nrows; gy++) {
        unsigned char bits = rows[gy];

        for (gx = 0; gx < width; gx++) {
            if ((bits & (msb >> gx)) == 0u)
                continue;
            for (sy = 0; sy < scale; sy++) {
                int py = y + gy * scale + sy;
                int px = x + gx * scale;
                uint32_t *p;

                if (py < 0 || py >= s_h)
                    continue;
                p = s_dst + (size_t)py * (size_t)s_dst_pitch;
                for (sx = 0; sx < scale; sx++) {
                    if (px + sx >= 0 && px + sx < s_w)
                        p[px + sx] = premul_colour;
                }
            }
        }
    }
}

/* Monospaced 5x7, for numbers. */
static void draw_mono_char(int x, int y, int scale, char c, uint32_t premul_colour)
{
    if (c >= 'a' && c <= 'z')
        c = (char)(c - 'a' + 'A');
    if (c < RC_FONT_FIRST || c > RC_FONT_LAST)
        return;
    draw_bits(x, y, scale, kFont5x7[c - RC_FONT_FIRST], RC_FONT_H, RC_FONT_W, 0x10u, premul_colour);
}

/* Proportional, for words. Returns the advance. */
static int draw_prop_char(int x, int y, int scale, char c, uint32_t premul_colour)
{
    const rc_prop_glyph *g;

    if (c < RC_PROP_FIRST || c > RC_PROP_LAST)
        c = '?';
    g = &kFontProp[c - RC_PROP_FIRST];
    draw_bits(x, y, scale, g->row, RC_PROP_ROWS, g->width, 0x80u, premul_colour);
    return ((int)g->width + RC_PROP_GAP) * scale;
}

static int prop_width(const char *text, int scale)
{
    int w = 0, i;

    for (i = 0; text[i] != '\0'; i++) {
        char c = text[i];

        if (c < RC_PROP_FIRST || c > RC_PROP_LAST)
            c = '?';
        w += ((int)kFontProp[c - RC_PROP_FIRST].width + RC_PROP_GAP) * scale;
    }
    return w;
}

/* One pixel of antialiased text: `cov` of the colour over what is already there. The destination holds
 * premultiplied colour, and the alpha is computed the same way, so this serves both the opaque surface
 * and a transparent layer. */
static void blend_px(uint32_t *dst, uint32_t argb, unsigned cov)
{
    unsigned inv = 255u - cov;
    uint32_t d = *dst;
    unsigned a = cov + (((d >> 24) & 0xffu) * inv) / 255u;
    unsigned r = ((((argb >> 16) & 0xffu) * cov) + (((d >> 16) & 0xffu) * inv)) / 255u;
    unsigned g = ((((argb >> 8) & 0xffu) * cov) + (((d >> 8) & 0xffu) * inv)) / 255u;
    unsigned b = (((argb & 0xffu) * cov) + ((d & 0xffu) * inv)) / 255u;

    if (a > 255u)
        a = 255u;
    *dst = (a << 24) | (r << 16) | (g << 8) | b;
}

/* The system face's size for a `scale`: 1 body, 2 heading, 3 display, in design pixels. In the drawn
 * font `scale` multiplies every pixel instead. */
static float size_for(int scale)
{
    if (scale >= 3)
        return (float)rc_overlay_px(56);   /* the shell's wordmark and console names */
    return (float)rc_overlay_px((scale >= 2) ? 34 : 24);
}

/* A run in the console's own face. `y` is the top of the line, not the baseline. */
static void draw_sys(int x, int y, int scale, uint32_t argb, const char *text)
{
    int base, w, x0, x1;
    int row, col, h;

    rc_sysfont_set_size(size_for(scale));
    base = rc_sysfont_ascent();

    /* A run off the surface draws nothing. Callers measure a string by drawing it at y = -10000. */
    if (y >= s_h || y + RC_OV_COV_H <= 0)
        return;

    /* Only the columns this run touches are cleared and composited. */
    w = rc_sysfont_render(NULL, 0, 0, 0, 0, text);
    x0 = x - 2;
    x1 = x + w + 2;
    if (x0 < 0)
        x0 = 0;
    if (x1 > s_w)
        x1 = s_w;
    if (x1 <= x0)
        return;

    h = RC_OV_COV_H;
    if (y + h > s_h)
        h = s_h - y;
    if (h <= 0)
        return;

    for (row = 0; row < RC_OV_COV_H; row++)
        memset(s_cov + (size_t)row * (size_t)s_w + (size_t)x0, 0, (size_t)(x1 - x0));

    (void)rc_sysfont_render(s_cov, s_w, RC_OV_COV_H, x, base, text);

    for (row = 0; row < h; row++) {
        const unsigned char *src = s_cov + (size_t)row * (size_t)s_w;
        uint32_t *dst = s_dst + (size_t)(y + row) * (size_t)s_dst_pitch;

        if (y + row < 0)
            continue;
        if (s_ink != NULL)
            s_ink(y + row, x0, x1);
        for (col = x0; col < x1; col++) {
            if (src[col] != 0u)
                blend_px(&dst[col], argb, src[col]);
        }
    }
}

static void draw_prop(int x, int y, int scale, uint32_t argb, const char *text)
{
    uint32_t c;
    int i;

    if (s_sysfont) {
        draw_sys(x, y, scale, argb, text);
        return;
    }
    /* The drawn font is doubled: `scale` 1 is body text in the system face, and 9 px in this one. */
    c = premul(argb);
    scale *= 2;
    for (i = 0; text[i] != '\0'; i++)
        x += draw_prop_char(x, y, scale, text[i], c);
}

/* Measured through whichever face is in use. */
static int text_width(const char *text, int scale)
{
    if (s_sysfont) {
        rc_sysfont_set_size(size_for(scale));
        return rc_sysfont_render(NULL, 0, 0, 0, 0, text);
    }
    return prop_width(text, scale * 2);
}

/* The same, for a figure: tabular cells are wider than the digits in them. Measuring and drawing must
 * agree or right-aligned numbers drift. */
static int num_width(const char *text, int scale)
{
    int w;

    if (!s_sysfont)
        return (int)strlen(text) * (RC_FONT_W + 1) * scale * 2;
    rc_sysfont_set_size(size_for(scale));
    rc_sysfont_set_tabular(1);
    w = rc_sysfont_render(NULL, 0, 0, 0, 0, text);
    rc_sysfont_set_tabular(0);
    return w;
}

/* Figures: tabular in the system face, the monospaced 5x7 in the drawn fallback. */
static void draw_mono(int x, int y, int scale, uint32_t argb, const char *text)
{
    uint32_t c;
    int i;

    if (s_sysfont) {
        rc_sysfont_set_tabular(1);
        draw_sys(x, y, scale, argb, text);
        rc_sysfont_set_tabular(0);
        return;
    }
    c = premul(argb);

    /* Doubled, as in draw_prop. */
    scale *= 2;
    for (i = 0; text[i] != '\0'; i++) {
        draw_mono_char(x, y, scale, text[i], c);
        x += (RC_FONT_W + 1) * scale;
    }
}

/* The time spent in text runs and their count, for rc_overlay_text_cost. */
static uint64_t s_text_us;
static unsigned s_text_runs;

void rc_overlay_text_cost(unsigned *us, unsigned *runs, int reset)
{
    if (us != NULL)
        *us = (unsigned)s_text_us;
    if (runs != NULL)
        *runs = s_text_runs;
    if (reset) {
        s_text_us = 0u;
        s_text_runs = 0u;
    }
}

static void draw_prop_timed(int x, int y, int scale, uint32_t argb, const char *text)
{
    uint64_t at = rc_tick();

    draw_prop(x, y, scale, argb, text);
    s_text_us += ((rc_tick() - at) * 1000000u) / rc_tick_hz();
    s_text_runs++;
}

int rc_overlay_text(int x, int y, int scale, uint32_t argb, const char *fmt, ...)
{
    char text[96];
    va_list ap;

    if (!s_ready)
        return 0;
    va_start(ap, fmt);
    (void)vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);
    draw_prop_timed(x, y, scale, argb, text);
    return text_width(text, scale);
}

void rc_overlay_text_right(int x, int y, int scale, uint32_t argb, const char *fmt, ...)
{
    char text[96];
    va_list ap;

    if (!s_ready)
        return;
    va_start(ap, fmt);
    (void)vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);
    draw_prop_timed(x - text_width(text, scale), y, scale, argb, text);
}

int rc_overlay_num_width(int scale, const char *fmt, ...)
{
    char text[96];
    va_list ap;

    va_start(ap, fmt);
    (void)vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);
    return num_width(text, scale);
}

int rc_overlay_num(int x, int y, int scale, uint32_t argb, const char *fmt, ...)
{
    char text[96];
    va_list ap;

    if (!s_ready)
        return 0;
    va_start(ap, fmt);
    (void)vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);
    draw_mono(x, y, scale, argb, text);
    return num_width(text, scale);
}

/* The right edge lands on x, so digits grow leftwards. */
void rc_overlay_num_right(int x, int y, int scale, uint32_t argb, const char *fmt, ...)
{
    char text[96];
    va_list ap;

    if (!s_ready)
        return;
    va_start(ap, fmt);
    (void)vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);
    draw_mono(x - num_width(text, scale), y, scale, argb, text);
}

void rc_overlay_bars(int x, int y, int w, int h, const unsigned *v, unsigned n, unsigned max,
                     uint32_t argb)
{
    unsigned i;
    int bar_w;

    if (!s_ready || n == 0u || h <= 0)
        return;
    bar_w = w / (int)n;
    if (bar_w < 1)
        bar_w = 1;
    if (max == 0u)
        max = 1u;

    for (i = 0u; i < n; i++) {
        unsigned value = (v[i] > max) ? max : v[i];
        int bh = (int)((unsigned long)value * (unsigned long)h / max);
        int bx = x + (int)i * bar_w;

        /* The track first and the bar over it, so a low value does not look like a missing one. */
        rc_overlay_rect(bx, y, bar_w - 1, h, RC_OV_TRACK);
        if (bh < 1)
            bh = 1;
        rc_overlay_rect(bx, y + h - bh, bar_w - 1, bh, argb);
    }
}

/* The baseline offset for a size. */
int rc_overlay_ascent(int scale)
{
    if (s_sysfont) {
        rc_sysfont_set_size(size_for(scale));
        return rc_sysfont_ascent();
    }
    return RC_FONT_H * scale * 2;
}

int rc_overlay_cap_height(int scale)
{
    if (s_sysfont) {
        rc_sysfont_set_size(size_for(scale));
        return rc_sysfont_cap_height();
    }
    /* The drawn font has no descenders and no accents: its cell is its capital. */
    return RC_FONT_H * scale * 2;
}

int rc_overlay_text_y(int box_y, int box_h, int scale)
{
    /* rc_overlay_text takes the top of the run; the baseline is that plus the ascent. */
    return box_y + (box_h + rc_overlay_cap_height(scale)) / 2 - rc_overlay_ascent(scale);
}

/* A rebuild that ignores the throttle, for a caller that draws when its state changes. */
int rc_overlay_begin_now(void)
{
    if (!s_ready)
        return 0;
    /* Clears only the panel, not the whole surface. */
    rc_overlay_rect(0, 0, s_panel_w, s_panel_h, 0x00000000u);
    s_rebuilt = 1;
    return 1;
}

int rc_overlay_begin_surface(int clear)
{
    if (!s_ready)
        return 0;
    if (clear)
        rc_overlay_rect(0, 0, s_w, s_h, 0xFF000000u);
    s_rebuilt = 1;
    return 1;
}

int rc_overlay_begin(void)
{
    uint64_t now;

    if (!s_on || !s_ready)
        return 0;

    now = rc_time_ms();
    if (now < s_next_rebuild)
        return 0;
    s_next_rebuild = now + RC_OV_REBUILD_MS;
    s_rebuilt = 1;

    /* Cleared to fully transparent: the corners the caller leaves alone stay see-through. */
    rc_overlay_rect(0, 0, s_panel_w, s_panel_h, 0x00000000u);
    return 1;
}

/*
 * Pushes the bitmap out of the cache before the RSX reads it. Nothing has shown this to fix anything.
 * It is kept because the RSX reads a buffer the PPE writes through its cache, and whether that read
 * snoops the PPE's L2 is unknown. Costs about 0.5 ms a frame. To test removing it, do a long run
 * watching for one bad frame.
 */
static void flush_for_rsx(int h)
{
#if defined(__powerpc__) || defined(__PPC__) || defined(__powerpc64__)
    const char *p = (const char *)s_bitmap;
    size_t bytes = (size_t)s_w * (size_t)h * 4u;
    size_t i;

    for (i = 0; i < bytes; i += 128u)
        __asm__ __volatile__("dcbf 0,%0" : : "r"(p + i) : "memory");
    __asm__ __volatile__("sync" : : : "memory");
#else
    (void)h;
#endif
}

int rc_overlay_reads_main(void)
{
    return s_from_main;
}

/* The copy, without the `shown` gate. */
void rc_overlay_end_now(int x, int y, int w, int h)
{
    if (!s_ready)
        return;
    if (w <= 0 || w > s_w)
        w = s_w;
    if (h <= 0 || h > s_h)
        h = s_h;
    /* Copied only when something was drawn: the shell calls this at the flip rate. */
    if (s_rebuilt) {
        if (!s_from_main)
            memcpy(s_vram, s_bitmap, (size_t)s_w * (size_t)s_h * 4u);
        s_rebuilt = 0;
    }
    if (s_from_main)
        flush_for_rsx(h);
    /* The position is an argument, not shared state, and only the region the caller drew is copied. */
    rc_video_overlay_blit(s_from_main ? s_main_offset : s_offset, s_w * 4, w, h, x, y,
                          s_from_main);
}

void rc_overlay_end(void)
{
    if (!s_on || !s_ready)
        return;

    /* The copy across is needed only when the RSX cannot read the bitmap where it is, and only when
     * the panel changed. */
    if (s_rebuilt) {
        if (!s_from_main)
            memcpy(s_vram, s_bitmap, (size_t)s_w * (size_t)s_h * 4u);
        s_rebuilt = 0;
    }
    rc_video_overlay_blit(s_from_main ? s_main_offset : s_offset, s_w * 4,
                          s_panel_w, s_panel_h, s_x, s_y, s_from_main);
}
