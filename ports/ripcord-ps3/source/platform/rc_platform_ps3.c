/*
 * ripcord-ps3 - the platform seam, PSL1GHT side. See ports/libripcord/platform/rc_platform.h for what
 * each function promises.
 *
 * rc_time_ms() and rc_tick() read the PowerPC time base with `mftb`. rc_time_ms() must never go
 * backwards, so it is derived from the time base and not from the wall clock, which the user's date
 * setting and the internet time sync both step.
 */

#include <stdint.h>

#include <sys/systime.h>
#include <sysutil/sysutil.h>

#include "platform/rc_platform.h"

#include "rc_log.h"
#include "rc_platform_ps3.h"

/*
 * The expected time base frequency: 79,800,000 Hz, 3.2 GHz divided by 40. The live figure comes from
 * sysGetTimebaseFrequency(), syscall 147, declared in <sys/systime.h>. This constant is the fallback
 * if that returns something unusable, and the figure source/app/main.c cross-checks the kernel's
 * answer against. A wrong frequency scales every timeout in the core.
 *
 * [X] The syscall number and the unit are the SDK's, not ours.
 */
#define RC_PS3_TIMEBASE_HZ_EXPECTED 79800000ULL

/* Cached: rc_time_ms() calls this on every timeout check. Not thread-safe, and a race only repeats the
 * same syscall and stores the same answer. */
static uint64_t rc_ps3_timebase_hz(void)
{
    static uint64_t cached;

    if (cached == 0ULL) {
        uint64_t hz = sysGetTimebaseFrequency();

        /* Under 1 kHz is a failed call, and rc_time_ms() divides by hz/1000, so fall back. Any other
         * figure is believed, including one that disagrees with the expected value. */
        cached = (hz >= 1000ULL) ? hz : RC_PS3_TIMEBASE_HZ_EXPECTED;
    }
    return cached;
}

/*
 * The time base. On 64-bit PowerPC `mftb` yields the whole 64-bit counter in one move. At 79.8 MHz it
 * wraps after roughly seven thousand years, so there is no wrap handling.
 */
static inline uint64_t rc_ps3_timebase(void)
{
    uint64_t tb;
    __asm__ __volatile__("mftb %0" : "=r"(tb));
    return tb;
}

uint64_t rc_time_ms(void)
{
    /* Milliseconds since power-on. Only differences are meaningful. */
    return rc_ps3_timebase() / (rc_ps3_timebase_hz() / 1000ULL);
}

void rc_sleep_ms(uint32_t ms)
{
    /* [X] sysUsleep() takes microseconds. main.c checks the unit by timing a known interval against
     * lv2's own frequency. The lv2 call beneath it is sys_timer_usleep, same units. */
    sysUsleep(ms * 1000u);
}

uint64_t rc_tick(void)
{
    return rc_ps3_timebase();
}

uint64_t rc_tick_hz(void)
{
    return rc_ps3_timebase_hz();
}

uint64_t rc_ps3_timebase_hz_expected(void)
{
    /* Not part of the seam. See rc_platform_ps3.h. */
    return RC_PS3_TIMEBASE_HZ_EXPECTED;
}

/* rc_random_bytes() is in source/platform/rc_random_ps3.c, with the two things about the call that
 * are still [X]. */

/* The XMB-quit watch. See rc_platform_ps3.h. */

static volatile int s_exit_requested;

static void ps3_sysutil_event(u64 status, u64 param, void *user)
{
    (void)param;
    (void)user;
    if (status == SYSUTIL_EXIT_GAME)
        s_exit_requested = 1;
}

void rc_ps3_exit_watch(void)
{
    s32 rc = sysUtilRegisterCallback(SYSUTIL_EVENT_SLOT1, ps3_sysutil_event, NULL);

    /* Reported, not fatal: the program still runs, and an XMB quit then force-terminates it. */
    if (rc != 0)
        rc_log("plat:  sysUtilRegisterCallback refused (0x%08X) - an XMB quit will not be clean\n",
               (unsigned)rc);
}

int rc_ps3_exit_requested(void)
{
    return s_exit_requested;
}
