/*
 * ripcord-3ds - libctru SOC service lifecycle.
 *
 * The BSD socket calls (socket, bind, recvfrom, ...) work only once libctru's SOC service is up, and
 * bringing it up needs a buffer for the sockets stack's own bookkeeping. An undersized or misaligned
 * buffer shows up as packet drops during the busiest bursts (SETUP.md). No protocol knowledge here.
 */
#ifndef RC_SOC_H
#define RC_SOC_H

#include <3ds.h>
#include <netinet/in.h>

/* 1 MiB, 0x1000-aligned: the devkitPro-documented minimum for more than a single trivial connection.
 * rc_soc_init() owns the allocation; callers never see the pointer. */
#define RC_SOC_BUFFER_SIZE 0x100000

/* Bring up the SOC service. Returns 0 on success, or a negative libctru result code. Call after
 * gfxInitDefault() succeeds and before any BSD socket call. Idempotent - a second call while already
 * initialised is a no-op that returns 0. */
int rc_soc_init(void);

/* Tear down the SOC service and free its buffer. Safe to call even if rc_soc_init() failed partway, or
 * was never called at all. */
void rc_soc_exit(void);

/* The console's own IPv4 address (from gethostid()), suitable for inet_ntoa(). Only meaningful after
 * rc_soc_init() has succeeded. */
struct in_addr rc_soc_local_address(void);

#endif /* RC_SOC_H */
