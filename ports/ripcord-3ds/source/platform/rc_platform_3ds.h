/*
 * ripcord-3ds - what the platform seam takes from this port, beyond rc_platform.h.
 */

#ifndef RC_PLATFORM_3DS_H
#define RC_PLATFORM_3DS_H

#include <stdint.h>

/*
 * Sets what rc_tick_hz() reports, in ticks per second. rc_profile_calibrate() calls it with the measured
 * rate; until then rc_tick_hz() reports the base ARM11 clock, which is wrong under speed-up.
 */
void rc_platform_3ds_set_tick_hz(uint64_t hz);

#endif
