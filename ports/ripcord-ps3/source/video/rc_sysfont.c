/*
 * ripcord-ps3 - the console's own typeface, read as a font file with FreeType. See rc_sysfont.h.
 *
 * Every glyph is rasterised once, in rc_sysfont_open, and never again. Drawing and measuring are a table
 * lookup and a memcpy: they run on the decode thread, where a FreeType call stalls the pipeline.
 */
#include "rc_sysfont.h"

#include <ft2build.h>
#include FT_FREETYPE_H

#include <stdio.h>
#include <string.h>

static FT_Library s_lib;
static FT_Face s_face;
static int s_ready;
static char s_status[112] = "not tried";
static const char *s_face_name = "?";

/* The atlas: printable ASCII at each size. A glyph is its coverage plus where its box sits relative to
 * the pen and baseline and how far the pen moves afterwards, all as FreeType reported them at that
 * size. */
#define RC_SF_FIRST   32
#define RC_SF_LAST    126
#define RC_SF_COUNT   (RC_SF_LAST - RC_SF_FIRST + 1)
/* Body, heading, and a display size for the shell's wordmark and console names. */
#define RC_SF_SIZES   3
/* Per size. A 56-pixel face needs about 183 KB for its 95 glyphs. build_size refuses a glyph that does
 * not fit. */
#define RC_SF_ARENA   (384u * 1024u)

typedef struct {
    short w, h;
    short left, top;
    short advance;
    unsigned int at;     /* offset into the size's arena */
} rc_sf_glyph;

static rc_sf_glyph s_glyph[RC_SF_SIZES][RC_SF_COUNT];
static unsigned char s_arena[RC_SF_SIZES][RC_SF_ARENA];
static unsigned s_arena_used[RC_SF_SIZES];
static int s_px[RC_SF_SIZES];
/* The widest digit's advance, per size: the cell a tabular digit is centred in. */
static short s_digit_cell[RC_SF_SIZES];
static int s_ascent_px[RC_SF_SIZES];
/* The height of a capital, per size, measured off 'H'. */
static int s_cap_px[RC_SF_SIZES];
static int s_slot;           /* which size rc_sysfont_set_size selected */
static int s_tabular;        /* digits in fixed cells - see s_digit_cell */
static int s_sizes_built;

static int fail(const char *step, int rc)
{
    snprintf(s_status, sizeof(s_status), "%s refused (%d)", step, rc);
    return 0;
}

/* The faces to try, in order. Which files a given firmware carries is not known in advance. */
static const struct {
    const char *what;
    const char *path;
} kFaces[] = {
    { "Rodin Regular",     "/dev_flash/data/font/SCE-PS3-RD-R-LATIN.TTF" },
    { "New Rodin (JP set)", "/dev_flash/data/font/SCE-PS3-NR-R-JPN.TTF" },
    { "Seurat Regular",    "/dev_flash/data/font/SCE-PS3-SR-R-LATIN.TTF" },
};

/* Renders the printable ASCII at one size into that size's arena. Called only from rc_sysfont_open. */
static int build_size(int slot, int pixels)
{
    unsigned code;

    if (FT_Set_Pixel_Sizes(s_face, 0, (FT_UInt)pixels) != 0)
        return 0;

    s_px[slot] = pixels;
    /* The face's own ascender at this size, in 26.6 fixed point. */
    s_ascent_px[slot] = (int)(s_face->size->metrics.ascender >> 6);
    /* A face with no 'H' falls back to the ascent. */
    if (FT_Load_Char(s_face, (FT_ULong)'H', FT_LOAD_DEFAULT) == 0)
        s_cap_px[slot] = (int)(s_face->glyph->metrics.horiBearingY >> 6);
    if (s_cap_px[slot] <= 0)
        s_cap_px[slot] = s_ascent_px[slot];
    s_arena_used[slot] = 0u;

    for (code = RC_SF_FIRST; code <= RC_SF_LAST; code++) {
        rc_sf_glyph *g = &s_glyph[slot][code - RC_SF_FIRST];
        FT_GlyphSlot slotp;
        unsigned need;
        int row;

        memset(g, 0, sizeof(*g));
        if (FT_Load_Char(s_face, (FT_ULong)code, FT_LOAD_RENDER) != 0)
            continue;
        slotp = s_face->glyph;

        g->advance = (short)(slotp->advance.x >> 6);
        g->left = (short)slotp->bitmap_left;
        g->top = (short)slotp->bitmap_top;
        g->w = (short)slotp->bitmap.width;
        g->h = (short)slotp->bitmap.rows;

        need = (unsigned)g->w * (unsigned)g->h;
        if (need == 0u || slotp->bitmap.buffer == NULL)
            continue;
        if (s_arena_used[slot] + need > RC_SF_ARENA) {
            /* Out of arena. The glyph keeps its advance, so the run still spaces correctly, and draws
             * nothing. */
            g->w = 0;
            g->h = 0;
            continue;
        }

        g->at = s_arena_used[slot];
        for (row = 0; row < g->h; row++) {
            memcpy(s_arena[slot] + g->at + (size_t)row * (size_t)g->w,
                   slotp->bitmap.buffer + (size_t)row * (size_t)slotp->bitmap.pitch,
                   (size_t)g->w);
        }
        s_arena_used[slot] += need;
    }

    {
        unsigned d;

        s_digit_cell[slot] = 0;
        for (d = (unsigned)'0'; d <= (unsigned)'9'; d++) {
            short a = s_glyph[slot][d - RC_SF_FIRST].advance;

            if (a > s_digit_cell[slot])
                s_digit_cell[slot] = a;
        }
    }
    return 1;
}

int rc_sysfont_open(float body_px, float heading_px, float display_px)
{
    unsigned i;
    int rc = -1;

    if (s_ready)
        return 1;

    rc = FT_Init_FreeType(&s_lib);
    if (rc != 0)
        return fail("FT_Init_FreeType", rc);

    for (i = 0u; i < sizeof(kFaces) / sizeof(kFaces[0]); i++) {
        rc = FT_New_Face(s_lib, kFaces[i].path, 0, &s_face);
        if (rc == 0) {
            s_face_name = kFaces[i].what;
            break;
        }
    }
    if (s_face == NULL) {
        FT_Done_FreeType(s_lib);
        s_lib = NULL;
        return fail("FT_New_Face (no system face opened)", rc);
    }

    /* All three sizes are built here, never on demand, at the sizes the caller derived from the
     * display. */
    if (!build_size(0, (int)body_px) || !build_size(1, (int)heading_px) ||
        !build_size(2, (int)display_px)) {
        FT_Done_Face(s_face);
        s_face = NULL;
        FT_Done_FreeType(s_lib);
        s_lib = NULL;
        return fail("FT_Set_Pixel_Sizes while building the atlas", 0);
    }
    s_sizes_built = 3;
    s_slot = 0;

    /* FreeType is finished with: close the face and the library. */
    FT_Done_Face(s_face);
    s_face = NULL;
    FT_Done_FreeType(s_lib);
    s_lib = NULL;

    s_ready = 1;
    snprintf(s_status, sizeof(s_status),
             "ready - %s, %d/%d/%d px, ascent %d, cap %d, atlas %u+%u+%u bytes",
             s_face_name, s_px[0], s_px[1], s_px[2], s_ascent_px[0], s_cap_px[0],
             s_arena_used[0], s_arena_used[1], s_arena_used[2]);
    return 1;
}

const char *rc_sysfont_status(void)
{
    return s_status;
}

int rc_sysfont_ascent(void)
{
    return s_ready ? s_ascent_px[s_slot] : 0;
}

int rc_sysfont_cap_height(void)
{
    return s_ready ? s_cap_px[s_slot] : 0;
}

/* Sticky like the size: measuring and drawing are two calls and must agree. */
void rc_sysfont_set_tabular(int on)
{
    s_tabular = on;
}

void rc_sysfont_set_size(float pixels)
{
    int want = 0, best = -1, i;

    if (!s_ready)
        return;
    /* The nearest of the sizes built. */
    for (i = 0; i < s_sizes_built && i < RC_SF_SIZES; i++) {
        int d = (int)pixels - s_px[i];

        if (d < 0)
            d = -d;
        if (best < 0 || d < best) {
            best = d;
            want = i;
        }
    }
    s_slot = want;
}

int rc_sysfont_render(unsigned char *cov, int cov_w, int cov_h, int x, int baseline,
                      const char *text)
{
    int pen = x;
    int i;

    if (!s_ready || text == NULL)
        return 0;

    for (i = 0; text[i] != '\0'; i++) {
        unsigned char c = (unsigned char)text[i];
        const rc_sf_glyph *g;
        int gx, gy;

        if (c < RC_SF_FIRST || c > RC_SF_LAST)
            c = '?';
        g = &s_glyph[s_slot][c - RC_SF_FIRST];

        /* A NULL buffer measures: it only reads advances out of the atlas. */
        {
            int cell = 0;
            int pad = 0;

            if (s_tabular && c >= '0' && c <= '9') {
                cell = s_digit_cell[s_slot];
                /* Centred in its cell. */
                pad = (cell - g->advance) / 2;
            }

        if (cov != NULL && g->w > 0) {
            int ox = pen + pad + g->left;
            int oy = baseline - g->top;

            for (gy = 0; gy < g->h; gy++) {
                const unsigned char *src = s_arena[s_slot] + g->at + (size_t)gy * (size_t)g->w;
                int py = oy + gy;
                unsigned char *dst;

                if (py < 0 || py >= cov_h)
                    continue;
                dst = cov + (size_t)py * (size_t)cov_w;
                for (gx = 0; gx < g->w; gx++) {
                    int px = ox + gx;

                    if (px < 0 || px >= cov_w)
                        continue;
                    /* The maximum, not an assignment: glyphs in a run overlap by a pixel, and
                     * overwriting cuts a notch out of the earlier one. */
                    if (src[gx] > dst[px])
                        dst[px] = src[gx];
                }
            }
        }
            pen += (cell > 0) ? cell : g->advance;
        }
    }

    return pen - x;
}
