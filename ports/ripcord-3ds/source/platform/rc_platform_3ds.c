/*
 * ripcord-3ds - the platform seam, libctru side.
 *
 * What the portable core (libripcord) needs from an OS. ports/libripcord/platform/rc_platform.h holds
 * each function's contract. rc_random_bytes() lives in source/util/rc_random.c.
 */

#include <3ds.h>

#include "platform/rc_platform.h"

#include "rc_platform_3ds.h"

uint64_t rc_time_ms(void)
{
    /* osGetTime() is already milliseconds, and already monotonic for our purposes. */
    return osGetTime();
}

void rc_sleep_ms(uint32_t ms)
{
    /* svcSleepThread takes nanoseconds as s64. */
    svcSleepThread((s64)ms * 1000000LL);
}

uint64_t rc_tick(void)
{
    return svcGetSystemTick();
}

/* 0 until rc_platform_3ds_set_tick_hz is given a measurement. */
static uint64_t s_tick_hz;

void rc_platform_3ds_set_tick_hz(uint64_t hz)
{
    s_tick_hz = hz;
}

uint64_t rc_tick_hz(void)
{
    /* The base ARM11 clock is right only without osSetSpeedupEnable(true), which triples the tick rate. */
    return s_tick_hz != 0 ? s_tick_hz : SYSCLOCK_ARM11;
}
