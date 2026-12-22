/*
 * ripcord-3ds - a stage timer, and a probe for which CPU cores this port may use.
 *
 * Timing reads svcGetSystemTick, which is cheap enough to call per packet. Its rate is not the libctru
 * constant: osSetSpeedupEnable(true) triples the ARM11 clock and the tick with it, so every reported
 * figure is 3x too large without rc_profile_calibrate.
 *
 * The core probe tries each core, because what a .3dsx gets depends on the application that hosts it:
 * core 0 is always available, core 1 needs APT_SetAppCpuTimeLimit, and core 2 is New 3DS only and needs
 * exheader kernel flag 0x2000. The answer decides whether the frame scale can run off the receive
 * thread (rc_mvd_start_scale_thread).
 *
 * A constraint on further threading: fec_reed_solomon_recover_source keeps 8 KB of static scratch, so
 * two threads must not recover at once.
 */
#ifndef RC_PROFILE_H
#define RC_PROFILE_H

#include <stddef.h>
#include <stdint.h>

/* The stages timed separately. */
typedef enum {
    RC_STAGE_GMAC_VERIFY = 0, /* per A/V packet: the 4-byte tag over the whole packet */
    RC_STAGE_DEMUX,           /* per A/V packet: decrypt + framing + reassembly + FEC */
    RC_STAGE_MVD_FEED,        /* per NAL unit: mvdstdProcessVideoFrame */
    RC_STAGE_MVD_RENDER,      /* per frame: mvdstdRenderVideoFrame */
    RC_STAGE_SCALE,           /* per frame: the ARM11 resample into the framebuffer */
    RC_STAGE_COUNT
} rc_stage;

typedef struct {
    uint64_t ticks[RC_STAGE_COUNT];
    uint32_t calls[RC_STAGE_COUNT];
    uint64_t inner;  /* running total of stages that nest inside another - see rc_profile_stop_nested */
} rc_profile;

/* Measures the real tick rate against a known sleep. Call once, after osSetSpeedupEnable. */
void rc_profile_calibrate(void);

/* Whether the scale runs on a spare core. Decides if its cost belongs to the receive core's total. */
void rc_profile_set_scale_threaded(int threaded);

void rc_profile_reset(rc_profile *p);

/* Returns the current tick, to be passed to rc_profile_stop. Cheap enough to call per packet. */
uint64_t rc_profile_start(void);
void rc_profile_stop(rc_profile *p, rc_stage stage, uint64_t started);

/*
 * For a stage that contains other timed stages: stream_demux_ingest invokes the video-frame callback
 * synchronously, so MVD feed and render both run inside the demux timer. Capture p->inner before the
 * call and pass it here; the nested time is subtracted so every row is exclusive.
 */
void rc_profile_stop_nested(rc_profile *p, rc_stage stage, uint64_t started, uint64_t inner_at_start);

/* Logs a table: total ms, call count, and microseconds per call for each stage. */
void rc_profile_report(const rc_profile *p, unsigned window_ms);

/*
 * Reports which cores threadCreate accepts, by trying each one. Logs the result; returns a bitmask of
 * usable cores (bit N = core N).
 */
unsigned rc_profile_probe_cores(void);

#endif /* RC_PROFILE_H */
