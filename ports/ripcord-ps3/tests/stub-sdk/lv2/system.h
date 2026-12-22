/*
 * A stand-in for PSL1GHT's <lv2/system.h>, for host builds only. Not a copy of it: it declares only the
 * interface rc_random_ps3.c consumes, one function and one constant. tests/random_test.c defines
 * sysGetRandomNumber itself. A real PS3 build does not have this directory on the include path; see
 * tests/Makefile.
 *
 * The values below must match the SDK's. RANDOM_NUMBER_MAX_SIZE is 4096 there.
 */
#ifndef RC_TEST_STUB_LV2_SYSTEM_H
#define RC_TEST_STUB_LV2_SYSTEM_H

#include <stdint.h>

typedef uint32_t u32;
typedef uint64_t u64;

#define RANDOM_NUMBER_MAX_SIZE (4096)

u32 sysGetRandomNumber(void *addr, u64 size);

#endif /* RC_TEST_STUB_LV2_SYSTEM_H */
