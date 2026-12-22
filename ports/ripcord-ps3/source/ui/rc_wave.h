/*
 * ripcord-ps3 - the background.
 *
 * A slow, low-contrast wave whose hue follows the month. It owns no buffer, display or frame rate: it
 * fills a rectangle of ARGB the caller allocated.
 */
#ifndef RC_WAVE_H
#define RC_WAVE_H

#include <stdint.h>

/* Reads the clock and picks this month's colour. Call once. */
void rc_wave_open(void);

/* This month's accent, for the rest of the shell to agree with the background. Opaque ARGB. */
uint32_t rc_wave_accent(void);

/* The month's name, for the log. */
const char *rc_wave_month(void);

/*
 * Fills `w` x `h` pixels at `dst`, stepping `stride_px` pixels a row, with the wave as it stands at
 * `ms` milliseconds. Writes every pixel.
 */
void rc_wave_draw(uint32_t *dst, int w, int h, int stride_px, uint64_t ms);

/*
 * The same picture, a row at a time, for a caller that composites over each row.
 *
 * Call rc_wave_begin first, once a frame. rc_wave_row then expands one row into `dst`. `y` is a row of
 * the full-size picture, and rows may be asked for in any order.
 */
void rc_wave_begin(int w, int h, uint64_t ms);
void rc_wave_row(uint32_t *dst, int w, int y);

/*
 * The small buffer itself, for a caller that expands it on an SPE. Valid only between rc_wave_begin and
 * the next one; NULL before the first. It is 128-byte aligned with a row stride that is a multiple of
 * 16, as the MFC requires.
 *
 * The motes are not in it: a caller expanding the buffer itself adds them afterwards with
 * rc_wave_motes_row. rc_wave_row does both.
 */
const uint32_t *rc_wave_small(int *w, int *h, int *stride_px);
void rc_wave_motes_row(uint32_t *dst, int w, int y);

/* Test only. Forces the month (tests/wave_test.c); a negative value hands it back to the clock. */
void rc_wave_test_set_month(int month);

/* How long the last fill took, for the shell's report of what a frame costs. */
unsigned rc_wave_last_us(void);

#endif /* RC_WAVE_H */
