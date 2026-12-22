/*
 * ripcord-ps3 - running a job on an SPE, and measuring what it costs to ask.
 *
 * The PPU half of the probe; spu/rc_spu_probe.c is the program that runs on the SPE. It measures the
 * cost of handing an SPE one unit of work (DECODE.md section 3 has the result). One thread group, one
 * SPE, one synchronous job: not a job model. rc_spu_yuv.c is the code that keeps SPEs running.
 */
#ifndef RC_SPU_H
#define RC_SPU_H

#include <stddef.h>
#include <stdint.h>

/*
 * Brings up the SPU subsystem and imports the embedded probe image. Returns 1 on success, 0 on failure
 * (not lv2's 0-on-success convention). A second call is a no-op that reports the first call's result.
 */
int rc_spu_init(void);

/*
 * Runs one job on one SPE: copy `size` bytes from `src` to `dst`, then signal completion.
 *
 * `size` must be a multiple of 16 and `src`/`dst` must be 128-byte aligned; neither is checked. A size
 * of 0 measures the overhead alone.
 *
 * On success writes the elapsed time in rc_tick() units to *ticks, measured from just before the thread
 * group starts to the moment the completion flag is observed, so it includes thread start and teardown.
 *
 * Returns 1 on success, 0 on failure. These are filled either way:
 *
 *   *phase       the last progress value the SPE wrote; see spu/rc_spu_phase.h.
 *   *join_cause  lv2's account of how the thread group ended.
 *   *join_status the thread's own exit status.
 *
 * Does not hang: it gives up after a fixed deadline and reports.
 */
int rc_spu_run(const void *src, void *dst, size_t size, uint64_t *ticks,
               uint32_t *phase, uint32_t *heartbeat, uint64_t *spu_args,
               uint32_t *join_cause, uint32_t *join_status);

/* The effective address the SPE is told to signal completion at. For the caller's own report. */
uint64_t rc_spu_done_ea(void);

/* The address of the job block handed to the SPE as its single argument. Also for the report. */
uint64_t rc_spu_job_ea(void);

/*
 * What lv2 made of the embedded image, and what the linker built. Valid after rc_spu_init. For
 * reporting only: PSL1GHT's sysSpuImage declaration does not match what lv2 writes on a 64-bit process,
 * so these values are fragments and must not be relied on.
 */
void rc_spu_image_info(uint32_t *entry, uint32_t *segments, uint32_t *expected_entry);

/* Releases the imported image. Safe whether or not init succeeded. */
void rc_spu_exit(void);

#endif /* RC_SPU_H */
