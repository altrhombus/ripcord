/*
 * ripcord-ps3 - the on-screen diagnostics overlay. See the .c for what it may and may not do to the
 * memory it draws into.
 *
 * Ordering is the caller's job. rc_overlay_end() queues the copy over the picture, so call it after the
 * picture has been queued and before the flip. Call it on every frame, even when rc_overlay_begin()
 * declines to rebuild the text: the picture blit clears the back buffer each time.
 */
#ifndef RC_OVERLAY_H
#define RC_OVERLAY_H

#include <stdint.h>

/* The palette, as ARGB. The top byte is carried but the panel is opaque (rc_video_overlay_blit). */
#define RC_OV_PANEL    0xFF12161Cu   /* the body                                            */
#define RC_OV_HEADER   0xFF1B2129u   /* the title bar, lifted so the name separates from it  */
#define RC_OV_EDGE     0xFF39434Fu
#define RC_OV_ACCENT   0xFF4A9EFFu
#define RC_OV_TEXT     0xFFE6EAEFu
#define RC_OV_LABEL    0xFF8A94A0u   /* field names - present but not competing with the values */
#define RC_OV_GOOD     0xFF5FD08Au
#define RC_OV_WARN     0xFFF0C04Au
#define RC_OV_BAD      0xFFF06060u
#define RC_OV_TRACK    0xFF232B34u   /* the empty part of a sparkline                       */

/* Asks for the platform's own font, with the drawn font as the fallback. Call before rc_overlay_set,
 * which is where it is tried. Off until called. */
void rc_overlay_set_system_font(int on);

/*
 * Prepares the overlay: allocates its panel and builds its font atlas. Expensive. Call it at session
 * set-up, not from the present path.
 */
void rc_overlay_set(int on);

/* Shows or hides it. Cheap, and safe to call from anywhere. */
void rc_overlay_show(int on);
int  rc_overlay_shown(void);

/* Whether the bitmap and atlas exist. Nothing can be drawn before rc_overlay_set has succeeded. */
int  rc_overlay_prepared(void);

/* Prepared and shown. */
int  rc_overlay_on(void);

/* 1 when the console's own face opened, 0 when the drawn fallback is in use. */
int  rc_overlay_using_system_font(void);

/* Converts a measurement in design pixels (against a 1920x1080 screen) to real ones. */
int rc_overlay_px(int design);

/*
 * The panel is the region the diagnostics overlay and the status card lay out against. The surface is
 * the whole bitmap, which is the display's own size, so a caller laying out against it works in real
 * pixels.
 */
int rc_overlay_width(void);
int rc_overlay_height(void);
int rc_overlay_surface_width(void);
int rc_overlay_surface_height(void);

/* How far below a run's top edge its baseline sits, for aligning two sizes on one row. */
int rc_overlay_ascent(int scale);

/* The height of a capital at this scale. */
int rc_overlay_cap_height(int scale);

/* The y to hand rc_overlay_text so a label sits centred in a box, given the box's top and height. */
int rc_overlay_text_y(int box_y, int box_h, int scale);

/*
 * Starts a rebuild. 0 means "not due": the bitmap still holds the last text and the caller should go
 * straight to rc_overlay_end() to queue the copy.
 */
int  rc_overlay_begin(void);

/* The same, with no throttle and no `shown` gate, for drawing on a change. Pair with
 * rc_overlay_end_now. */
int  rc_overlay_begin_now(void);

/*
 * The same again, for a caller drawing the whole surface instead of the panel. `clear` asks for opaque
 * black first; pass 0 when the caller writes every pixel itself.
 */
int  rc_overlay_begin_surface(int clear);

/* How long every text run since the last reset took, in microseconds, and how many there were. */
void rc_overlay_text_cost(unsigned *us, unsigned *runs, int reset);

/*
 * Aims the drawing at another buffer, or back at the surface with NULL. The destination must be at
 * least as large as the surface.
 */
void rc_overlay_target(uint32_t *px, int pitch);

/*
 * Called for each row a drawing operation puts ink on, with the row and the half-open column range.
 * NULL turns it off. Bounds are conservative, never tight.
 */
void rc_overlay_set_ink_hook(void (*hook)(int y, int x0, int x1));

/* 1 when the RSX reads the bitmap in main memory instead of a copy in its own. Cache flushing is then
 * this side's job. */
int rc_overlay_reads_main(void);

/* Ends a rc_overlay_begin_now rebuild. The position is an argument, not shared state. */
void rc_overlay_end_now(int x, int y, int w, int h);
void rc_overlay_rect(int x, int y, int w, int h, uint32_t argb);

/* The same, blended over what is already there according to the top byte. Costs a read per pixel. */
void rc_overlay_blend_rect(int x, int y, int w, int h, uint32_t argb);

/*
 * Draws a controller button as its shape, in a square box `size` on a side. Returns the width consumed.
 * `button` is a HALYARD_PAD_* bit. Circle and cross only: anything else draws nothing.
 */
int rc_overlay_glyph(uint32_t button, int x, int y, int size, uint32_t argb);

/* Direct access for a caller that fills the surface itself. The pitch is in pixels. NULL until
 * rc_overlay_set has succeeded. */
uint32_t *rc_overlay_pixels(int *pitch_px);

/*
 * _text is the proportional font, for words. _num is the monospaced 5x7, for figures that change;
 * prefer _num_right for those. Both return the advance, so a caller chains
 * `x += rc_overlay_text(x, ...)`.
 */
int rc_overlay_text(int x, int y, int scale, uint32_t argb, const char *fmt, ...);
int rc_overlay_num(int x, int y, int scale, uint32_t argb, const char *fmt, ...);

/* Right-aligned: the text ends at x. */
void rc_overlay_text_right(int x, int y, int scale, uint32_t argb, const char *fmt, ...);
void rc_overlay_num_right(int x, int y, int scale, uint32_t argb, const char *fmt, ...);

/* The width rc_overlay_num would occupy, without drawing it. */
int rc_overlay_num_width(int scale, const char *fmt, ...);

/* A sparkline: `n` values drawn as columns left to right, scaled against `max`. A zero value still
 * draws one pixel. */
void rc_overlay_bars(int x, int y, int w, int h, const unsigned *v, unsigned n, unsigned max,
                     uint32_t argb);

void rc_overlay_end(void);

#endif /* RC_OVERLAY_H */
