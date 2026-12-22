/*
 * libripcord - the platform seam.
 *
 * Everything the portable core asks of an operating system: a monotonic clock, a sleep, a
 * high-resolution tick with its rate, and a CSPRNG (five functions), plus the BSD socket calls the core
 * makes directly (see the socket section below). Anything only one port needs belongs in that port's own
 * tree, reached through a callback the port installs.
 *
 * Implementations:
 *   ports/ripcord-3ds/source/platform/rc_platform_3ds.c    libctru; rc_random_bytes is in
 *                                                          ports/ripcord-3ds/source/util/rc_random.c
 *   ports/ripcord-ps3/source/platform/rc_platform_ps3.c    PSL1GHT; rc_random_bytes is in
 *                                                          ports/ripcord-ps3/source/platform/rc_random_ps3.c
 *   ports/libripcord/tests/rc_platform_host.c                    host C, for the tests; no rc_random_bytes
 *
 * No Vita implementation is in this tree.
 */

#ifndef RC_PLATFORM_H
#define RC_PLATFORM_H

#include <stddef.h>
#include <stdint.h>

/*
 * Monotonic milliseconds, for every timeout and retransmit deadline in the core. The epoch is
 * unspecified: only differences are meaningful. It must never go backwards.
 */
uint64_t rc_time_ms(void);

/* Sleeps for `ms` milliseconds. */
void rc_sleep_ms(uint32_t ms);

/*
 * A high-resolution tick, for profiling and for values that need to differ between runs. rc_tick_hz()
 * reports the tick rate.
 *
 * Not a randomness source. Cryptographic material comes from rc_random_bytes().
 */
uint64_t rc_tick(void);
uint64_t rc_tick_hz(void);

/*
 * CSPRNG. Returns 1 on success, 0 on failure. An implementation must never cover a failure with a
 * fallback PRNG: key material depends on this.
 *
 * rc_random_rng_callback() in util/rc_random.h uses the opposite convention (0 on success, as mbedtls's
 * f_rng does). Only that adaptor may.
 */
int rc_random_bytes(uint8_t *out, size_t length);

/*
 * Sockets: there is no socket seam.
 *
 * The core makes plain BSD calls (socket/bind/connect/send/recv/sendto/recvfrom/setsockopt/getsockopt/
 * getsockname/select/close) and includes the BSD headers directly. libctru's SOC service on the 3DS
 * exposes those names, and vitasdk ships POSIX headers that compile and link against -lSceNet_stub.
 *
 * inet_aton() exists on both. On a Linux host it needs _DEFAULT_SOURCE.
 *
 * Not established, or per platform:
 *
 *   - [X] Whether sceNetInit()'s memory pool must be brought up before the POSIX names work on the
 *     Vita. Bring-up is each port's own job (rc_soc.c on 3DS), not this seam's.
 *   - bind() to port 0: the 3DS SOC service rejects it; the PS3 accepts it.
 *     [X] The Vita: no documentation was found either way, and no device has answered.
 */

#endif /* RC_PLATFORM_H */
