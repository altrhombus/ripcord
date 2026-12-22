/*
 * ripcord-ps3 - PS3-only facts for PS3-only programs.
 *
 * The platform-specific side of ports/libripcord/platform/rc_platform.h. Nothing in libripcord may
 * include it.
 */
#ifndef RC_PLATFORM_PS3_H
#define RC_PLATFORM_PS3_H

#include <stdint.h>

/*
 * The PPE time base frequency this port expects, 3.2 GHz over 40. rc_tick_hz() reports what lv2 says.
 * If they disagree, lv2 is right and this figure is the one to correct.
 */
uint64_t rc_ps3_timebase_hz_expected(void);

/*
 * The XMB's Quit does not kill the process: lv2 raises SYSUTIL_EXIT_GAME and force-terminates a
 * program that does not leave by itself.
 *
 * rc_ps3_exit_watch registers the handler; call it once at start-up. Every loop that calls
 * sysUtilCheckCallback should test rc_ps3_exit_requested and unwind to main()'s ordinary teardown.
 * The handler does not use SYSUTIL_EVENT_SLOT0, which the on-screen keyboard takes.
 */
void rc_ps3_exit_watch(void);
int  rc_ps3_exit_requested(void);

#endif /* RC_PLATFORM_PS3_H */
