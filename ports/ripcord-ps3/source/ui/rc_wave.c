/* See rc_wave.h. */
#include "rc_wave.h"

#include <stdint.h>
#include <string.h>
#include <time.h>

#include "rc_log.h"
#include "rc_platform.h"

/* The background's colour for each month. Hue is degrees, saturation is 0-255; both are used at a low
 * lightness. */
static const struct { short hue; unsigned char sat; const char *name; } RC_WAVE_MONTH[12] = {
    { 218, 158, "January"   },  /* deep winter blue                       */
    { 330, 107, "February"  },
    { 145, 122, "March"     },  /* the first green                        */
    { 340, 102, "April"     },
    { 110, 133, "May"       },
    { 178, 133, "June"      },
    { 200, 153, "July"      },  /* high summer, and the coldest blue      */
    { 165, 128, "August"    },
    { 275, 107, "September" },
    {  26, 173, "October"   },  /* the one everybody notices              */
    {  40, 133, "November"  },
    { 228, 153, "December"  },
};

static int s_month;
static int s_forced_month = -1;   /* see rc_wave_test_set_month - negative means "ask the clock" */
static unsigned s_last_us;

void rc_wave_test_set_month(int month)
{
    s_forced_month = (month >= 0 && month < 12) ? month : -1;
}

/* A quarter-period sine table. 8.8 fixed point, 0..256 over 0..90 degrees. */
#define RC_WAVE_SINE_STEPS 256
static short s_sine[RC_WAVE_SINE_STEPS + 1];
static int s_sine_ready;

static void build_sine(void)
{
    int i;

    /* A polynomial, not libm: no floating point and no trig call. Filled once. */
    for (i = 0; i <= RC_WAVE_SINE_STEPS; i++) {
        /* A cubic approximation of sin over 0..pi/2. x is 0..1 in 8.8. */
        int x = (i * 256) / RC_WAVE_SINE_STEPS;
        int xx = (x * x) >> 8;

        /* (3x - x^3) / 2, which lands on 0 and 256 at the ends. */
        s_sine[i] = (short)((x * 3 - ((xx * x) >> 8)) >> 1);
        if (s_sine[i] > 256)
            s_sine[i] = 256;
    }
    s_sine_ready = 1;
}

/* sin over a full turn, phase in 0..1023, result -256..256. */
static int wave_sin(int phase)
{
    int q, i, v;

    phase &= 1023;
    q = phase >> 8;
    i = phase & 255;
    switch (q) {
    case 0: v =  s_sine[i]; break;
    case 1: v =  s_sine[256 - i]; break;
    case 2: v = -s_sine[i]; break;
    default: v = -s_sine[256 - i]; break;
    }
    return v;
}

void rc_wave_open(void)
{
    time_t now;
    struct tm *lt;

    if (!s_sine_ready)
        build_sine();

    s_month = 0;
    if (s_forced_month >= 0) {
        s_month = s_forced_month;
    } else {
        now = time(NULL);
        lt = localtime(&now);
        if (lt != NULL && lt->tm_mon >= 0 && lt->tm_mon < 12)
            s_month = lt->tm_mon;
    }

    /* Logged so a colour on screen can be matched to the month the console's clock reported. */
    rc_log("wave:  %s\n", RC_WAVE_MONTH[s_month].name);
}

const char *rc_wave_month(void)
{
    return RC_WAVE_MONTH[s_month].name;
}

/* Hue 0-359, saturation and value 0-255, to opaque ARGB. */
static uint32_t hsv(int h, int s, int v)
{
    int region, f, p, q, t, r, g, b;

    if (s == 0)
        return 0xff000000u | (uint32_t)((v << 16) | (v << 8) | v);

    h = ((h % 360) + 360) % 360;
    region = h / 60;
    f = ((h - region * 60) * 255) / 60;
    p = (v * (255 - s)) / 255;
    q = (v * (255 - (s * f) / 255)) / 255;
    t = (v * (255 - (s * (255 - f)) / 255)) / 255;

    switch (region) {
    case 0:  r = v; g = t; b = p; break;
    case 1:  r = q; g = v; b = p; break;
    case 2:  r = p; g = v; b = t; break;
    case 3:  r = p; g = q; b = v; break;
    case 4:  r = t; g = p; b = v; break;
    default: r = v; g = p; b = q; break;
    }
    return 0xff000000u | (uint32_t)((r << 16) | (g << 8) | b);
}

/*
 * The accent sets body-size text on the card's near-black fill, so it must clear WCAG's 4.5:1.
 * rc_wave_accent lowers the saturation in steps until the colour is light enough; a hue that already
 * clears the threshold keeps its saturation. tests/wave_test.c checks every month against the real WCAG
 * figure.
 *
 * The luminance here approximates sRGB's gamma as a square: monotonic, and free of floating point.
 */
static unsigned linearise(unsigned c)
{
    return (c * c) / 255u;
}

/* 0-255, the same weighting WCAG uses. */
static unsigned accent_luminance(uint32_t rgb)
{
    return (2126u * linearise((rgb >> 16) & 0xffu)
          + 7152u * linearise((rgb >> 8) & 0xffu)
          +  722u * linearise(rgb & 0xffu)) / 10000u;
}

#define RC_WAVE_ACCENT_MIN_LUM 60u   /* about 4.8:1 on the card - see the note above */

uint32_t rc_wave_accent(void)
{
    int sat = 190;
    uint32_t c;

    /* Brighter and more saturated than the background: it has to carry small text. */
    for (;;) {
        c = hsv(RC_WAVE_MONTH[s_month].hue, sat, 245);
        if (accent_luminance(c) >= RC_WAVE_ACCENT_MIN_LUM || sat <= 60)
            break;
        sat -= 5;
    }
    return c;
}

/* Three ribbons: a soft vertical falloff around a slowly moving centre line, added so that where two
 * cross they brighten. */
#define RC_WAVE_RIBBONS 3
static const struct {
    short y_permille;   /* where its centre sits, in thousandths of the height */
    short amp_permille; /* how far it swings                                   */
    short thick;        /* half-height of the falloff, in thousandths          */
    short freq;         /* cycles across the screen, x16                       */
    short speed;        /* phase steps per second                              */
    short level;        /* peak brightness, 0-255                              */
} RC_WAVE_RIBBON[RC_WAVE_RIBBONS] = {
    { 600, 111,  278,  18,  53,  46 },
    { 680, 153,  352,  12,  38,  38 },
    { 550,  83,  194,  27,  71,  26 },
};

#define RC_WAVE_MAX_W 1920

/* The three peaks are added and the sum indexes a 256-entry palette with no clamp in the inner loop, so
 * the sum has to fit. */
typedef char rc_wave_levels_fit[(46 + 38 + 26) < 256 ? 1 : -1];

/* Each ribbon has one table indexed by the signed offset y - centre[x], spanning every offset the
 * screen can produce, with zeroes outside its band. The inner loop has no divide and no branch. */
#define RC_WAVE_MAX_H 1088
#define RC_WAVE_DY_BIAS RC_WAVE_MAX_H
#define RC_WAVE_DY_SPAN (RC_WAVE_MAX_H * 2 + 1)

/* The wave is drawn at quarter scale and expanded bilinearly. The ratio is exactly four, so the only
 * weights are 0, 1/4, 1/2 and 3/4, all reachable with avg2. It stays in main memory and is never handed
 * to the RSX. */
#define RC_WAVE_SHRINK 4
/* The width is rounded up to a multiple of four pixels and the buffer aligned to 128, so an SPE can be
 * given it: the MFC refuses a transfer whose size is not 1, 2, 4, 8 or a multiple of 16 bytes, and a
 * strided transfer needs every row to satisfy that. A bad size hangs. See rc_spu_yuv_job.h. */
#define RC_WAVE_SMALL_W (((RC_WAVE_MAX_W / RC_WAVE_SHRINK + 1) + 3) & ~3)
#define RC_WAVE_SMALL_H (RC_WAVE_MAX_H / RC_WAVE_SHRINK + 1)

static uint32_t s_small[RC_WAVE_SMALL_W * RC_WAVE_SMALL_H] __attribute__((aligned(128)));

/* The mean of two packed pixels without unpacking them: the bits they share, plus half the bits they do
 * not. The mask drops what would carry between channels. */
static uint32_t avg2(uint32_t a, uint32_t b)
{
    return (a & b) + (((a ^ b) >> 1) & 0x7f7f7f7fu);
}

/* The wave, at whatever size it is asked for. Every dimension is proportional to the size. */
static void wave_fill(uint32_t *dst, int w, int h, int stride_px, uint64_t ms)
{
    /* Per-column centre lines, computed once a frame. */
    static short centre[RC_WAVE_RIBBONS][RC_WAVE_MAX_W];
    static unsigned char band[RC_WAVE_RIBBONS][RC_WAVE_DY_SPAN];
    /* The month's hue at every brightness, by vertical lift. Rebuilt when the month changes. */
    static uint32_t ramp[16][256];
    static int ramp_month = -1;
    int reach_lo[RC_WAVE_RIBBONS], reach_hi[RC_WAVE_RIBBONS];
    int rib, x, y;

    if (ramp_month != s_month) {
        int lift, v;

        for (lift = 0; lift < 16; lift++) {
            int br = 5 + lift / 3, bg = 7 + lift / 2, bb = 11 + lift;

            for (v = 0; v < 256; v++) {
                uint32_t c = hsv(RC_WAVE_MONTH[s_month].hue, RC_WAVE_MONTH[s_month].sat, v);
                int r = br + (int)((c >> 16) & 0xffu);
                int g = bg + (int)((c >> 8) & 0xffu);
                int b = bb + (int)(c & 0xffu);

                if (r > 255) r = 255;
                if (g > 255) g = 255;
                if (b > 255) b = 255;
                ramp[lift][v] = 0xff000000u | (uint32_t)((r << 16) | (g << 8) | b);
            }
        }
        ramp_month = s_month;
    }

    for (rib = 0; rib < RC_WAVE_RIBBONS; rib++) {
        int cy = (RC_WAVE_RIBBON[rib].y_permille * h) / 1000;
        int amp = (RC_WAVE_RIBBON[rib].amp_permille * h) / 1000;
        int phase = (int)((ms * (uint64_t)RC_WAVE_RIBBON[rib].speed) / 1000u);
        int thick = (RC_WAVE_RIBBON[rib].thick * h) / 1000;
        int i;

        if (thick < 1)
            thick = 1;

        for (x = 0; x < w; x++) {
            /* The fundamental, plus a faster harmonic at a fraction of the amplitude. */
            int p1 = (x * RC_WAVE_RIBBON[rib].freq * 64) / w + phase;
            int p2 = (x * RC_WAVE_RIBBON[rib].freq * 147) / w + (phase * 8) / 5;

            centre[rib][x] = (short)(cy + (wave_sin(p1) * amp) / 256
                                        + (wave_sin(p2) * amp) / 896);
        }

        /* The band table: zero outside the band, and a squared falloff inside, which has no visible
         * edge where it reaches zero. */
        memset(band[rib], 0, sizeof(band[rib]));
        for (i = -thick + 1; i < thick; i++) {
            int mag = (i < 0) ? -i : i;
            int u = 256 - (mag * 256) / thick;   /* 256 at the centre, 0 at the edge */
            int sq = (u * u) >> 8;

            band[rib][i + RC_WAVE_DY_BIAS] = (unsigned char)((sq * RC_WAVE_RIBBON[rib].level) >> 8);
        }

        /* The rows this ribbon can reach. A row outside every ribbon's reach is a flat fill. */
        {
            int lo = centre[rib][0], hi = centre[rib][0];

            for (x = 1; x < w; x++) {
                if (centre[rib][x] < lo) lo = centre[rib][x];
                if (centre[rib][x] > hi) hi = centre[rib][x];
            }
            reach_lo[rib] = lo - thick;
            reach_hi[rib] = hi + thick;
        }
    }

    for (y = 0; y < h; y++) {
        uint32_t *row = dst + (size_t)y * (size_t)stride_px;
        const short *c0 = centre[0], *c1 = centre[1], *c2 = centre[2];
        const unsigned char *b0 = band[0], *b1 = band[1], *b2 = band[2];
        /* The floor lifts very slightly towards the bottom. */
        const uint32_t *pal = ramp[(y * 14) / h];
        int yb = y + RC_WAVE_DY_BIAS;

        if ((y < reach_lo[0] || y > reach_hi[0]) && (y < reach_lo[1] || y > reach_hi[1]) &&
            (y < reach_lo[2] || y > reach_hi[2])) {
            uint32_t flat = pal[0];

            for (x = 0; x < w; x++)
                row[x] = flat;
            continue;
        }

        for (x = 0; x < w; x++)
            row[x] = pal[b0[yb - c0[x]] + b1[yb - c1[x]] + b2[yb - c2[x]]];
    }
}

/* One output row, four-times bilinear from two source rows. `fy` is which of the four vertical phases
 * this row is; phase 0 needs no vertical work. A dcbz on the output does not help here. */
static void expand_row(uint32_t *out, int w, const uint32_t *a, const uint32_t *b, int sw, int fy)
{
    static uint32_t tmp[RC_WAVE_SMALL_W];
    const uint32_t *src;
    int i, x;

    if (fy == 0) {
        src = a;
    } else {
        for (i = 0; i <= sw; i++) {
            uint32_t m = avg2(a[i], b[i]);

            tmp[i] = (fy == 2) ? m : (fy == 1) ? avg2(a[i], m) : avg2(m, b[i]);
        }
        src = tmp;
    }

    x = 0;
    for (i = 0; i < sw && x + 4 <= w; i++) {
        uint32_t t0 = src[i], t1 = src[i + 1];
        uint32_t m = avg2(t0, t1);

        out[x] = t0;
        out[x + 1] = avg2(t0, m);
        out[x + 2] = m;
        out[x + 3] = avg2(m, t1);
        x += 4;
    }
    /* The tail, when the width is not a multiple of four. */
    for (; i < sw && x < w; i++) {
        uint32_t t0 = src[i], t1 = src[i + 1];
        uint32_t m = avg2(t0, t1);

        out[x++] = t0;
        if (x < w) out[x++] = avg2(t0, m);
        if (x < w) out[x++] = m;
        if (x < w) out[x++] = avg2(m, t1);
    }
    while (x < w) {
        out[x] = src[sw];
        x++;
    }
}

/*
 * The motes: slow drifting points of light. Each is born in the band the ribbons occupy, drifts up or
 * down, fades in and fades out.
 *
 * They are drawn at full size, after the expansion, and added to what is under them with a clamp.
 *
 * Each has a depth: a far mote is small, bright and slow, a near one large, dim and quick. The peak
 * falls as the square of the radius, so the total light is about the same.
 *
 * The tent kernel is evaluated against the sub-pixel position, which keeps the motion smooth.
 */
#define RC_WAVE_MOTES 26

/* The band they are born in, in percent of the height. */
#define RC_WAVE_MOTE_BAND_TOP 50
#define RC_WAVE_MOTE_BAND_BOT 74

static struct {
    int x, y;          /* 16.16 fixed point, in FULL-SIZE pixels */
    int vx, vy;        /* per second, same units                 */
    int age, life;     /* milliseconds                           */
    short level;       /* peak brightness at the centre, 0-255   */
    short slope;       /* the tent's steepness: SMALLER is wider, softer and nearer */
    short draw;        /* level faded for age - this frame's     */
} s_mote[RC_WAVE_MOTES];
static int s_motes_ready;
static uint64_t s_mote_ms;

/* A small deterministic sequence, to scatter the motes. */
static unsigned mote_rand(unsigned *state)
{
    *state = (*state * 1664525u) + 1013904223u;
    return (*state >> 16) & 0x7fffu;
}

static unsigned s_mote_seed = 0x5eed1234u;

static void mote_spawn(int i, int w, int h, int stagger)
{
    int top = (h * RC_WAVE_MOTE_BAND_TOP) / 100;
    int bot = (h * RC_WAVE_MOTE_BAND_BOT) / 100;
    int depth = (int)(mote_rand(&s_mote_seed) % 256u);   /* 0 far, 255 near */
    int up = (mote_rand(&s_mote_seed) & 1u) != 0u;

    s_mote[i].x = (int)(mote_rand(&s_mote_seed) % (unsigned)w) << 16;
    s_mote[i].y = (top + (int)(mote_rand(&s_mote_seed) % (unsigned)(bot - top))) << 16;

    /* Near ones move faster. 65,536 is a pixel a second. */
    s_mote[i].vy = (6 + (depth * 16) / 255) * 65536;
    if (up)
        s_mote[i].vy = -s_mote[i].vy;
    s_mote[i].vx = ((int)(mote_rand(&s_mote_seed) % 7u) - 3) * 65536;

    /* Radius 1.5 px far to 3.5 near; the slope is 256/radius. The peak falls as the square of the
     * radius. */
    s_mote[i].slope = (short)(170 - (depth * 97) / 255);
    s_mote[i].level = (short)(92 - (depth * 72) / 255);

    s_mote[i].life = 9000 + (int)(mote_rand(&s_mote_seed) % 7000u);
    /* Staggered at start-up, so they do not all fade together. */
    s_mote[i].age = stagger ? (int)(mote_rand(&s_mote_seed) % (unsigned)s_mote[i].life) : 0;
}

static void motes_update(int w, int h, uint64_t ms)
{
    unsigned elapsed;
    int i;

    if (!s_motes_ready) {
        for (i = 0; i < RC_WAVE_MOTES; i++)
            mote_spawn(i, w, h, 1);
        s_motes_ready = 1;
    }

    /* Clamped: a first frame, or a clock that jumped, must not move every mote across the screen. */
    elapsed = (s_mote_ms == 0u || ms < s_mote_ms) ? 0u : (unsigned)(ms - s_mote_ms);
    if (elapsed > 200u)
        elapsed = 200u;
    s_mote_ms = ms;

    for (i = 0; i < RC_WAVE_MOTES; i++) {
        int level, t;

        s_mote[i].age += (int)elapsed;
        if (s_mote[i].age >= s_mote[i].life) {
            mote_spawn(i, w, h, 0);
            continue;
        }
        s_mote[i].x += (int)(((int64_t)s_mote[i].vx * (int)elapsed) / 1000);
        s_mote[i].y += (int)(((int64_t)s_mote[i].vy * (int)elapsed) / 1000);
        if (s_mote[i].x < 0)
            s_mote[i].x += w << 16;
        if (s_mote[i].x >= (w << 16))
            s_mote[i].x -= w << 16;

        /* In over the first fifth of its life, out over the last third. */
        level = s_mote[i].level;
        t = (s_mote[i].age * 255) / s_mote[i].life;
        if (t < 51)
            level = (level * t) / 51;
        else if (t > 170)
            level = (level * (255 - t)) / 85;
        s_mote[i].draw = (short)level;
    }
}

/* One axis of the tent, for an offset of `step` whole pixels against a fraction in 256ths. */
static int mote_weight(int step, int frac, int slope)
{
    int t = step * 256 - frac;

    if (t < 0)
        t = -t;
    t = 256 - (t * slope) / 256;
    return (t < 0) ? 0 : t;
}

static void motes_row(uint32_t *dst, int w, int y)
{
    int i;

    for (i = 0; i < RC_WAVE_MOTES; i++) {
        int cy, cx, fx, fy, dy, wy, dx;

        if (s_mote[i].draw <= 0)
            continue;
        cy = s_mote[i].y >> 16;
        dy = y - cy;
        if (dy < -3 || dy > 4)
            continue;
        fy = (s_mote[i].y >> 8) & 0xff;
        wy = mote_weight(dy, fy, s_mote[i].slope);
        if (wy <= 0)
            continue;

        cx = s_mote[i].x >> 16;
        fx = (s_mote[i].x >> 8) & 0xff;

        for (dx = -3; dx <= 4; dx++) {
            int px = cx + dx;
            int wx = mote_weight(dx, fx, s_mote[i].slope);
            unsigned add, r, g, b;
            uint32_t c;

            if (px < 0 || px >= w || wx <= 0)
                continue;
            add = (unsigned)((s_mote[i].draw * wx * wy) >> 16);
            if (add == 0u)
                continue;

            c = dst[px];
            r = ((c >> 16) & 0xffu) + add;
            g = ((c >> 8) & 0xffu) + add;
            b = (c & 0xffu) + add;
            if (r > 255u) r = 255u;
            if (g > 255u) g = 255u;
            if (b > 255u) b = 255u;
            dst[px] = 0xff000000u | (r << 16) | (g << 8) | b;
        }
    }
}

/* rc_wave_begin builds the small buffer once a frame; rc_wave_row expands one row of it. */
static int s_sw, s_sh;
static uint64_t s_row_t0;

void rc_wave_begin(int w, int h, uint64_t ms)
{
    s_row_t0 = rc_tick();
    if (w <= 0 || h <= 0)
        return;
    if (w > RC_WAVE_MAX_W)
        w = RC_WAVE_MAX_W;
    if (h > RC_WAVE_MAX_H)
        h = RC_WAVE_MAX_H;
    if (!s_sine_ready)
        build_sine();

    /* One column and one row more than the division needs: the right-hand and bottom output pixels
     * interpolate towards a neighbour that has to exist. */
    s_sw = w / RC_WAVE_SHRINK;
    s_sh = h / RC_WAVE_SHRINK;
    if (s_sw < 2) s_sw = 2;
    if (s_sh < 2) s_sh = 2;

    wave_fill(s_small, s_sw + 1, s_sh + 1, RC_WAVE_SMALL_W, ms);
    motes_update(w, h, ms);
    s_last_us = (unsigned)(((rc_tick() - s_row_t0) * 1000000u) / rc_tick_hz());
}

const uint32_t *rc_wave_small(int *w, int *h, int *stride_px)
{
    if (s_sw <= 0)
        return NULL;
    if (w != NULL) *w = s_sw + 1;
    if (h != NULL) *h = s_sh + 1;
    if (stride_px != NULL) *stride_px = RC_WAVE_SMALL_W;
    return s_small;
}

void rc_wave_motes_row(uint32_t *dst, int w, int y)
{
    if (dst == NULL || w <= 0)
        return;
    if (w > RC_WAVE_MAX_W)
        w = RC_WAVE_MAX_W;
    motes_row(dst, w, y);
}

void rc_wave_row(uint32_t *dst, int w, int y)
{
    int sy, fy;

    if (dst == NULL || w <= 0 || s_sw <= 0)
        return;
    if (w > RC_WAVE_MAX_W)
        w = RC_WAVE_MAX_W;

    sy = y / RC_WAVE_SHRINK;
    fy = y % RC_WAVE_SHRINK;
    if (sy > s_sh - 1) { sy = s_sh - 1; fy = RC_WAVE_SHRINK - 1; }
    if (sy < 0) { sy = 0; fy = 0; }

    expand_row(dst, w, s_small + (size_t)sy * RC_WAVE_SMALL_W,
               s_small + (size_t)(sy + 1) * RC_WAVE_SMALL_W, s_sw, fy);
    motes_row(dst, w, y);
}

void rc_wave_draw(uint32_t *dst, int w, int h, int stride_px, uint64_t ms)
{
    uint64_t t0 = rc_tick();
    int y;

    if (dst == NULL || w <= 0 || h <= 0)
        return;
    if (h > RC_WAVE_MAX_H)
        h = RC_WAVE_MAX_H;

    rc_wave_begin(w, h, ms);
    for (y = 0; y < h; y++)
        rc_wave_row(dst + (size_t)y * (size_t)stride_px, w, y);

    s_last_us = (unsigned)(((rc_tick() - t0) * 1000000u) / rc_tick_hz());
}

unsigned rc_wave_last_us(void)
{
    return s_last_us;
}
