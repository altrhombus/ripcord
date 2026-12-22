/* See rc_thermal.h. */
#include "rc_thermal.h"

#include <ppu-lv2.h>
#include <stddef.h>
#include <stdint.h>

/* The temperature syscall. PSL1GHT has no wrapper for it, so it goes through the raw lv2syscall2 macro. */
#define RC_SYSCALL_GET_TEMPERATURE 383

/*
 * The lv2syscall macros declare the argument registers, so they must open a function and cannot appear
 * in an expression. The result comes back in p1, which return_to_user_prog names.
 */
LV2_SYSCALL rc_sys_get_temperature(u64 device, u64 word_ea)
{
    lv2syscall2(RC_SYSCALL_GET_TEMPERATURE, device, word_ea);
    return_to_user_prog(s32);
}

int rc_thermal_read(unsigned device, unsigned *celsius_x10, unsigned *raw)
{
    unsigned int word = 0u;
    int rc;

    if (celsius_x10 == NULL || raw == NULL)
        return 0;

    rc = (int)rc_sys_get_temperature((u64)device, (u64)(uintptr_t)&word);
    if (rc != 0)
        return 0;

    /*
     * 8.8 fixed point in the top half. The multiply comes before the shift so the fraction survives:
     * 0x3FC3 * 10 / 256 is 638, not 630. A reading outside 0..127 C is refused, not reported.
     */
    *raw = word;
    *celsius_x10 = (((word >> 16) & 0xffffu) * 10u) / 256u;
    if (*celsius_x10 > 1270u)
        return 0;
    return 1;
}

void rc_thermal_reset(rc_thermal_record *rec)
{
    unsigned i;
    unsigned char *p;

    if (rec == NULL)
        return;
    p = (unsigned char *)rec;
    for (i = 0u; i < sizeof(*rec); i++)
        p[i] = 0u;
}

static void note(unsigned value, unsigned *first, unsigned *last, unsigned samples)
{
    if (samples == 0u)
        *first = value;
    *last = value;
}

void rc_thermal_sample(rc_thermal_record *rec)
{
    unsigned cell_c = 0u, rsx_c = 0u, cell_raw = 0u, rsx_raw = 0u;

    if (rec == NULL)
        return;
    if (!rc_thermal_read(RC_THERMAL_CELL, &cell_c, &cell_raw))
        return;
    if (!rc_thermal_read(RC_THERMAL_RSX, &rsx_c, &rsx_raw))
        return;

    note(cell_c, &rec->cell_first, &rec->cell_last, rec->samples);
    note(rsx_c, &rec->rsx_first, &rec->rsx_last, rec->samples);
    rec->cell_raw_last = cell_raw;
    rec->rsx_raw_last = rsx_raw;
    rec->samples++;
    rec->available = 1;
}
