/*
 * ripcord-ps3 - the console's own typeface, for the overlay.
 *
 * Opens one of the firmware's TrueType faces from /dev_flash/data/font at run time (Rodin Regular
 * first) and parses it with the FreeType portlib. Nothing is redistributed: the file stays on the
 * console.
 *
 * The face can fail to load, so callers keep the hand-drawn font as the fallback.
 *
 * A glyph comes back as 8-bit coverage, which the caller composites in its own colour. Blending reads
 * the destination, so the destination should be in main memory, not RSX memory.
 */
#ifndef RC_SYSFONT_H
#define RC_SYSFONT_H

#include <stdint.h>

/*
 * Brings up the system font and renders its atlas at the three sizes the caller will use. Returns 0 if
 * anything refused, and the caller must then use its own font; rc_sysfont_status() names the step.
 */
int rc_sysfont_open(float body_px, float heading_px, float display_px);

/* One of: "not tried", "ready", or the step that failed with its error code. Never NULL. */
const char *rc_sysfont_status(void);

/* The distance from the top of a line to the baseline, in pixels. */
int rc_sysfont_ascent(void);

/* The height of a capital, in pixels. Centre a label on this, not on the ascent. */
int rc_sysfont_cap_height(void);

/* Changes the em size. The ascent moves with it, so re-read it after calling this. */
void rc_sysfont_set_size(float pixels);

/* 1 = draw digits in a fixed cell the width of the widest digit, centred, so a changing number keeps
 * its width. */
void rc_sysfont_set_tabular(int on);

/*
 * Renders `text` into an 8-bit coverage buffer, left edge at x, baseline at `baseline`. Returns the
 * advance in pixels. Pass a NULL buffer to measure without drawing.
 */
int rc_sysfont_render(unsigned char *cov, int cov_w, int cov_h, int x, int baseline, const char *text);

#endif /* RC_SYSFONT_H */
