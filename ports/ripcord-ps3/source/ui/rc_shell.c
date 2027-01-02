/* See rc_shell.h. */
#include "rc_shell.h"

#include <malloc.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include <sysutil/sysutil.h>

#include "rc_wave.h"

#include "halyard_pairing_file.h"
#include "rc_build_id.h"
#include "rc_discover.h"
#include "rc_log.h"
#include "rc_menu.h"
#include "rc_overlay.h"
#include "rc_pad_ps3.h"
#include "rc_pair_ps3.h"
#include "rc_thermal.h"
#include "rc_platform.h"
#include "rc_platform_ps3.h"
#include "rc_video_ps3.h"

/* ------------------------------------------------------------------------------------------------
 * Layout, in design pixels against a 1920x1080 screen. sx() and sy() convert to real ones, each axis
 * independently, because the layout fills the screen. (rc_overlay_px scales by height alone.)
 */
#define SH_MARGIN     120
#define SH_WORD_Y      74     /* the wordmark's top edge */
#define SH_RULE_Y     150
#define SH_CARD_W     360
#define SH_CARD_H     430
#define SH_CARD_GAP    54
#define SH_CARD_MID   560     /* the centre line the row sits on */
#define SH_DESC_Y     900
#define SH_HINT_Y     976

/* The card, lifted and brightened when it is the one you are on. */
#define SH_SELECT_LIFT 18


#define SH_BACKDROP   0xFF05070Bu

/* How long a held direction waits before it repeats, and then how fast. */
#define SH_REPEAT_DELAY_MS 340u
#define SH_REPEAT_RATE_MS   90u

/* How long a broadcast waits for consoles to answer. */
#define SH_DISCOVER_MS 1500u

/* ------------------------------------------------------------------------------------------------ */

/* Row ids. Rows are addressed by id, not by index (rc_menu.h). */
enum {
    /* A row that is text, not a control. Nothing dispatches on it. */
    SH_ID_NONE = 0,
    SH_ID_PAIR_NEW = 1,
    SH_ID_SEARCH,
    SH_ID_SETTINGS,
    SH_ID_ABOUT,
    SH_ID_QUIT,
    SH_ID_BACK,
    SH_ID_FORGET_YES,
    SH_ID_FORGET_NO,

    SH_ID_RESOLUTION = 20,
    SH_ID_FPS,
    SH_ID_BITRATE,
    SH_ID_SCALER,
    SH_ID_SMOOTHING,
    SH_ID_DIAGNOSTICS,
    SH_ID_REST,
    SH_ID_LOSS,

    SH_ID_CONSOLE_BASE = 100,  /* + the index into s_found - a console that answered and is not paired */
    SH_ID_PAIRED_BASE  = 200   /* + the index into s_set    - one this PS3 already has keys for       */
};

static rc_menu s_menu;
static rc_discover_result s_found;
static int s_found_count;
static int s_searched;              /* a broadcast has been run at least once this session */

/* Every paired console: the file holds them all, and writing one record over it would destroy the
 * others' keys (halyard_pairing_file.h). `s_settings` is separate so an unpaired PS3 has settings. */
static halyard_pairing_set s_set;
static halyard_pairing_record s_settings;
static const char *s_record_dir;    /* where it was loaded from, so it is saved back to the same place */

/* Whether anything changed. The pairing file is written only then: a write truncates first, and the
 * file holds keys that cannot be regenerated without pairing again. */
static int s_dirty;

static uint32_t s_prev_buttons;
static uint64_t s_repeat_at;

/* ------------------------------------------------------------------------------------------------
 * The record
 */

/* Loaded from the same ordered list of directories rc_connect uses, so both read the same file. */
static void load_record(const char *const *dirs, int dir_count)
{
    int i;
    int loaded = 0;

    memset(&s_set, 0, sizeof(s_set));
    s_set.selected = -1;
    s_record_dir = NULL;

    for (i = 0; i < dir_count && !loaded; i++) {
        if (halyard_pairing_file_load_set(dirs[i], &s_set) > 0) {
            loaded = 1;
            s_record_dir = dirs[i];
        }
    }

    s_dirty = 0;
    if (loaded) {
        /* Identical in every entry by construction, so any of them carries the settings. */
        s_settings = s_set.console[0];
        rc_log("shell: %d console(s) paired\n", s_set.count);
    } else {
        /* The loader's defaults are libripcord's, not this port's. Overwrite them. */
        memset(&s_set, 0, sizeof(s_set));
        s_set.selected = -1;
        memset(&s_settings, 0, sizeof(s_settings));
        rc_pair_apply_port_defaults(&s_settings);
        s_record_dir = rc_pair_record_dir();
        rc_log("shell: nothing paired yet\n");
    }
}

static void save_record(void)
{
    const char *dir = (s_record_dir != NULL) ? s_record_dir : rc_pair_record_dir();

    /* Settings live with the consoles, so there is nowhere to save them until one is paired. Logged. */
    if (s_set.count <= 0) {
        rc_log("shell: nothing is paired, so there is nowhere to save settings yet\n");
        return;
    }
    if (!s_dirty) {
        rc_log("shell: nothing changed - the pairing file is left alone\n");
        return;
    }
    halyard_pairing_set_apply_settings(&s_set, &s_settings);
    if (halyard_pairing_file_save_set(dir, &s_set)) {
        s_dirty = 0;
        rc_log("shell: saved (%d console(s))\n", s_set.count);
    }
    else
        rc_log("shell: settings could NOT be saved\n");
}

/* ------------------------------------------------------------------------------------------------
 * Drawing
 */

static int s_scr_w = 1920, s_scr_h = 1080;
static uint32_t s_accent = 0xFF4A9EFFu;

/* Design pixels to real ones, on each axis independently. */
static int sx(int v) { return (v * s_scr_w) / 1920; }
static int sy(int v) { return (v * s_scr_h) / 1080; }

/* Which button confirms is the console's setting: circle on Japanese hardware, cross elsewhere. Read
 * once; every glyph, prompt and handler follows it. */
static uint32_t s_enter = HALYARD_PAD_CROSS;
static uint32_t s_back  = HALYARD_PAD_CIRCLE;

static void read_enter_button(void)
{
    s32 value = 0;

    if (sysUtilGetSystemParamInt(SYSUTIL_SYSTEMPARAM_ID_ENTER_BUTTON_ASSIGN, &value) != 0) {
        rc_log("shell: the console did not say which button is enter - assuming cross\n");
        return;
    }
    /* [X] 0 is circle-confirms and 1 is cross-confirms. The parameter is documented to exist and its
     * values are not, so this is an assumption. The fallback is the cross. */
    if (value == 0) {
        s_enter = HALYARD_PAD_CIRCLE;
        s_back = HALYARD_PAD_CROSS;
    }
    rc_log("shell: enter is %s on this console\n", (s_enter == HALYARD_PAD_CROSS) ? "cross" : "circle");
}

/* ------------------------------------------------------------------------------------------------ */

/*
 * Shapes, by distance. A rounded rectangle has an exact distance function:
 *
 *     dx = max(|px - cx| - (w/2 - r), 0)
 *     dy = max(|py - cy| - (h/2 - r), 0)
 *      d = sqrt(dx*dx + dy*dy) - r
 *
 * Negative inside, zero on the edge. Coverage is a one-pixel ramp read off it, so a pixel gets the same
 * coverage on every frame whatever is behind it.
 */

/* Sub-pixel steps per pixel. This is also the number of distinct alphas an edge can take. */
#define SH_SUB      64
#define SH_SUB_HALF (SH_SUB / 2)

/* Integer square root, exact. The seed must be a power of four, and 1<<30 is the largest that fits an
 * int. Any other seed gives wrong answers and draws corners at the wrong radius. */
static int isqrt_i(int v)
{
    unsigned rem, root = 0u, b = 1u << 30;

    if (v <= 0)
        return 0;
    rem = (unsigned)v;
    while (b > rem)
        b >>= 2;
    while (b != 0u) {
        if (rem >= root + b) {
            rem -= root + b;
            root = (root >> 1) + b;
        } else {
            root >>= 1;
        }
        b >>= 2;
    }
    return (int)root;
}

/* The buffer being drawn into, held so a pixel costs a store and not a call. */
static uint32_t *s_px;
static int s_pitch;

/* The bounds of the buffer being drawn into, for clipping. Not the screen's size: sx() and sy() read
 * s_scr_w and s_scr_h, which must stay the real display's even while drawing into the sprite. */
static int s_clip_w, s_clip_h;

/* Reports the span a shape may touch on a row to whichever buffer is being drawn into, the layer or
 * the sprite. Every shape must call it: the composite reads only the recorded spans. */
static void note_ink(int y, int x0, int x1);

/* Defined with the other blends, below. */
static void blend_one(uint32_t *p, uint32_t rgb, unsigned a);

/* Timers inside the drawing, one per part. The glow and the card shapes are per card drawn
 * (s_cards_drawn), since draw_card runs for the layer's cards and for the sprite. */
static uint64_t s_sum_glow, s_sum_shape, s_sum_text, s_sum_cards, s_sum_header;
static unsigned s_cards_drawn;
static uint64_t s_shape_at;

static unsigned us_since(uint64_t t)
{
    return (unsigned)(((rc_tick() - t) * 1000000u) / rc_tick_hz());
}

/* A bounds-checked single pixel, for the glyphs. The alpha is computed, not forced to 255, because the
 * shapes also draw into a transparent layer. */
static void blend_at(int x, int y, uint32_t rgb, unsigned a)
{
    if (a == 0u || s_px == NULL || x < 0 || y < 0 || x >= s_clip_w || y >= s_clip_h)
        return;
    blend_one(&s_px[(size_t)y * (size_t)s_pitch + (size_t)x], rgb, a);
}

/* Coverage from a signed distance in SH_SUB-ths of a pixel: a one-pixel ramp centred on the edge. */
static unsigned cov_from(int d)
{
    if (d <= -SH_SUB_HALF)
        return 255u;
    if (d >= SH_SUB_HALF)
        return 0u;
    return (unsigned)((SH_SUB_HALF - d) * 255 / SH_SUB);
}

/* A rounded rectangle, set up for its signed distance in SH_SUB-ths of a pixel. The fill, the outline
 * and the glow all read this one shape. */
typedef struct { int cx, cy, hw, hh, r; } sh_rrect;

static void rrect_set(sh_rrect *s, int x, int y, int w, int h, int r)
{
    if (r * 2 > w) r = w / 2;
    if (r * 2 > h) r = h / 2;
    if (r < 0) r = 0;
    s->cx = (x * 2 + w) * SH_SUB_HALF;
    s->cy = (y * 2 + h) * SH_SUB_HALF;
    s->hw = (w * SH_SUB) / 2 - r * SH_SUB;
    s->hh = (h * SH_SUB) / 2 - r * SH_SUB;
    s->r = r * SH_SUB;
}

/* The row's vertical term, computed once per row. */
static int rrect_dy(const sh_rrect *s, int row)
{
    int py = row * SH_SUB + SH_SUB_HALF;
    int dy = (py > s->cy ? py - s->cy : s->cy - py) - s->hh;

    return dy < 0 ? 0 : dy;
}

static int rrect_dist(const sh_rrect *s, int col, int dy)
{
    int px = col * SH_SUB + SH_SUB_HALF;
    int dx = (px > s->cx ? px - s->cx : s->cx - px) - s->hw;

    if (dx < 0)
        dx = 0;
    /* The square root is only needed in a corner. Along an edge one axis is zero and the distance is
     * the other one. */
    if (dx == 0)
        return dy - s->r;
    if (dy == 0)
        return dx - s->r;
    return isqrt_i(dx * dx + dy * dy) - s->r;
}

/* Exact division by 255 for a value in 0..65535. */
static unsigned div255(unsigned v)
{
    v += 128u;
    return (v + (v >> 8)) >> 8;
}

/*
 * The blend for a span, by table. For one span the colour and the alpha are constant, so a channel's
 * result depends only on its destination byte. Three 256-entry tables turn the inner loop into loads
 * and ors, with no multiply. The tables are cached on the colour and alpha that built them.
 */
static uint32_t s_lut_r[256], s_lut_g[256], s_lut_b[256], s_lut_a[256];
static uint32_t s_lut_key_rgb = 1u;  /* an impossible colour - the top byte is never set here */
static unsigned s_lut_key_a = 256u;  /* and an impossible alpha, so the first call always builds */

static void blend_lut_for(uint32_t rgb, unsigned a)
{
    unsigned inv = 255u - a;
    unsigned sr = ((rgb >> 16) & 0xffu) * a;
    unsigned sg = ((rgb >> 8) & 0xffu) * a;
    unsigned sb = (rgb & 0xffu) * a;
    int v;

    if (rgb == s_lut_key_rgb && a == s_lut_key_a)
        return;
    for (v = 0; v < 256; v++) {
        unsigned d = (unsigned)v * inv;
        unsigned ao = a + div255((unsigned)v * inv);

        if (ao > 255u)
            ao = 255u;
        s_lut_r[v] = div255(sr + d) << 16;
        s_lut_g[v] = div255(sg + d) << 8;
        s_lut_b[v] = div255(sb + d);
        s_lut_a[v] = ao << 24;     /* the layer accumulates coverage; the surface is already 255 */
    }
    s_lut_key_rgb = rgb;
    s_lut_key_a = a;
}

/* One pixel at an alpha of its own. Never send varying alpha through blend_span: its table is keyed on
 * the alpha and would be rebuilt for every pixel. */
static void blend_one(uint32_t *p, uint32_t rgb, unsigned a)
{
    uint32_t d;
    unsigned inv, ao;

    if (a == 0u)
        return;
    if (a >= 255u) {
        *p = 0xff000000u | rgb;
        return;
    }
    d = *p;
    inv = 255u - a;
    /* The alpha is computed, not forced: the layer starts transparent and accumulates coverage, and on
     * the opaque surface the arithmetic arrives back at 255. */
    ao = a + div255(((d >> 24) & 0xffu) * inv);
    if (ao > 255u)
        ao = 255u;
    *p = (ao << 24)
       | (div255(((rgb >> 16) & 0xffu) * a + ((d >> 16) & 0xffu) * inv) << 16)
       | (div255(((rgb >> 8) & 0xffu) * a + ((d >> 8) & 0xffu) * inv) << 8)
       |  div255((rgb & 0xffu) * a + (d & 0xffu) * inv);
}

/* One horizontal run at a single alpha. */
static void blend_span(uint32_t *row, int x0, int x1, uint32_t rgb, unsigned a)
{
    int x;

    if (a == 0u || x1 <= x0)
        return;
    if (a >= 255u) {
        uint32_t c = 0xff000000u | rgb;

        for (x = x0; x < x1; x++)
            row[x] = c;
        return;
    }
    blend_lut_for(rgb, a);

    for (x = x0; x < x1; x++) {
        uint32_t d = row[x];

        row[x] = s_lut_a[d >> 24]
               | s_lut_r[(d >> 16) & 0xffu]
               | s_lut_g[(d >> 8) & 0xffu]
               | s_lut_b[d & 0xffu];
    }
}

/*
 * One rounded rectangle, filled when `t` is 0 and outlined at thickness `t` otherwise.
 *
 * Drawn a span at a time. Between the corners the distance is dy - r, a function of the row alone, so
 * each row is a flat middle at one coverage and two ends where the distance is computed per pixel.
 */
static void rounded_shape(int x, int y, int w, int h, int r, int t, uint32_t argb)
{
    unsigned alpha = (argb >> 24) & 0xffu;
    uint32_t rgb = argb & 0x00FFFFFFu;
    sh_rrect box;
    int row, t_sub = t * SH_SUB;
    int lo = x - 1, hi = x + w + 1;

    if (w <= 0 || h <= 0 || alpha == 0u || s_px == NULL)
        return;
    rrect_set(&box, x, y, w, h, r);
    if (lo < 0) lo = 0;
    if (hi > s_clip_w) hi = s_clip_w;
    if (hi <= lo)
        return;

    for (row = y - 1; row <= y + h; row++) {
        uint32_t *dst;
        int dy, col, flat_lo, flat_hi;
        unsigned flat;

        if (row < 0 || row >= s_clip_h)
            continue;
        dy = rrect_dy(&box, row);
        /* Nothing on this row is inside if it is already further out than the radius allows. */
        if (dy - box.r >= SH_SUB_HALF && t == 0)
            continue;

        dst = s_px + (size_t)row * (size_t)s_pitch;
        note_ink(row, lo, hi);

        /* The straight band. box.hw is the half-width with the corner radius already removed. */
        flat_lo = (box.cx - box.hw) / SH_SUB;
        flat_hi = (box.cx + box.hw) / SH_SUB;
        if (flat_lo < lo) flat_lo = lo;
        if (flat_hi > hi) flat_hi = hi;

        if (t <= 0) {
            flat = cov_from(dy - box.r);
        } else {
            unsigned outer = cov_from(dy - box.r);
            unsigned inner = cov_from(-((dy - box.r) + t_sub));

            flat = (outer < inner) ? outer : inner;
        }
        if (flat_hi > flat_lo)
            blend_span(dst, flat_lo, flat_hi, rgb, div255(alpha * flat));

        /* The two ends, where the corner arc is. */
        for (col = lo; col < hi; col++) {
            int d;
            unsigned c;

            if (col >= flat_lo && col < flat_hi)
                continue;
            d = rrect_dist(&box, col, dy);

            if (t <= 0) {
                c = cov_from(d);
            } else {
                unsigned outer = cov_from(d);
                unsigned inner = cov_from(-(d + t_sub));

                c = (outer < inner) ? outer : inner;
            }
            if (c != 0u)
                blend_one(&dst[col], rgb, div255(alpha * c));
        }
    }
}

/*
 * The glow: alpha falls as the square of how far outside the card a pixel is, in one continuous pass.
 *
 * It is not in the cached layer, because it breathes. The shape is rasterised once, on a rebuild, into
 * a coverage mask the size of a box around the card, and each frame multiplies the mask by one scalar.
 *
 * Its inside is not painted, apart from one pixel of overlap under the card's antialiased edge.
 */
#define SH_GLOW_MAX      2048
#define SH_GLOW_MASK_W    540
#define SH_GLOW_MASK_H    640

static unsigned char s_glow_mask[SH_GLOW_MASK_W * SH_GLOW_MASK_H];
static short s_glow_lo[SH_GLOW_MASK_H], s_glow_hi[SH_GLOW_MASK_H];
static int s_glow_x, s_glow_y, s_glow_w, s_glow_h;
static uint32_t s_glow_rgb;
static int s_glow_live;

static void glow_capture(int x, int y, int w, int h, int r, int spread, uint32_t argb)
{
    static unsigned char fall[SH_GLOW_MAX];
    unsigned alpha = (argb >> 24) & 0xffu;
    sh_rrect box;
    int reach = spread * SH_SUB;
    int row, i, lo, hi;

    s_glow_live = 0;
    if (w <= 0 || h <= 0 || alpha == 0u || spread <= 0)
        return;
    if (reach > SH_GLOW_MAX)
        reach = SH_GLOW_MAX;

    s_glow_x = x - spread;
    s_glow_y = y - spread;
    s_glow_w = w + spread * 2;
    s_glow_h = h + spread * 2;
    /* Too large for the mask: the card goes unlit. */
    if (s_glow_w > SH_GLOW_MASK_W || s_glow_h > SH_GLOW_MASK_H)
        return;
    s_glow_rgb = argb & 0x00FFFFFFu;
    rrect_set(&box, x, y, w, h, r);

    /* The falloff, as a table: `reach` is a run-time value, and this keeps two divisions by it out of
     * the pixel loop. */
    for (i = 0; i < reach; i++) {
        int fade = reach - i;

        fall[i] = (unsigned char)((alpha * (unsigned)((fade * fade) / reach)) / (unsigned)reach);
    }

    memset(s_glow_mask, 0, (size_t)s_glow_h * SH_GLOW_MASK_W);
    for (i = 0; i < s_glow_h; i++) {
        s_glow_lo[i] = 0;
        s_glow_hi[i] = 0;
    }

    lo = s_glow_x;
    hi = s_glow_x + s_glow_w;
    if (lo < 0) lo = 0;
    if (hi > s_clip_w) hi = s_clip_w;

    for (row = s_glow_y; row < s_glow_y + s_glow_h; row++) {
        unsigned char *m = s_glow_mask + (size_t)(row - s_glow_y) * SH_GLOW_MASK_W;
        int dy = rrect_dy(&box, row);
        int col, first = -1, last = -1;

        if (dy - box.r >= reach)
            continue;

        for (col = lo; col < hi; col++) {
            int d = rrect_dist(&box, col, dy);
            unsigned a;

            if (d >= reach || d < -SH_SUB)
                continue;
            a = fall[d < 0 ? 0 : d];
            if (a == 0u)
                continue;
            m[col - s_glow_x] = (unsigned char)a;
            if (first < 0)
                first = col - s_glow_x;
            last = col - s_glow_x;
        }
        if (first >= 0) {
            s_glow_lo[row - s_glow_y] = (short)first;
            s_glow_hi[row - s_glow_y] = (short)(last + 1);
        }
    }
    s_glow_live = 1;
}

/* One row of the captured glow over whatever is already there, at `scale` of its rasterised alpha. */
static void glow_row(uint32_t *dst, int y, unsigned scale)
{
    const unsigned char *m;
    int my = y - s_glow_y;
    int mx, from, to;

    if (!s_glow_live || my < 0 || my >= s_glow_h)
        return;
    from = s_glow_lo[my];
    to = s_glow_hi[my];
    if (to <= from)
        return;
    m = s_glow_mask + (size_t)my * SH_GLOW_MASK_W;

    for (mx = from; mx < to; mx++) {
        int px = s_glow_x + mx;
        unsigned a = m[mx];

        if (a == 0u || px < 0 || px >= s_scr_w)
            continue;
        blend_one(&dst[px], s_glow_rgb, div255(a * scale));
    }
}

static void rounded(int x, int y, int w, int h, int r, uint32_t argb, int blend)
{
    (void)blend;
    rounded_shape(x, y, w, h, r, 0, argb);
}

static void rounded_edge(int x, int y, int w, int h, int r, int t, uint32_t argb)
{
    rounded_shape(x, y, w, h, r, t < 1 ? 1 : t, argb);
}

/* The button glyphs, from an exact distance to the shape's outline. Returns the width consumed, so a
 * row of hints is laid out by chaining. */
static int glyph(uint32_t button, int x, int y, int size, uint32_t argb)
{
    unsigned alpha = (argb >> 24) & 0xffu;
    uint32_t rgb = argb & 0x00FFFFFFu;
    int half = (size * SH_SUB) / 2;
    int stroke = (size * SH_SUB * 11) / 100;   /* 11% of the box, which reads at ten feet */
    int radius = (size * SH_SUB * 36) / 100;
    int row, col;

    if (size <= 0 || alpha == 0u || s_px == NULL)
        return size;
    if (stroke < SH_SUB)
        stroke = SH_SUB;

    for (row = 0; row < size; row++) {
        int vy = row * SH_SUB + SH_SUB_HALF - half;

        note_ink(y + row, x, x + size);

        for (col = 0; col < size; col++) {
            int vx = col * SH_SUB + SH_SUB_HALF - half;
            int d = 1 << 24;   /* distance to the stroke's centre line, positive outside */
            unsigned c;

            if (button == HALYARD_PAD_CROSS) {
                /* Two bars through the centre at forty-five degrees. The perpendicular distance to
                 * such a line is |vx -+ vy| / sqrt(2), and 181/256 is that divisor. */
                int a = vx - vy, b = vx + vy;
                int da, db, ext;

                if (a < 0) a = -a;
                if (b < 0) b = -b;
                da = (a * 181) / 256;
                db = (b * 181) / 256;
                d = (da < db) ? da : db;
                /* Cut the bars to length. */
                ext = (vx < 0 ? -vx : vx);
                if ((vy < 0 ? -vy : vy) > ext)
                    ext = (vy < 0 ? -vy : vy);
                if (ext - radius > d - stroke / 2)
                    d = ext - radius + stroke / 2;
                d -= stroke / 2;
            } else if (button == HALYARD_PAD_CIRCLE) {
                int dist = isqrt_i(vx * vx + vy * vy) - radius;

                if (dist < 0) dist = -dist;
                d = dist - stroke / 2;
            } else if (button == HALYARD_PAD_TRIANGLE) {
                /* Three half-planes, each giving the signed distance outside one edge. The distance to
                 * the triangle is the largest of the three, and the stroke is the band just inside
                 * that boundary. */
                int apex = -radius;
                int base = (radius * 7) / 10;
                int out_left  = -((vy - apex) * 50 - vx * 87) / 100;
                int out_right = -((vy - apex) * 50 + vx * 87) / 100;
                int out_base  = vy - base;
                int outside = out_base;
                unsigned outer, inner;

                if (out_left > outside) outside = out_left;
                if (out_right > outside) outside = out_right;

                outer = cov_from(outside);
                inner = cov_from(-(outside + stroke));
                c = (outer < inner) ? outer : inner;
                if (c != 0u)
                    blend_at(x + col, y + row, rgb, (alpha * c) / 255u);
                continue;
            } else {
                int ax = (vx < 0 ? -vx : vx) - radius;
                int ay = (vy < 0 ? -vy : vy) - radius;
                int dist = (ax > ay) ? ax : ay;

                if (dist < 0) dist = -dist;
                d = dist - stroke / 2;
            }

            c = cov_from(d);
            if (c != 0u)
                blend_at(x + col, y + row, rgb, (alpha * c) / 255u);
        }
    }
    return size;
}

/* SELECT and START, as words in a rounded pill. Returns the width consumed. */
static int pill(const char *label, int x, int y, int h, uint32_t argb)
{
    int pad = sx(18);
    int w = rc_overlay_text(0, -10000, 1, 0x00000000u, "%s", label) + pad * 2;

    rounded_shape(x, y, w, h, h / 2, sy(3), argb);
    (void)rc_overlay_text(x + pad, rc_overlay_text_y(y, h, 1), 1, argb, "%s", label);
    return w;
}

/* ------------------------------------------------------------------------------------------------ */

/* The status pips, held aside like the glow because one of them moves: the green one breathes and the
 * amber one sits still. */
#define SH_PIPS 4
static struct { int x, y, d, ready; } s_pip[SH_PIPS];
static int s_pip_count;
/* Defined with the sprite, below: 1 while the selected card is being rendered into it. */
static int s_sprite_building;

/* A breath: `lo` to `hi` and back over `period` ms, eased at both ends (smoothstep on a triangle). */
static unsigned breathe(uint64_t ms, unsigned period, unsigned lo, unsigned hi)
{
    unsigned t = (unsigned)(ms % (uint64_t)period);
    unsigned v = (t * 512u) / period;
    unsigned e;

    if (v > 511u) v = 511u;
    v = (v < 256u) ? v : (511u - v);          /* a triangle, 0..255 */
    e = (v * v * (765u - 2u * v)) / 65025u;   /* 3v^2 - 2v^3, eased at both ends */
    if (e > 255u) e = 255u;
    return lo + ((hi - lo) * e) / 255u;
}

static void draw_card(const rc_menu_item *item, int x, int y, int w, int h, int selected)
{
    int r = sy(22);
    int pad = sy(34);
    uint32_t name_colour = item->enabled ? RC_OV_TEXT : RC_OV_LABEL;

    s_cards_drawn++;
    if (selected) {
        /* Captured here and breathed over the card each frame. See glow_capture. */
        s_shape_at = rc_tick();
        glow_capture(x, y, w, h, r, sy(26), 0x40000000u | (s_accent & 0x00FFFFFFu));
        s_sum_glow += us_since(s_shape_at);
    }

    s_shape_at = rc_tick();
    /* The card is translucent, except in the sprite, where it is opaque: the layer holds the same card
     * unselected a lift below, and it would show through. */
    rounded(x, y, w, h, r, s_sprite_building ? 0xFF0E1218u : (selected ? 0xE00E1218u : 0xB00A0D12u), 1);
    rounded_edge(x, y, w, h, r, sy(2), selected ? s_accent : 0x30FFFFFFu);
    s_sum_shape += us_since(s_shape_at);

    if (item->id == SH_ID_PAIR_NEW || !item->enabled) {
        /* The "pair a console" card: a plus and its label. */
        int cx = x + w / 2, cy = y + h / 2 - sy(30);
        int arm = sx(30), t = sy(5);

        rc_overlay_blend_rect(cx - arm, cy - t / 2, arm * 2, t, selected ? RC_OV_TEXT : 0x80E6EAEFu);
        rc_overlay_blend_rect(cx - t / 2, cy - arm, t, arm * 2, selected ? RC_OV_TEXT : 0x80E6EAEFu);
        {
            int tw = rc_overlay_text(0, -10000, 2, 0x00000000u, "%s", item->label);

            (void)rc_overlay_text(x + (w - tw) / 2, y + h / 2 + sy(36), 2, name_colour, "%s",
                                  item->label);
        }
        return;
    }

    /* The family tag, small and in this month's accent. */
    if (item->tag[0] != '\0')
        (void)rc_overlay_text(x + pad, y + pad, 1, s_accent, "%s", item->tag);

    /* The console's own name, large and centred. */
    {
        int tw = rc_overlay_text(0, -10000, 3, 0x00000000u, "%s", item->label);
        int tx = x + (w - tw) / 2;

        if (tw > w - sy(20)) {
            /* Too long to centre at the display size: set it smaller, kept off the card's edge. */
            tw = rc_overlay_text(0, -10000, 2, 0x00000000u, "%s", item->label);
            tx = x + (w - tw) / 2;
            if (tx < x + sy(12))
                tx = x + sy(12);
            (void)rc_overlay_text(tx, y + h / 2 - sy(18), 2, name_colour, "%s", item->label);
        } else {
            (void)rc_overlay_text(tx, y + h / 2 - sy(30), 3, name_colour, "%s", item->label);
        }
    }

    /* A pip only for ready (green) or standby (amber). A console that did not answer gets none. */
    if (item->value[0] != '\0') {
        int px = x + pad, py = y + h - pad - sy(18);
        int d = sy(16);
        int ready = (strcmp(item->value, "ready") == 0);
        int standby = (strcmp(item->value, "standby") == 0);

        if (ready || standby) {
            /* Recorded, not drawn: draw() puts the pips on the screen each frame. Recorded for every
             * card at its resting slot, and never by the sprite, so a cursor move changes nothing
             * here. */
            if (!s_sprite_building && s_pip_count < SH_PIPS) {
                /* In slot coordinates. draw() finds the selected card's pip by its slot. */
                s_pip[s_pip_count].x = px;
                s_pip[s_pip_count].y = py;
                s_pip[s_pip_count].d = d;
                s_pip[s_pip_count].ready = ready;
                s_pip_count++;
            }
            px += d + sx(14);
        }
        (void)rc_overlay_text(px, rc_overlay_text_y(py, d, 1), 1, RC_OV_LABEL, "%s", item->value);
    }
}

/* The footer: a row of button glyphs and pills with their labels. */
static void draw_hints(int forget, int options)
{
    int x = sx(SH_MARGIN);
    int y = sy(SH_HINT_Y);
    int size = sy(28);

    /* The words are centred against the glyphs' square box. */
    int ty = rc_overlay_text_y(y, size, 1);

    x += glyph(s_enter, x, y, size, RC_OV_TEXT) + sx(14);
    x += rc_overlay_text(x, ty, 1, RC_OV_LABEL, "%s",
                         (s_menu.selected >= 0 && s_menu.item[s_menu.selected].id == SH_ID_PAIR_NEW)
                             ? "pair" : "stream") + sx(46);
    if (forget) {
        x += glyph(HALYARD_PAD_TRIANGLE, x, y, size, RC_OV_TEXT) + sx(14);
        x += rc_overlay_text(x, ty, 1, RC_OV_LABEL, "%s", "forget") + sx(46);
    }
    if (options) {
        x += pill("START", x, y, size, RC_OV_TEXT) + sx(14);
        (void)rc_overlay_text(x, ty, 1, RC_OV_LABEL, "%s", "options");
    }
}

/* A vertical list, for everything that is not the home screen: options, settings, a confirmation. The
 * selected row sits on a panel. */
#define SH_LIST_TOP  300
#define SH_LIST_H     82
#define SH_LIST_MAX    6

static int s_first_row;

static void draw_list(void)
{
    int w = s_scr_w - sx(SH_MARGIN) * 2;
    int shown, i;

    if (s_menu.selected >= 0) {
        if (s_menu.selected < s_first_row)
            s_first_row = s_menu.selected;
        else if (s_menu.selected >= s_first_row + SH_LIST_MAX)
            s_first_row = s_menu.selected - SH_LIST_MAX + 1;
    }
    if (s_first_row > s_menu.count - SH_LIST_MAX)
        s_first_row = s_menu.count - SH_LIST_MAX;
    if (s_first_row < 0)
        s_first_row = 0;

    shown = s_menu.count - s_first_row;
    if (shown > SH_LIST_MAX)
        shown = SH_LIST_MAX;

    for (i = 0; i < shown; i++) {
        int index = s_first_row + i;
        const rc_menu_item *item = &s_menu.item[index];
        int selected = (index == s_menu.selected);
        int y = sy(SH_LIST_TOP + i * SH_LIST_H);
        int h = sy(SH_LIST_H - 12);
        int x = sx(SH_MARGIN);
        uint32_t colour = item->enabled ? RC_OV_TEXT : RC_OV_LABEL;

        if (selected) {
            rounded(x, y, w, h, sy(14), 0xC00E1218u, 1);
            rounded_edge(x, y, w, h, sy(14), sy(2), s_accent);
        }
        (void)rc_overlay_text(x + sx(28), rc_overlay_text_y(y, h, 2), 2, colour, "%s", item->label);
        if (item->value[0] != '\0') {
            /* Centred in the same box as the label, at its own size. */
            int vy = rc_overlay_text_y(y, h, 1);

            if (item->adjustable && selected)
                rc_overlay_text_right(x + w - sx(28), vy, 1, s_accent, "< %s >", item->value);
            else
                rc_overlay_text_right(x + w - sx(28), vy, 1,
                                      item->enabled ? RC_OV_LABEL : RC_OV_TRACK, "%s", item->value);
        }
    }

    if (s_menu.count > SH_LIST_MAX) {
        int tx = s_scr_w - sx(SH_MARGIN) + sx(20);
        int ty = sy(SH_LIST_TOP);
        int th = sy(SH_LIST_MAX * SH_LIST_H - 12);

        rc_overlay_blend_rect(tx, ty, sx(4), th, RC_OV_TRACK);
        rc_overlay_blend_rect(tx, ty + th * s_first_row / s_menu.count, sx(4),
                              th * SH_LIST_MAX / s_menu.count, s_accent);
    }
}

/* 1 = the menu is drawn as the home screen's row of cards, 0 = as a list. */
static int s_cards = 1;

static void pump_input(void);
static uint64_t s_ui_at;
static unsigned s_ui_us, s_ui_worst_us, s_frames;
/*
 * Frame timing. The interval between successive draws is measured directly, and one longer than a
 * fifth of a second is discarded: the shell blocks in discovery, the pairing prompts and the on-screen
 * keyboard without drawing. The components are summed, and draw() is timed whole as well; the gap
 * between the parts and the whole is the flip wait.
 */
static uint64_t s_draw_at;           /* rc_tick() at the top of this draw */
static uint64_t s_frame_at;          /* rc_tick() at the start of the previous draw */
static uint64_t s_sum_frame, s_sum_draw, s_sum_wave, s_sum_ui, s_sum_vram, s_sum_wait;
static unsigned s_intervals;         /* frames whose interval counted towards s_sum_frame */
static unsigned s_worst_frame_us;
static unsigned s_vram_us, s_vram_worst_us;
static rc_thermal_record s_thermal;


/* ------------------------------------------------------------------------------------------------
 * The interface is drawn once into a layer and composited, not redrawn over the moving background.
 *
 * Blending onto the surface reads it, and the surface is eight megabytes that are never in cache. So
 * the interface is kept in a layer until something about it changes, and each frame is one pass down
 * the screen: the background's row, then the layer's ink for that row composited onto it.
 *
 * The layer holds premultiplied colour, so compositing is out = layer.rgb + under * (255 - a).
 * rc_overlay draws into it with the same arithmetic it uses on the surface.
 *
 * Each row's leftmost and rightmost ink is recorded when the layer is built. Compositing walks that
 * span and skips rows with no ink.
 */

/* The largest surface rc_overlay hands out (RC_OV_MAX_W/H). The layer's row tables are sized for it. */
#define SH_MAX_W 1920
#define SH_MAX_H 1088

static uint32_t *s_layer;              /* premultiplied ARGB - the interface, with no background */
/* The ink span of each row: one span a row. */
static short s_lrow_lo[SH_MAX_H], s_lrow_hi[SH_MAX_H];
static int s_layer_fresh;
static int s_layer_checks;
static int s_layer_w, s_layer_h;

/* What the layer was built for. Any of these changing makes it stale. */
static unsigned s_layer_revision;
static int s_layer_selected = -1;
/* Counts changes to the menu's content, not to which row is chosen. rc_menu's revision counts both,
 * and on the card row only a content change rebuilds the layer. */
static unsigned s_content_rev;
static int s_layer_hint = -1;
static int s_layer_cards = -1;
static int s_layer_valid;

static uint64_t s_sum_layer;
static unsigned s_layer_builds;
/* The background's rows and the composite, timed apart, in raw ticks. */
static uint64_t s_ticks_rows, s_ticks_comp;
/* Set while the cursor is still settling, for the log. */
static int s_moving;
static unsigned s_moving_frames;

static int layer_ensure(void)
{
    if (s_layer != NULL && s_layer_w == s_scr_w && s_layer_h == s_scr_h)
        return 1;
    if (s_scr_w <= 0 || s_scr_h <= 0 || s_scr_w > SH_MAX_W || s_scr_h > SH_MAX_H)
        return 0;
    free(s_layer);
    s_layer = (uint32_t *)memalign(128, (size_t)s_scr_w * (size_t)s_scr_h * 4u);
    if (s_layer == NULL) {
        /* Logged, not fatal: without the layer draw() paints the interface straight onto the surface
         * every frame, at a lower frame rate. */
        rc_log("shell: no memory for the interface layer - drawing straight to the screen\n");
        s_layer_w = s_layer_h = 0;
        return 0;
    }
    s_layer_w = s_scr_w;
    s_layer_h = s_scr_h;
    s_layer_valid = 0;
    s_layer_fresh = 1;
    return 1;
}

/* Records where ink lands in the layer as it is drawn, so the finished layer is never read back.
 * rc_overlay reports through its ink hook and the shapes through note_ink. The bounds are conservative:
 * the extent a row could touch. */
static int s_layer_building;

static void layer_note_ink(int y, int x0, int x1)
{
    if (!s_layer_building || y < 0 || y >= s_layer_h)
        return;
    if (x0 < 0) x0 = 0;
    if (x1 > s_layer_w) x1 = s_layer_w;
    if (x1 <= x0)
        return;
    if (s_lrow_hi[y] <= s_lrow_lo[y]) {
        s_lrow_lo[y] = (short)x0;
        s_lrow_hi[y] = (short)x1;
        return;
    }
    if (x0 < s_lrow_lo[y]) s_lrow_lo[y] = (short)x0;
    if (x1 > s_lrow_hi[y]) s_lrow_hi[y] = (short)x1;
}

/* ------------------------------------------------------------------------------------------------
 * The selected card, as a sprite.
 *
 * The selected card is not in the cached layer, so a cursor move rebuilds only the sprite. The card
 * rises into place in its own slot with an overshoot, and the glow slides from the old card to the new
 * one.
 *
 * A press is acted on the frame it arrives: the selection is already the new one. Only where things are
 * drawn eases, and nothing waits for an animation before accepting the next press.
 */
#define SH_SPRITE_MAX_W 520
#define SH_SPRITE_MAX_H 620
#define SH_SLIDE_MS     200u    /* across, ease-out-cubic  */
#define SH_LIFT_MS      260u    /* up, with an overshoot   */

static uint32_t *s_sprite;
static short s_sprow_lo[SH_SPRITE_MAX_H], s_sprow_hi[SH_SPRITE_MAX_H];
static int s_sprite_w, s_sprite_h, s_sprite_live, s_sprite_pad;
static int s_sprite_checks;
static int s_draw_x, s_draw_y, s_sprite_placed;
static int s_sel_x, s_sel_y;            /* where the sprite belongs at rest */
static int s_lift;                      /* how far above its slot that is */
static int s_card_w, s_card_h;          /* the card inside the sprite, without its glow margin */

/* The rectangle where the layer is not composited: the selected card's slot. The layer holds that card
 * unselected, a lift below the sprite, and the strip the sprite does not cover must show the
 * background. It is the card's own width, so it never reaches a neighbour. */
static int s_sup_lo, s_sup_hi, s_sup_top, s_sup_bot;
static int s_from_x, s_from_y;          /* where it was when the cursor last moved */
static uint64_t s_move_at;              /* when that was; 0 means it has never moved */
static int s_glow_base_x, s_glow_base_y;

/* The sprite's ink bounds, filled the same way as the layer's. */
static void sprite_note_ink(int y, int x0, int x1)
{
    if (!s_sprite_building || y < 0 || y >= s_sprite_h)
        return;
    if (x0 < 0) x0 = 0;
    if (x1 > s_sprite_w) x1 = s_sprite_w;
    if (x1 <= x0)
        return;
    if (s_sprow_hi[y] <= s_sprow_lo[y]) {
        s_sprow_lo[y] = (short)x0;
        s_sprow_hi[y] = (short)x1;
        return;
    }
    if (x0 < s_sprow_lo[y]) s_sprow_lo[y] = (short)x0;
    if (x1 > s_sprow_hi[y]) s_sprow_hi[y] = (short)x1;
}

static void note_ink(int y, int x0, int x1)
{
    if (s_sprite_building)
        sprite_note_ink(y, x0, x1);
    else
        layer_note_ink(y, x0, x1);
}

/* Renders the selected card into the sprite. The sprite is the card plus `pad` on every side for its
 * glow, with the card drawn inset by that much. */
static void sprite_capture(const rc_menu_item *item, int cw, int chl, int pad)
{
    uint32_t *keep_px = s_px;
    int keep_pitch = s_pitch, y;
    int w = cw + pad * 2, h = chl + pad * 2;

    s_sprite_live = 0;
    s_sprite_pad = pad;
    if (w <= 0 || h <= 0 || w > SH_SPRITE_MAX_W || h > SH_SPRITE_MAX_H)
        return;
    if (s_sprite == NULL) {
        s_sprite = (uint32_t *)memalign(128, (size_t)SH_SPRITE_MAX_W * SH_SPRITE_MAX_H * 4u);
        if (s_sprite == NULL) {
            rc_log("shell: no memory for the selected card - it will not move\n");
            return;
        }
    }
    s_sprite_w = w;
    s_sprite_h = h;
    memset(s_sprite, 0, (size_t)w * (size_t)h * 4u);
    for (y = 0; y < h; y++) {
        s_sprow_lo[y] = 0;
        s_sprow_hi[y] = 0;
    }

    /* Drawn at the origin of its own buffer; where it lands on screen is decided per frame. */
    s_px = s_sprite;
    s_pitch = s_sprite_w;
    s_clip_w = s_sprite_w;      /* the buffer's bounds, not the screen's */
    s_clip_h = s_sprite_h;
    s_sprite_building = 1;
    rc_overlay_target(s_sprite, s_sprite_w);
    rc_overlay_set_ink_hook(sprite_note_ink);

    draw_card(item, pad, pad, cw, chl, 1);
    /* Captured in the sprite's own coordinates; the frame adds where the sprite is. */
    s_glow_base_x = s_glow_x;
    s_glow_base_y = s_glow_y;

    rc_overlay_set_ink_hook(s_layer_building ? layer_note_ink : NULL);
    rc_overlay_target(s_layer_building ? s_layer : NULL, s_layer_w);
    s_sprite_building = 0;
    s_px = keep_px;
    s_pitch = keep_pitch;
    s_clip_w = s_scr_w;
    s_clip_h = s_scr_h;
    s_sprite_live = 1;

    /* The same invariant layer_verify checks, on the buffer it cannot see. First two captures only. */
    if (s_sprite_checks < 2) {
        int x, bad = 0;

        s_sprite_checks++;
        for (y = 0; y < s_sprite_h && !bad; y++) {
            const uint32_t *row = s_sprite + (size_t)y * (size_t)s_sprite_w;

            for (x = 0; x < s_sprite_w; x++) {
                if ((row[x] >> 24) == 0u)
                    continue;
                if (x >= s_sprow_lo[y] && x < s_sprow_hi[y])
                    continue;
                rc_log("shell: SPRITE INK OUTSIDE ITS BOUNDS at row %d column %d, recorded %d..%d\n",
                       y, x, (int)s_sprow_lo[y], (int)s_sprow_hi[y]);
                bad = 1;
                break;
            }
        }
        if (!bad)
            rc_log("shell: the selected card's ink is inside the bounds it reported\n");
    }
}

/* out = sprite (premultiplied) + under * (1 - a), for one row, offset to wherever it is this frame. */
static void sprite_row(uint32_t *line, int y, int ox, int oy)
{
    const uint32_t *src;
    int sy2 = y - oy, x;

    if (!s_sprite_live || sy2 < 0 || sy2 >= s_sprite_h)
        return;
    src = s_sprite + (size_t)sy2 * (size_t)s_sprite_w;

    for (x = s_sprow_lo[sy2]; x < s_sprow_hi[sy2]; x++) {
        int px = ox + x;
        uint32_t L = src[x];
        unsigned a = L >> 24;
        uint32_t u;
        unsigned inv;

        if (a == 0u || px < 0 || px >= s_scr_w)
            continue;
        if (a >= 255u) {
            line[px] = 0xff000000u | (L & 0x00FFFFFFu);
            continue;
        }
        u = line[px];
        inv = 255u - a;
        line[px] = 0xff000000u
                 | ((((L >> 16) & 0xffu) + div255(((u >> 16) & 0xffu) * inv)) << 16)
                 | ((((L >> 8) & 0xffu) + div255(((u >> 8) & 0xffu) * inv)) << 8)
                 |  (((L & 0xffu) + div255((u & 0xffu) * inv)));
    }
}

/* t in 0..255 -> eased 0..255. Out-cubic settles; out-back goes past and comes home. */
static int ease_out_cubic(int t)
{
    int u = 255 - t;

    return 255 - (u * u / 255) * u / 255;
}

static int ease_out_back(int t)
{
    int u = 255 - t;
    int c = (u * u / 255);

    /* 1 - u^2 * (1.9*u - 0.9) */
    return 255 - (c * ((485 * u) / 255 - 230)) / 255;
}

/* The eased position between the last move's start and the resting place, and whether it is still
 * moving. draw() uses it for the glow. */
static int sprite_where(uint64_t now, int *ox, int *oy)
{
    unsigned dt;
    int tx, ty, moving = 0;

    *ox = s_sel_x;
    *oy = s_sel_y;
    if (s_move_at == 0u || now < s_move_at)
        return 0;

    dt = (unsigned)(now - s_move_at);
    tx = (dt >= SH_SLIDE_MS) ? 255 : (int)((dt * 255u) / SH_SLIDE_MS);
    ty = (dt >= SH_LIFT_MS) ? 255 : (int)((dt * 255u) / SH_LIFT_MS);
    if (tx < 255 || ty < 255)
        moving = 1;

    *ox = s_from_x + ((s_sel_x - s_from_x) * ease_out_cubic(tx)) / 255;
    *oy = s_from_y + ((s_sel_y - s_from_y) * ease_out_back(ty)) / 255;
    return moving;
}

static int cards_geometry(int n, int *cw, int *ch, int *gap, int *x0);
static int sprite_rebuild_from_menu(void);

/* Everything in the interface that does not change per frame, painted into whatever s_px and
 * rc_overlay's target point at. Used for the layer and for the no-layer fallback. */
static void paint_ui(void)
{
    int i;

    s_pip_count = 0;
    s_glow_live = 0;
    /* The sprite is only built by the card row. Clear it, or a list screen would go on compositing the
     * home screen's last card. */
    s_sprite_live = 0;

    (void)rc_overlay_text_cost(NULL, NULL, 1);
    s_shape_at = rc_tick();

    /* The wordmark, and a short rule under it in this month's colour. */
    (void)rc_overlay_text(sx(SH_MARGIN), sy(SH_WORD_Y), 3, RC_OV_TEXT, "%s", "Ripcord");
    rc_overlay_blend_rect(sx(SH_MARGIN), sy(SH_RULE_Y), sx(112), sy(3), s_accent);
    /* The version, formatted as the XMB shows it. The raw build id is in the log. */
    rc_overlay_text_right(s_scr_w - sx(SH_MARGIN), sy(SH_WORD_Y + 22), 1, RC_OV_LABEL, "%s",
                          RC_PS3_VERSION);

    if (s_menu.subtitle[0] != '\0')
        (void)rc_overlay_text(sx(SH_MARGIN), sy(SH_RULE_Y + 22), 1, RC_OV_LABEL, "%s",
                              s_menu.subtitle);

    s_sum_header += us_since(s_shape_at);
    s_shape_at = rc_tick();

    if (!s_cards)
        draw_list();
    else
    /* The cards, centred as a row. cards_geometry narrows the row when it would not fit. */
    {
        int n = s_menu.count;
        int cw, ch, gap, x0;

        if (cards_geometry(n, &cw, &ch, &gap, &x0)) {

            /* Every card unselected, into the layer; the selected one into a sprite of its own, which
             * is blitted over its slot each frame. */
            for (i = 0; i < n; i++) {
                int x = x0 + i * (cw + gap);
                int y = sy(SH_CARD_MID) - ch / 2;

                draw_card(&s_menu.item[i], x, y, cw, ch, 0);
            }
            (void)sprite_rebuild_from_menu();
        }
    }

    s_sum_cards += us_since(s_shape_at);
    {
        unsigned tus = 0u;

        (void)rc_overlay_text_cost(&tus, NULL, 0);
        s_sum_text += tus;
    }
    pump_input();


}

/*
 * Every pixel drawn must be inside the bounds its drawer reported: the composite walks the recorded
 * bounds and nothing else, so ink outside them is clipped off. The host tests cannot catch this.
 * Checked on the first two rebuilds only, since the scan reads the whole layer.
 */
static void layer_verify(void)
{
    int y, x, bad = 0;

    for (y = 0; y < s_layer_h && bad < 4; y++) {
        const uint32_t *row = s_layer + (size_t)y * (size_t)s_layer_w;

        for (x = 0; x < s_layer_w; x++) {
            if ((row[x] >> 24) == 0u)
                continue;
            if (x >= s_lrow_lo[y] && x < s_lrow_hi[y])
                continue;
            rc_log("shell: INK OUTSIDE ITS BOUNDS at row %d column %d, recorded %d..%d - something\n"
                   "       drew without saying where, and the composite will clip it off\n",
                   y, x, (int)s_lrow_lo[y], (int)s_lrow_hi[y]);
            bad++;
            break;
        }
    }
    if (bad == 0)
        rc_log("shell: the layer's ink is inside the bounds it reported\n");
}

/* The card row's measurements, shared by the layer and the sprite so they agree. Returns 0 for no
 * cards. */
static int cards_geometry(int n, int *cw, int *ch, int *gap, int *x0)
{
    int w = sx(SH_CARD_W), h = sy(SH_CARD_H), g = sx(SH_CARD_GAP);

    if (n <= 0)
        return 0;
    while (n * w + (n - 1) * g > s_scr_w - sx(SH_MARGIN)) {
        w = w * 9 / 10;
        g = g * 9 / 10;
        h = h * 9 / 10;
        if (w < sx(120))
            break;
    }
    *cw = w;
    *ch = h;
    *gap = g;
    *x0 = (s_scr_w - (n * w + (n - 1) * g)) / 2;
    return 1;
}

/* Where the selected card rests, and its sprite. Returns 0 when there is no card to be selected. */
static int sprite_rebuild_from_menu(void)
{
    int n = s_menu.count, cw, ch, gap, x0, lift;

    if (!s_cards || s_menu.selected < 0 || s_menu.selected >= n)
        return 0;
    if (!cards_geometry(n, &cw, &ch, &gap, &x0))
        return 0;

    /* The same size as its neighbours, sitting a lift higher: a pure translation, so the layer's copy
     * and the sprite's are laid out identically. */
    lift = sy(SH_SELECT_LIFT);
    s_lift = lift;
    s_card_w = cw;
    s_card_h = ch;
    s_sel_x = x0 + s_menu.selected * (cw + gap);
    s_sel_y = sy(SH_CARD_MID) - ch / 2 - lift;
    sprite_capture(&s_menu.item[s_menu.selected], cw, ch, sy(26));
    return 1;
}

/* ------------------------------------------------------------------------------------------------
 * The trophy card: a panel that slides in from the top right, holds, and slides out. It announces what
 * otherwise goes only to the log: how many consoles replied, that a pairing took, that a console has
 * woken. Drawn live each frame. A queue three deep, so a second message does not cut the first off.
 */
#define SH_TOAST_MAX      3
#define SH_TOAST_IN_MS   320u
#define SH_TOAST_HOLD_MS 2600u
#define SH_TOAST_OUT_MS  280u

static struct {
    char text[56];
    uint32_t accent;
} s_toast[SH_TOAST_MAX];
static int s_toast_count;
static uint64_t s_toast_at;

static void toast(uint32_t accent, const char *fmt, ...)
{
    va_list ap;

    if (s_toast_count >= SH_TOAST_MAX)
        return;
    va_start(ap, fmt);
    (void)vsnprintf(s_toast[s_toast_count].text, sizeof(s_toast[0].text), fmt, ap);
    va_end(ap);
    s_toast[s_toast_count].accent = accent;
    if (s_toast_count == 0)
        s_toast_at = rc_time_ms();
    s_toast_count++;
}

static void draw_toast(uint64_t now)
{
    int w = sx(520), h = sy(92), margin = sx(SH_MARGIN);
    int rest_x = s_scr_w - margin - w;
    int y = sy(58);
    unsigned dt;
    int x, i;

    if (s_toast_count <= 0)
        return;
    dt = (now >= s_toast_at) ? (unsigned)(now - s_toast_at) : 0u;

    if (dt < SH_TOAST_IN_MS) {
        /* In from off the right edge, easing to a stop. */
        int t = (int)((dt * 255u) / SH_TOAST_IN_MS);

        x = s_scr_w - ((s_scr_w - rest_x) * ease_out_cubic(t)) / 255;
    } else if (dt < SH_TOAST_IN_MS + SH_TOAST_HOLD_MS) {
        x = rest_x;
    } else if (dt < SH_TOAST_IN_MS + SH_TOAST_HOLD_MS + SH_TOAST_OUT_MS) {
        int t = (int)(((dt - SH_TOAST_IN_MS - SH_TOAST_HOLD_MS) * 255u) / SH_TOAST_OUT_MS);

        x = rest_x + ((s_scr_w - rest_x) * t) / 255;
    } else {
        /* Done. Shuffle the queue down and start the next one now. */
        for (i = 1; i < s_toast_count; i++)
            s_toast[i - 1] = s_toast[i];
        s_toast_count--;
        s_toast_at = now;
        return;
    }

    rounded(x, y, w, h, sy(14), 0xEE0E1218u, 1);
    rounded_edge(x, y, w, h, sy(14), sy(2), 0x40FFFFFFu);
    /* A stripe in the message's own colour. */
    rounded(x + sx(16), y + sy(16), sx(6), h - sy(32), sy(3), s_toast[0].accent, 1);
    (void)rc_overlay_text(x + sx(38), rc_overlay_text_y(y, h, 2), 2, RC_OV_TEXT, "%s",
                          s_toast[0].text);
}

/* The description line and the hint row, drawn straight onto the screen every frame. Both read the
 * selection, so keeping them out of the layer lets a cursor move on the card row rebuild only the
 * sprite. */
static void paint_live(int can_forget)
{
    /* One description line, in a fixed place, changing with the focus. */
    const rc_menu_item *item = rc_menu_selected(&s_menu);

    if (item != NULL && item->note[0] != '\0')
        (void)rc_overlay_text(sx(SH_MARGIN), sy(SH_DESC_Y), 2, RC_OV_TEXT, "%s", item->note);
    draw_hints(can_forget, 1);
}

/* A cursor move on the card row rebuilds the sprite and nothing else. */
static void rebuild_sprite(void)
{
    int was_x = s_sel_x, was_y = s_sel_y;

    if (!sprite_rebuild_from_menu())
        return;
    if (s_sprite_placed && (s_sel_x != was_x || s_sel_y != was_y)) {
        s_from_x = s_draw_x;
        s_from_y = s_draw_y;
        s_move_at = rc_time_ms();
    }
    s_layer_selected = s_menu.selected;
}

static void build_layer(int can_forget)
{
    uint64_t at = rc_tick();
    int y;

    if (!layer_ensure())
        return;

    /* Cleared in full. Clearing only the previously recorded ink is unsafe: any write outside its
     * recorded bounds survives into the next screen. */
    memset(s_layer, 0, (size_t)s_layer_w * (size_t)s_layer_h * 4u);
    s_layer_fresh = 0;
    for (y = 0; y < s_layer_h; y++) {
        s_lrow_lo[y] = 0;
        s_lrow_hi[y] = 0;
    }

    s_px = s_layer;
    s_pitch = s_layer_w;
    s_layer_building = 1;
    rc_overlay_target(s_layer, s_layer_w);
    rc_overlay_set_ink_hook(layer_note_ink);

    {
        int was_x = s_sel_x, was_y = s_sel_y;

        paint_ui();

        /* The cursor moved: start from where the sprite visibly is, so a second press during the slide
         * continues the movement. */
        if (s_sprite_placed && (s_sel_x != was_x || s_sel_y != was_y)) {
            s_from_x = s_draw_x;
            s_from_y = s_draw_y;
            s_move_at = rc_time_ms();
        } else if (!s_sprite_placed) {
            s_draw_x = s_sel_x;
            s_draw_y = s_sel_y;
            s_sprite_placed = 1;
        }
    }

    rc_overlay_set_ink_hook(NULL);
    rc_overlay_target(NULL, 0);
    s_layer_building = 0;

    if (s_layer_checks < 2) {
        s_layer_checks++;
        layer_verify();
    }

    s_layer_revision = s_cards ? s_content_rev : s_menu.revision;
    s_layer_selected = s_menu.selected;
    s_layer_hint = can_forget;
    s_layer_cards = s_cards;
    s_layer_valid = 1;
    s_sum_layer += us_since(at);
    s_layer_builds++;
}

/* out = layer + under * (1 - layer alpha), the layer being premultiplied. */
static void composite_span(uint32_t *line, const uint32_t *src, int x, int end)
{
    for (; x < end; x++) {
        uint32_t L = src[x];
        unsigned a = L >> 24;
        uint32_t u;
        unsigned inv;

        if (a == 0u)
            continue;
        if (a >= 255u) {
            line[x] = 0xff000000u | (L & 0x00FFFFFFu);
            continue;
        }
        u = line[x];
        inv = 255u - a;
        line[x] = 0xff000000u
                | ((((L >> 16) & 0xffu) + div255(((u >> 16) & 0xffu) * inv)) << 16)
                | ((((L >> 8) & 0xffu) + div255(((u >> 8) & 0xffu) * inv)) << 8)
                |  (((L & 0xffu) + div255((u & 0xffu) * inv)));
    }
}

static void composite_row(uint32_t *line, int y)
{
    const uint32_t *src = s_layer + (size_t)y * (size_t)s_layer_w;
    int lo = s_lrow_lo[y], hi = s_lrow_hi[y];

    if (y < s_sup_top || y >= s_sup_bot || s_sup_hi <= s_sup_lo) {
        composite_span(line, src, lo, hi);
        return;
    }
    /* The selected card's slot: everything but. */
    composite_span(line, src, lo, (hi < s_sup_lo) ? hi : s_sup_lo);
    composite_span(line, src, (lo > s_sup_hi) ? lo : s_sup_hi, hi);
}

static void draw(int can_forget)
{
    rc_video_info info;
    uint32_t *pixels;
    int pitch = 0;
    uint64_t now = rc_time_ms();
    unsigned glow_scale;
    int y;

    if (!rc_video_info_get(&info))
        return;
    s_scr_w = rc_overlay_surface_width();
    s_scr_h = rc_overlay_surface_height();
    s_clip_w = s_scr_w;
    s_clip_h = s_scr_h;

    /* Wait for the last flip before queuing another. Bounded, because a stopped RSX leaves every flip
     * pending and an unbounded wait would hang the menu. */
    s_draw_at = rc_tick();
    {
        uint64_t give_up = now + 100u;
        uint64_t wait_at = rc_tick();

        /* Pumped before the test as well as inside the loop: when the flip is already ready the loop
         * never runs. */
        pump_input();
        while (!rc_video_present_ready() && rc_time_ms() < give_up) {
            pump_input();
            usleep(1000);
        }
        s_sum_wait += us_since(wait_at);
    }

    /* No clear: the pass below writes every pixel of the surface. */
    if (!rc_overlay_begin_surface(0))
        return;
    pixels = rc_overlay_pixels(&pitch);
    if (pixels == NULL)
        return;

    /* Rebuilt only when the interface changed. The card row's layer does not depend on the selection,
     * so its key is s_content_rev and a cursor move rebuilds only the sprite. A list's selected row
     * carries a panel, so its key is the menu's revision, which also counts the selection moving. */
    if (!s_layer_valid || can_forget != s_layer_hint || s_cards != s_layer_cards ||
        s_layer_w != s_scr_w || s_layer_h != s_scr_h ||
        (s_cards ? s_content_rev : s_menu.revision) != s_layer_revision)
        build_layer(can_forget);
    else if (s_cards && s_menu.selected != s_layer_selected)
        rebuild_sprite();

    /* The glow's breath, read once so every row of the frame agrees. */
    glow_scale = breathe(now, 4200u, 172u, 255u);

    /* Where the selected card and its glow are drawn this frame. The card arrives at its own slot at
     * once and the glow travels from the old card to the new one. */
    {
        unsigned dt = (s_move_at != 0u && now >= s_move_at) ? (unsigned)(now - s_move_at)
                                                            : SH_LIFT_MS;
        int t = (dt >= SH_LIFT_MS) ? 255 : (int)((dt * 255u) / SH_LIFT_MS);
        int gx, gy;

        /* The card rises into place in its own slot, with an overshoot. */
        s_draw_x = s_sel_x;
        s_draw_y = s_sel_y + s_lift - (s_lift * ease_out_back(t)) / 255;

        /* The glow slides between cards. */
        s_moving = sprite_where(now, &gx, &gy);
        s_glow_x = gx - s_sprite_pad + s_glow_base_x;
        s_glow_y = s_draw_y - s_sprite_pad + s_glow_base_y;
        if (t < 255)
            s_moving = 1;

        /* Down to where the layer's copy of this card ends, which is a lift below the sprite's. */
        if (s_sprite_live) {
            s_sup_lo = s_draw_x;
            s_sup_hi = s_draw_x + s_card_w;
            s_sup_top = s_draw_y;
            s_sup_bot = s_draw_y + s_card_h + s_lift;
        } else {
            s_sup_lo = s_sup_hi = 0;
        }
    }

    s_ui_at = rc_tick();
    rc_wave_begin(s_scr_w, s_scr_h, now);

    /* Again here: a press and release while this thread is busy leaves no trace otherwise. See
     * s_pending. */
    pump_input();

    if (s_layer != NULL && s_layer_valid) {
        /*
         * Each row goes straight into the surface: the background's row, then the composite over it
         * while the row is still in cache. Do not composite in a line buffer and copy out.
         *
         * The timers accumulate raw ticks and are converted once, when the shell closes.
         *
         * The background is expanded on the PPE, not on rc_spu_yuv's SPE scaler: missing that scaler's
         * deadline five times in a row disables it for the rest of the process, which would leave the
         * decoder without one.
         */
        for (y = 0; y < s_scr_h; y++) {
            uint32_t *row = pixels + (size_t)y * (size_t)pitch;
            uint64_t at = rc_tick(), mid;

            rc_wave_row(row, s_scr_w, y);
            mid = rc_tick();
            s_ticks_rows += mid - at;
            /* The glow goes over the background and under the card. */
            glow_row(row, y, glow_scale);
            if (s_lrow_hi[y] > s_lrow_lo[y])
                composite_row(row, y);
            /* The sprite last: it is the card in front. */
            sprite_row(row, y, s_draw_x - s_sprite_pad, s_draw_y - s_sprite_pad);
            s_ticks_comp += rc_tick() - mid;
        }
    } else {
        /* No layer: the background goes straight into the surface and the interface is blended over
         * it. Slower, and correct. */
        s_px = pixels;
        s_pitch = pitch;
        for (y = 0; y < s_scr_h; y++)
            rc_wave_row(pixels + (size_t)y * (size_t)pitch, s_scr_w, y);
        paint_ui();
        for (y = 0; y < s_scr_h; y++) {
            glow_row(pixels + (size_t)y * (size_t)pitch, y, glow_scale);
            sprite_row(pixels + (size_t)y * (size_t)pitch, y,
                       s_draw_x - s_sprite_pad, s_draw_y - s_sprite_pad);
        }
    }
    /* The description line and the hint row: see paint_live. */
    s_px = pixels;
    s_pitch = pitch;
    paint_live(can_forget);

    /* The pips, last: they sit on top of the card. */
    if (s_pip_count > 0) {
        s_px = pixels;
        s_pitch = pitch;
        /* Pips are recorded at each card's resting slot. The one inside the selected card's slot is
         * offset by however far the sprite is from that slot. */
        int slot_x = s_sel_x, slot_y = s_sel_y + s_lift;
        int ride_x = s_draw_x - slot_x, ride_y = s_draw_y - slot_y;

        for (y = 0; y < s_pip_count; y++) {
            const int d = s_pip[y].d;
            int ox = 0, oy = 0;

            if (s_sprite_live && s_pip[y].x >= slot_x && s_pip[y].x < slot_x + s_card_w &&
                s_pip[y].y >= slot_y && s_pip[y].y < slot_y + s_card_h) {
                ox = ride_x;
                oy = ride_y;
            }
            unsigned a = s_pip[y].ready ? breathe(now, 4600u, 188u, 255u) : 255u;
            uint32_t c = (s_pip[y].ready ? RC_OV_GOOD : RC_OV_WARN) & 0x00FFFFFFu;

            rounded_shape(s_pip[y].x + ox, s_pip[y].y + oy, d, d, d / 2, 0, (a << 24) | c);
        }
    }
    /* Over everything. */
    draw_toast(now);
    pump_input();

    s_ui_us = (unsigned)(((rc_tick() - s_ui_at) * 1000000u) / rc_tick_hz());
    if (s_ui_us > s_ui_worst_us)
        s_ui_worst_us = s_ui_us;
    s_frames++;

    {
        uint64_t at = rc_tick();

        rc_overlay_end_now(0, 0, s_scr_w, s_scr_h);
        /* The copy to video memory, timed apart from the drawing. */
        s_vram_us = us_since(at);
        if (s_vram_us > s_vram_worst_us)
            s_vram_worst_us = s_vram_us;
        s_sum_vram += s_vram_us;
    }
    rc_video_flip();

    s_sum_wave += rc_wave_last_us();
    s_sum_ui += s_ui_us;
    s_sum_draw += us_since(s_draw_at);

    /* The interval from the top of one draw to the top of the next, dropped when the shell was doing
     * something that does not draw. */
    if (s_frame_at != 0u) {
        unsigned gap = (unsigned)(((s_draw_at - s_frame_at) * 1000000u) / rc_tick_hz());

        if (gap < 200000u) {
            s_sum_frame += gap;
            s_intervals++;
            if (gap > s_worst_frame_us)
                s_worst_frame_us = gap;
        }
    }
    s_frame_at = s_draw_at;
    if (s_moving)
        s_moving_frames++;
}

/* ------------------------------------------------------------------------------------------------
 * Input
 */

/* Edges seen between draws. rc_pad_read reports the pad's state now, so pump_input polls during the
 * frame and ORs every edge into this mask, which the next pass consumes. */
static uint32_t s_pending;

static uint32_t poll_edges(void);

static void pump_input(void)
{
    s_pending |= poll_edges();
}

static uint32_t take_edges(void)
{
    uint32_t edges = s_pending | poll_edges();

    s_pending = 0u;
    return edges;
}

/* Buttons that went down since the last poll, with auto-repeat on the d-pad only: a held confirm must
 * never fire twice. */
static uint32_t poll_edges(void)
{
    const uint32_t directions = HALYARD_PAD_DPAD_UP | HALYARD_PAD_DPAD_DOWN |
                                HALYARD_PAD_DPAD_LEFT | HALYARD_PAD_DPAD_RIGHT;
    halyard_input_state pad;
    uint32_t now, edges, held;
    uint64_t t = rc_time_ms();

    /* A failed read is not a pad with nothing held: keep the last known state, or the next read looks
     * like fresh presses. */
    if (!rc_pad_read(&pad))
        return 0u;
    now = pad.buttons;

    edges = now & ~s_prev_buttons;
    held = now & directions;

    if ((edges & directions) != 0u) {
        s_repeat_at = t + SH_REPEAT_DELAY_MS;
    } else if (held == 0u) {
        s_repeat_at = 0u;
    } else if (s_repeat_at != 0u && t >= s_repeat_at) {
        edges |= held;
        s_repeat_at = t + SH_REPEAT_RATE_MS;
    }

    s_prev_buttons = now;
    return edges;
}

/* Drops whatever is held, so returning from a sub-screen does not act on the press that left it. */
static void forget_held(void)
{
    halyard_input_state pad;

    s_prev_buttons = rc_pad_read(&pad) ? pad.buttons : 0u;
    s_repeat_at = 0u;
    s_pending = 0u;
}

/* ------------------------------------------------------------------------------------------------
 * The home screen
 */

/* Takes what discovery reports about a paired console and saves it: its name, its id, and its address
 * when a console matched by id answers from somewhere new. */
static void adopt_names(void)
{
    int changed = 0;
    int i;

    for (i = 0; i < s_found_count && i < RC_DISCOVER_MAX; i++) {
        const char *found = s_found.console[i].host_name;
        const char *id = s_found.console[i].host_id;
        const char *addr = s_found.console[i].address;
        int at = halyard_pairing_set_find(&s_set, addr);

        /* Matched by address first, then by id, which still matches when the address has changed. */
        if (at < 0)
            at = halyard_pairing_set_find_id(&s_set, id);
        if (at < 0)
            continue;

        if (id[0] != '\0' && strcmp(s_set.console[at].console_id, id) != 0) {
            snprintf(s_set.console[at].console_id, sizeof(s_set.console[at].console_id), "%s", id);
            rc_log("shell: learned a paired console's own id from the network\n");
            changed = 1;
        }
        if (addr[0] != '\0' && strcmp(s_set.console[at].host, addr) != 0) {
            snprintf(s_set.console[at].host, sizeof(s_set.console[at].host), "%s", addr);
            rc_log("shell: a paired console moved - its record now points at where it answered\n");
            changed = 1;
        }
        if (found[0] != '\0' && strcmp(s_set.console[at].name, found) != 0) {
            snprintf(s_set.console[at].name, sizeof(s_set.console[at].name), "%s", found);
            rc_log("shell: learned a paired console's name from the network\n");
            changed = 1;
        }
    }
    if (changed) {
        s_dirty = 1;
        save_record();
    }
}

/* ------------------------------------------------------------------------------------------------
 * The quiet refresh
 *
 * Re-asks the network on an interval so the cards do not go stale, without blocking: it drives
 * rc_discover's open/pump/close form a frame at a time. The menu is rebuilt only when something a card
 * shows has changed, because a rebuild discards the cached layer.
 */
static void build_home(void);   /* defined below; the refresh rebuilds the cards through it */

/* The scan ends early once at least as many consoles have answered as last time and something
 * differs. When fewer have answered, the window is waited out, so a slower console is not dropped. */
#define SH_REFRESH_MS         5000u   /* how often to ask again */
#define SH_REFRESH_WINDOW_MS   900u   /* how long to listen before giving up on the rest */

static rc_discover_result s_scan;
static int s_scan_sock = -1;
static int s_scan_found;
static uint64_t s_scan_until, s_scan_next;

/* Whether anything on a card would be drawn differently. Compares names and wake state by address, not
 * by position. */
static int scan_differs(void)
{
    int i, j;

    if (s_scan_found != s_found_count)
        return 1;
    for (i = 0; i < s_scan_found && i < RC_DISCOVER_MAX; i++) {
        for (j = 0; j < s_found_count && j < RC_DISCOVER_MAX; j++) {
            if (strcmp(s_scan.console[i].address, s_found.console[j].address) != 0)
                continue;
            if (s_scan.console[i].is_awake != s_found.console[j].is_awake ||
                strcmp(s_scan.console[i].host_name, s_found.console[j].host_name) != 0)
                return 1;
            break;
        }
        if (j >= s_found_count || j >= RC_DISCOVER_MAX)
            return 1;               /* a console that was not there before */
    }
    return 0;
}

static void refresh_tick(void)
{
    uint64_t now = rc_time_ms();

    if (s_scan_sock < 0) {
        if (now < s_scan_next)
            return;
        memset(&s_scan, 0, sizeof(s_scan));
        s_scan_found = 0;
        s_scan_sock = rc_discover_open(&s_scan);
        s_scan_until = now + SH_REFRESH_WINDOW_MS;
        s_scan_next = now + SH_REFRESH_MS;   /* from the START, so a slow answer does not compound */
        return;
    }

    s_scan_found = rc_discover_pump(s_scan_sock, &s_scan, s_scan_found);
    if (now < s_scan_until && s_scan_found < RC_DISCOVER_MAX &&
        !(s_scan_found >= s_found_count && s_scan_found > 0 && scan_differs()))
        return;

    rc_discover_close(s_scan_sock);
    s_scan_sock = -1;

    /* An empty scan is ignored: it means a datagram went unanswered, not that the console has gone. */
    if (s_scan_found == 0)
        return;
    if (!scan_differs())
        return;

    /* Announced only when a console wakes. */
    {
        int i, j;

        for (i = 0; i < s_scan_found && i < RC_DISCOVER_MAX; i++) {
            if (!s_scan.console[i].is_awake)
                continue;
            for (j = 0; j < s_found_count && j < RC_DISCOVER_MAX; j++)
                if (strcmp(s_scan.console[i].address, s_found.console[j].address) == 0)
                    break;
            if (j < s_found_count && j < RC_DISCOVER_MAX && !s_found.console[j].is_awake)
                toast(RC_OV_GOOD, "%s is ready", s_scan.console[i].host_name);
        }
    }

    s_found = s_scan;
    s_found_count = s_scan_found;
    adopt_names();
    {
        /* A refresh must not move the cursor. */
        int keep = rc_menu_selected_id(&s_menu);

        build_home();
        if (keep >= 0)
            (void)rc_menu_select_id(&s_menu, keep);
    }
    rc_log("shell: a console's status changed - the cards were rebuilt\n");
}

/* A blocking search. `announce` is 0 for the search on the way in, whose answer is the card row. */
static void search(int announce)
{
    int i;

    s_content_rev++;
    rc_menu_reset(&s_menu, "Ripcord", "Searching for consoles...");
    draw(0);

    s_found_count = rc_discover(SH_DISCOVER_MS, &s_found);
    s_searched = 1;
    adopt_names();
    if (announce) {
        if (s_found_count > 0)
            toast(RC_OV_GOOD, "Found %d console%s", s_found_count, s_found_count == 1 ? "" : "s");
        else
            toast(RC_OV_WARN, "No console answered");
    }
    rc_log("shell: %d console(s) answered\n", s_found_count);
    for (i = 0; i < s_found_count; i++) {
        /* The name and the state, never the address. */
        rc_log("shell:   \"%s\" %s\n", s_found.console[i].host_name,
               s_found.console[i].is_awake ? "ready" : "in standby");
    }
}

/* Where a discovered console sits in the paired list, or -1 when this PS3 has no keys for it. */
static int paired_index_of(int found_index)
{
    return halyard_pairing_set_find(&s_set, s_found.console[found_index].address);
}

/* What a paired console answered with, or -1 when nothing did. */
static int awake_state_of(const char *host)
{
    int i;

    for (i = 0; i < s_found_count && i < RC_DISCOVER_MAX; i++) {
        if (strcmp(s_found.console[i].address, host) == 0)
            return s_found.console[i].is_awake;
    }
    return -1;
}

static void build_home(void)
{
    s_content_rev++;
    char subtitle[RC_MENU_NOTE_MAX];
    char value[RC_MENU_VALUE_MAX];
    int unpaired = 0;
    int row, i;

    for (i = 0; i < s_found_count && i < RC_DISCOVER_MAX; i++) {
        if (paired_index_of(i) < 0)
            unpaired++;
    }

    if (s_set.count == 0)
        snprintf(subtitle, sizeof(subtitle), "%s",
                 s_searched && unpaired > 0
                     ? "Nothing paired yet - pick a console to link it"
                     : "No console is paired with this PS3 yet");
    else if (s_set.count == 1)
        snprintf(subtitle, sizeof(subtitle), "One console paired%s",
                 unpaired > 0 ? ", and another answered on this network" : "");
    else
        snprintf(subtitle, sizeof(subtitle), "%d consoles paired%s", s_set.count,
                 unpaired > 0 ? ", and more answered" : "");

    rc_menu_reset(&s_menu, "Ripcord", subtitle);
    s_cards = 1;

    /* The paired consoles first, and all of them, whether or not they answered. */
    for (i = 0; i < s_set.count; i++) {
        const halyard_pairing_record *rec = &s_set.console[i];
        int awake = awake_state_of(rec->host);

        snprintf(value, sizeof(value), "%s",
                 (awake < 0) ? (s_searched ? "not seen" : "paired") : (awake ? "ready" : "standby"));
        row = rc_menu_add(&s_menu, SH_ID_PAIRED_BASE + i,
                          rec->name[0] != '\0' ? rec->name : rec->host, value,
                          (awake == 0) ? "In standby - Ripcord will wake it first"
                                       : "Stream from this console");
        rc_menu_set_tag(&s_menu, row, rec->is_ps5 ? "PS5" : "PS4");
    }

    /* Anything on the network this PS3 has no keys for. */
    for (i = 0; i < s_found_count && i < RC_DISCOVER_MAX; i++) {
        /* The search asks a PS5's port and a PS4's, so either can appear. The tag stays NEW and the
         * family goes in the line underneath. */
        const char *family = s_found.console[i].host_type;
        char note[RC_MENU_NOTE_MAX];

        if (paired_index_of(i) >= 0)
            continue;
        snprintf(value, sizeof(value), "%s", s_found.console[i].is_awake ? "ready" : "standby");
        snprintf(note, sizeof(note), "%s%s- not paired yet. Link this PS3 to it",
                 (family[0] != '\0') ? family : "", (family[0] != '\0') ? " " : "");
        row = rc_menu_add(&s_menu, SH_ID_CONSOLE_BASE + i,
                          s_found.console[i].host_name[0] != '\0' ? s_found.console[i].host_name
                                                                  : "A PlayStation",
                          value, note);
        rc_menu_set_tag(&s_menu, row, "NEW");
    }

    /* One card for pairing. Everything else is behind START. */
    (void)rc_menu_add(&s_menu, SH_ID_PAIR_NEW, "Pair a console", NULL,
                      "Link this PS3 to a console on your network");
}

/* Adds a row and logs when its description is too wide. Descriptions are drawn on one line with no
 * wrapping, so a long one is cut. */
static int add_row(int id, const char *label, const char *note)
{
    int row = rc_menu_add(&s_menu, id, label, NULL, note);
    int room = s_scr_w - sx(SH_MARGIN) * 2;
    int want;

    if (note == NULL || note[0] == '\0' || room <= 0)
        return row;

    want = rc_overlay_text(0, -10000, 2, 0x00000000u, "%s", note);
    if (want > room)
        rc_log("shell: the description for \"%s\" is %d px wide and %d px fit - it will be cut\n",
               label, want, room);
    return row;
}

/* Everything the home screen does not show, behind START. */
static void build_options(void)
{
    s_content_rev++;
    rc_menu_reset(&s_menu, "Options", NULL);
    s_cards = 0;
    (void)add_row(SH_ID_SEARCH, "Search the network",
                  "Search for consoles on your network");
    /* "Pair", not "connect": this exchanges keys with a console. */
    (void)add_row(SH_ID_PAIR_NEW, "Pair by address",
                  "Pair with a console by entering its IP address");
    (void)add_row(SH_ID_SETTINGS, "Settings",
                  "Picture, bandwidth, and what happens when you disconnect");
    (void)add_row(SH_ID_ABOUT, "About Ripcord",
                  "Version, licence, and the work this is built on");
    (void)add_row(SH_ID_QUIT, "Quit", "Close Ripcord and return to the XMB");
    (void)add_row(SH_ID_BACK, "Back", "Return to your consoles");
}

/* Forgetting a console is confirmed: getting its keys back means pairing again. Returns 1 if it was
 * forgotten. */
static int confirm_forget(int index)
{
    char question[RC_MENU_NOTE_MAX];
    const halyard_pairing_record *rec;
    int answered = 0;
    int forget = 0;

    if (index < 0 || index >= s_set.count)
        return 0;
    rec = &s_set.console[index];
    snprintf(question, sizeof(question), "Forget %s?",
             rec->name[0] != '\0' ? rec->name : rec->host);

    rc_menu_reset(&s_menu, "Forget this console", question);
    s_cards = 0;
    (void)rc_menu_add(&s_menu, SH_ID_FORGET_NO, "Keep it", NULL, "Go back and change nothing");
    (void)rc_menu_add(&s_menu, SH_ID_FORGET_YES, "Forget it", NULL,
                      "This PS3 will need its PIN again to stream from it");
    s_first_row = 0;
    forget_held();

    while (!answered) {
        uint32_t edges;

        sysUtilCheckCallback();
        /* The XMB asked us to go. Leave by the ordinary route so main()'s teardown runs
         * (rc_platform_ps3.h). */
        if (rc_ps3_exit_requested())
            break;
        edges = take_edges();

        if (edges & HALYARD_PAD_DPAD_UP)
            (void)rc_menu_move(&s_menu, -1);
        if (edges & HALYARD_PAD_DPAD_DOWN)
            (void)rc_menu_move(&s_menu, 1);
        if (edges & s_enter) {
            forget = (rc_menu_selected_id(&s_menu) == SH_ID_FORGET_YES);
            answered = 1;
        }
        /* Back is the safe answer, and "Keep it" is the row the cursor starts on. */
        if (edges & s_back)
            answered = 1;

        draw(0);
    }

    if (forget) {
        rc_log("shell: forgetting a paired console (%d of %d)\n", index + 1, s_set.count);
        (void)halyard_pairing_set_remove(&s_set, index);
        s_dirty = 1;
        if (s_set.count > 0)
            save_record();
        else
            rc_log("shell: nothing is paired now - the record file is left as it is\n");
    }
    forget_held();
    return forget;
}

/* ------------------------------------------------------------------------------------------------
 * Settings
 *
 * Every choice here is one this console was measured at. DECODE.md has the measurements.
 */

typedef struct { int w, h; } sh_resolution;

/* No 1920x1080: cellVdec opens at level 4.2, whose decoded-picture buffer is too small for 1080p at
 * the console's reference counts, so the decoder would fail on the first picture. */
static const sh_resolution SH_RESOLUTIONS[] = { { 640, 360 }, { 960, 540 }, { 1280, 720 } };
/* Stops at 20 Mbps: asked for more, cellVdec drops whole pictures. A record holding a value that is
 * not on this list keeps it until left or right is pressed; step_list then steps from the first
 * entry. */
static const int SH_BITRATES[] = { 2000, 4000, 6000, 8000, 10000, 15000, 20000 };
static const int SH_RATES[] = { 30, 60 };

#define SH_COUNT(a) ((int)(sizeof(a) / sizeof((a)[0])))

/* Steps through a list of ints and returns the new value. Wraps. */
static int step_list(const int *values, int count, int current, int delta)
{
    int at = 0, i;

    for (i = 0; i < count; i++) {
        if (values[i] == current)
            at = i;
    }
    at += delta;
    if (at >= count)
        at = 0;
    else if (at < 0)
        at = count - 1;
    return values[at];
}

static void step_resolution(int delta)
{
    int at = SH_COUNT(SH_RESOLUTIONS) - 1, i;

    for (i = 0; i < SH_COUNT(SH_RESOLUTIONS); i++) {
        if (SH_RESOLUTIONS[i].w == s_settings.stream_width &&
            SH_RESOLUTIONS[i].h == s_settings.stream_height)
            at = i;
    }
    at += delta;
    if (at >= SH_COUNT(SH_RESOLUTIONS))
        at = 0;
    else if (at < 0)
        at = SH_COUNT(SH_RESOLUTIONS) - 1;
    s_settings.stream_width = SH_RESOLUTIONS[at].w;
    s_settings.stream_height = SH_RESOLUTIONS[at].h;
}

/* kbps as "20 Mbps" or "2.5 Mbps". */
static void bitrate_text(int kbps, char *out, size_t size)
{
    if (kbps % 1000 == 0)
        snprintf(out, size, "%d Mbps", kbps / 1000);
    else
        snprintf(out, size, "%d.%d Mbps", kbps / 1000, (kbps % 1000) / 100);
}

static void refresh_settings_values(void)
{
    char text[RC_MENU_VALUE_MAX];
    int i;

    for (i = 0; i < s_menu.count; i++) {
        switch (s_menu.item[i].id) {
        case SH_ID_RESOLUTION:
            snprintf(text, sizeof(text), "%dx%d", s_settings.stream_width, s_settings.stream_height);
            break;
        case SH_ID_FPS:
            snprintf(text, sizeof(text), "%d fps", s_settings.fps);
            break;
        case SH_ID_BITRATE:
            bitrate_text(s_settings.stream_bitrate_kbps, text, sizeof(text));
            break;
        case SH_ID_SCALER:
            snprintf(text, sizeof(text), "%s", s_settings.hardware_scale ? "RSX" : "SPE cores");
            break;
        case SH_ID_SMOOTHING:
            snprintf(text, sizeof(text), "%s",
                     (s_settings.bilinear_upscale == 0) ? "Sharp"
                   : (s_settings.bilinear_upscale == 1) ? "Smooth" : "Smooth both ways");
            break;
        case SH_ID_DIAGNOSTICS:
            snprintf(text, sizeof(text), "%s", s_settings.diagnostics ? "On" : "Off");
            break;
        case SH_ID_REST:
            snprintf(text, sizeof(text), "%s",
                     (s_settings.rest_on_disconnect == 1) ? "Rest the console"
                   : (s_settings.rest_on_disconnect == 2) ? "Leave it on" : "Ask each time");
            break;
        case SH_ID_LOSS:
            snprintf(text, sizeof(text), "%s",
                     s_settings.skip_until_keyframe ? "Wait for a clean picture" : "Keep decoding");
            break;
        default:
            continue;
        }
        rc_menu_set_value(&s_menu, i, text);
    }
}

static void build_settings(void)
{
    s_content_rev++;
    int row;

    rc_menu_reset(&s_menu, "Settings", "Left and right change a setting");
    s_cards = 0;

    row = add_row(SH_ID_RESOLUTION, "Picture size",
                  "The size of the picture you ask the console to send");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_FPS, "Frame rate",
                  "60 is smoother. Try 30 if the picture quality suffers");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_BITRATE, "Bandwidth",
                  "Lower this if your network cannot keep up");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_SCALER, "Scaling",
                  "RSX is the graphics chip, SPE the Cell's cores. RSX is faster");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_SMOOTHING, "Smoothing",
                  "How the picture is enlarged. Smoothing both ways costs frames");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_DIAGNOSTICS, "Diagnostics overlay",
                  "Frame rate and loss, drawn over the picture");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_REST, "When you disconnect",
                  "Whether ending a session puts the console to sleep");
    rc_menu_set_adjustable(&s_menu, row, 1);
    row = add_row(SH_ID_LOSS, "After picture loss",
                  "Whether to show broken frames while a clean one is on its way");
    rc_menu_set_adjustable(&s_menu, row, 1);
    /* No typeface row: the atlas is built before this screen can be reached, so the setting would
     * change nothing until the next launch. */
    (void)add_row(SH_ID_BACK, "Done", "Save these settings and go back");
    refresh_settings_values();
}

/* Left or right on the selected row. Returns 1 if something changed. */
static int adjust(int delta)
{
    const rc_menu_item *item = rc_menu_selected(&s_menu);

    if (item == NULL || !item->adjustable)
        return 0;

    switch (item->id) {
    case SH_ID_RESOLUTION:   step_resolution(delta); break;
    case SH_ID_FPS:          s_settings.fps = step_list(SH_RATES, SH_COUNT(SH_RATES), s_settings.fps,
                                                      delta); break;
    case SH_ID_BITRATE:      s_settings.stream_bitrate_kbps =
                                 step_list(SH_BITRATES, SH_COUNT(SH_BITRATES),
                                           s_settings.stream_bitrate_kbps, delta); break;
    case SH_ID_SCALER:       s_settings.hardware_scale = !s_settings.hardware_scale; break;
    case SH_ID_SMOOTHING:    s_settings.bilinear_upscale =
                                 (s_settings.bilinear_upscale + (delta > 0 ? 1 : 2)) % 3; break;
    case SH_ID_DIAGNOSTICS:  s_settings.diagnostics = !s_settings.diagnostics; break;
    case SH_ID_REST:
        /* Three states: steps forwards on right and backwards on left. */
        s_settings.rest_on_disconnect = (s_settings.rest_on_disconnect + (delta >= 0 ? 1 : 2)) % 3;
        break;
    case SH_ID_LOSS:
        s_settings.skip_until_keyframe = !s_settings.skip_until_keyframe;
        break;
    default:                 return 0;
    }
    refresh_settings_values();
    s_dirty = 1;
    return 1;
}

/* The About screen: the version, the licence, the third-party libraries with their versions, and the
 * repository, which is where the list of contributors lives. */
static void build_about(void)
{
    s_content_rev++;
    rc_menu_reset(&s_menu, "About", "Ripcord for PlayStation 3");
    s_cards = 0;

    (void)add_row(SH_ID_NONE, "Version", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, RC_PS3_VERSION);
    (void)add_row(SH_ID_NONE, "Licence", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "Apache 2.0");
    (void)add_row(SH_ID_NONE, "Source and contributors", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "github.com/ripcord-project/ripcord");

    (void)add_row(SH_ID_NONE, "openh264", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "2.6.0, Cisco, BSD");
    (void)add_row(SH_ID_NONE, "Opus", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "1.5.2, Xiph.Org, BSD");
    (void)add_row(SH_ID_NONE, "Mbed TLS", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "2.28.8, Apache 2.0");
    (void)add_row(SH_ID_NONE, "FreeType", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "the console's own typefaces");
    (void)add_row(SH_ID_NONE, "PSL1GHT", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "the open PS3 SDK");

    /* NOTICE makes the same statement at length. */
    (void)add_row(SH_ID_NONE, "Not affiliated with Sony", NULL);
    rc_menu_set_value(&s_menu, s_menu.count - 1, "Independent implementation");

    (void)add_row(SH_ID_BACK, "Back", "Return to Options");
    /* The informational rows cannot be chosen, so the cursor opens on Back. */
    (void)rc_menu_select_id(&s_menu, SH_ID_BACK);
}

static void run_about(void)
{
    int running = 1;

    build_about();
    s_first_row = 0;
    forget_held();

    while (running) {
        uint32_t edges;

        sysUtilCheckCallback();
        if (rc_ps3_exit_requested())
            break;
        edges = take_edges();

        if (edges & HALYARD_PAD_DPAD_UP)
            (void)rc_menu_move(&s_menu, -1);
        if (edges & HALYARD_PAD_DPAD_DOWN)
            (void)rc_menu_move(&s_menu, 1);
        if ((edges & s_enter) || (edges & s_back))
            running = 0;

        draw(0);
    }
}

static void run_settings(void)
{
    int running = 1;

    build_settings();
    s_first_row = 0;
    forget_held();

    while (running) {
        uint32_t edges;

        sysUtilCheckCallback();
        /* The XMB asked us to go. Leave by the ordinary route so main()'s teardown runs
         * (rc_platform_ps3.h). */
        if (rc_ps3_exit_requested())
            break;
        edges = take_edges();

        if (edges & HALYARD_PAD_DPAD_UP)
            (void)rc_menu_move(&s_menu, -1);
        if (edges & HALYARD_PAD_DPAD_DOWN)
            (void)rc_menu_move(&s_menu, 1);
        if (edges & HALYARD_PAD_DPAD_LEFT)
            (void)adjust(-1);
        if (edges & HALYARD_PAD_DPAD_RIGHT)
            (void)adjust(1);
        if (edges & s_enter) {
            if (rc_menu_selected_id(&s_menu) == SH_ID_BACK)
                running = 0;
            else
                (void)adjust(1);
        }
        if (edges & s_back)
            running = 0;

        draw(0);
    }

    /* Saved on the way out, both ways out: back is "go back", not "discard". */
    save_record();
}

/* ------------------------------------------------------------------------------------------------ */

/* Returns 1 if the person asked to leave. */
static int run_options(const char *const *dirs, int dir_count)
{
    int running = 1;
    int quit = 0;

    build_options();
    s_first_row = 0;
    forget_held();

    while (running) {
        uint32_t edges;

        sysUtilCheckCallback();
        /* The XMB asked us to go. Leave by the ordinary route so main()'s teardown runs
         * (rc_platform_ps3.h). */
        if (rc_ps3_exit_requested())
            break;
        edges = take_edges();

        if (edges & HALYARD_PAD_DPAD_UP)
            (void)rc_menu_move(&s_menu, -1);
        if (edges & HALYARD_PAD_DPAD_DOWN)
            (void)rc_menu_move(&s_menu, 1);

        if (edges & s_enter) {
            switch (rc_menu_selected_id(&s_menu)) {
            case SH_ID_SEARCH:
                search(1);
                build_options();
                (void)rc_menu_select_id(&s_menu, SH_ID_SEARCH);
                forget_held();
                break;
            case SH_ID_PAIR_NEW:
                (void)rc_pair_run(NULL, NULL, NULL, NULL);
                load_record(dirs, dir_count);
                running = 0;
                break;
            case SH_ID_SETTINGS:
                run_settings();
                build_options();
                (void)rc_menu_select_id(&s_menu, SH_ID_SETTINGS);
                forget_held();
                break;
            case SH_ID_ABOUT:
                run_about();
                build_options();
                (void)rc_menu_select_id(&s_menu, SH_ID_ABOUT);
                forget_held();
                break;
            case SH_ID_QUIT:
                quit = 1;
                running = 0;
                break;
            default:
                running = 0;
                break;
            }
        }
        if ((edges & s_back) || (edges & HALYARD_PAD_OPTIONS))
            running = 0;

        if (running)
            draw(0);
    }
    return quit;
}

rc_shell_action rc_shell_run(const char *const *dirs, int dir_count)
{
    rc_shell_action action = RC_SHELL_QUIT;
    int running = 1;

    rc_log("shell: opening\n");
    if (!rc_pad_open())
        rc_log("shell: no pad - the menu cannot be driven\n");

    /* A no-op if the overlay is already prepared. */
    rc_overlay_set(1);
    if (!rc_overlay_prepared()) {
        /* Nothing to draw on. Logged, so this can be told from a shell that was never called. */
        rc_log("shell: the overlay is not prepared - going straight to the connect path\n");
        return RC_SHELL_CONNECT;
    }

    read_enter_button();
    /* A thermal baseline; its pair is taken at close. A read costs about 14 ms and must never be made
     * from a frame path (rc_thermal.h). */
    rc_thermal_reset(&s_thermal);
    rc_thermal_sample(&s_thermal);
    rc_wave_open();
    s_accent = rc_wave_accent();
    load_record(dirs, dir_count);

    /* One blocking search on the way in, so the cards open with each console's real state. `search`
     * draws "Searching for consoles" first. */
    search(0);
    build_home();
    forget_held();
    s_scan_next = rc_time_ms() + SH_REFRESH_MS;

    while (running) {
        uint32_t edges;
        int id;

        sysUtilCheckCallback();
        /* The XMB asked us to go. Leave by the ordinary route so main()'s teardown runs
         * (rc_platform_ps3.h). */
        if (rc_ps3_exit_requested())
            break;
        refresh_tick();
        edges = take_edges();

        /* A row of cards moves sideways. Up and down are accepted too. */
        if (edges & (HALYARD_PAD_DPAD_LEFT | HALYARD_PAD_DPAD_UP))
            (void)rc_menu_move(&s_menu, -1);
        if (edges & (HALYARD_PAD_DPAD_RIGHT | HALYARD_PAD_DPAD_DOWN))
            (void)rc_menu_move(&s_menu, 1);

        id = rc_menu_selected_id(&s_menu);

        if (edges & s_enter) {
            if (id >= SH_ID_PAIRED_BASE && id < SH_ID_PAIRED_BASE + HALYARD_PAIRING_MAX_CONSOLES) {
                /* Saved before returning: rc_connect reads the selection from the file, not from an
                 * argument. */
                if (s_set.selected != id - SH_ID_PAIRED_BASE) {
                    halyard_pairing_set_select(&s_set, id - SH_ID_PAIRED_BASE);
                    s_dirty = 1;
                }
                save_record();
                action = RC_SHELL_CONNECT;
                running = 0;
            } else if (id >= SH_ID_CONSOLE_BASE && id < SH_ID_CONSOLE_BASE + RC_DISCOVER_MAX) {
                int found = id - SH_ID_CONSOLE_BASE;

                /* Its address and name are already known, so pairing does not search again. */
                if (rc_pair_run(s_found.console[found].address, s_found.console[found].host_name,
                                s_found.console[found].host_id, s_found.console[found].host_type))
                    toast(RC_OV_GOOD, "Paired with %s",
                          s_found.console[found].host_name[0] != '\0'
                              ? s_found.console[found].host_name : "the console");
                load_record(dirs, dir_count);
                build_home();
                forget_held();
            } else if (id == SH_ID_PAIR_NEW) {
                if (rc_pair_run(NULL, NULL, NULL, NULL))
                    toast(RC_OV_GOOD, "Paired");
                load_record(dirs, dir_count);
                build_home();
                forget_held();
            }
        }

        /* Triangle forgets, and only on a console this PS3 has keys for. */
        if ((edges & HALYARD_PAD_TRIANGLE) && id >= SH_ID_PAIRED_BASE &&
            id < SH_ID_PAIRED_BASE + HALYARD_PAIRING_MAX_CONSOLES && s_set.count > 0) {
            {
                int at = id - SH_ID_PAIRED_BASE;
                char name[HALYARD_PAIRING_NAME_MAX];

                snprintf(name, sizeof(name), "%s", s_set.console[at].name);
                if (confirm_forget(at))
                    toast(RC_OV_WARN, "Forgot %s", name[0] != '\0' ? name : "that console");
            }
            build_home();
            forget_held();
        }

        /* START opens the options. */
        if (edges & HALYARD_PAD_OPTIONS) {
            if (run_options(dirs, dir_count))
                running = 0;
            build_home();
            forget_held();
        }

        if (running)
            draw(s_set.count > 0);
    }

    if (s_intervals > 0u && s_frames > 0u) {
        unsigned mean = (unsigned)(s_sum_frame / s_intervals);
        unsigned n = s_layer_builds ? s_layer_builds : 1u;

        rc_thermal_sample(&s_thermal);
        rc_log("shell: %u frame(s) at %dx%d - %u us a frame (worst %u) = %u fps\n",
               s_frames, s_scr_w, s_scr_h, mean, s_worst_frame_us,
               mean > 0u ? 1000000u / mean : 0u);
        rc_log("shell:   of which draw %u us: background %u, drawing %u, to video memory %u,"
               " waiting for the flip %u\n",
               (unsigned)(s_sum_draw / s_frames), (unsigned)(s_sum_wave / s_frames),
               (unsigned)(s_sum_ui / s_frames), (unsigned)(s_sum_vram / s_frames),
               (unsigned)(s_sum_wait / s_frames));
        rc_log("shell:   worst single drawing pass %u us, worst copy %u us\n",
               s_ui_worst_us, s_vram_worst_us);
        rc_log("shell:   %u frame(s) drawn while the cursor was still settling\n", s_moving_frames);
        rc_log("shell:   of the drawing: background rows %u us, compositing the interface %u us\n",
               (unsigned)((s_ticks_rows * 1000000u) / rc_tick_hz() / s_frames),
               (unsigned)((s_ticks_comp * 1000000u) / rc_tick_hz() / s_frames));
        rc_log("shell:   the interface layer was rebuilt %u time(s), %u us each\n",
               s_layer_builds, s_layer_builds ? (unsigned)(s_sum_layer / s_layer_builds) : 0u);
        {
            unsigned c = s_cards_drawn ? s_cards_drawn : 1u;

            rc_log("shell:   inside a rebuild: header %u us, cards %u us, text %u us\n",
                   (unsigned)(s_sum_header / n), (unsigned)(s_sum_cards / n),
                   (unsigned)(s_sum_text / n));
            rc_log("shell:   per card drawn (%u of them): glow %u us, shapes %u us\n",
                   s_cards_drawn, (unsigned)(s_sum_glow / c), (unsigned)(s_sum_shape / c));
        }
        if (s_thermal.available)
            rc_log("shell:   Cell %u.%u C on the way in, %u.%u C on the way out; RSX %u.%u -> %u.%u\n",
                   s_thermal.cell_first / 10u, s_thermal.cell_first % 10u,
                   s_thermal.cell_last / 10u, s_thermal.cell_last % 10u,
                   s_thermal.rsx_first / 10u, s_thermal.rsx_first % 10u,
                   s_thermal.rsx_last / 10u, s_thermal.rsx_last % 10u);
    }
    rc_log("shell: closing - %s\n", action == RC_SHELL_CONNECT ? "connecting" : "quitting");
    return action;
}
