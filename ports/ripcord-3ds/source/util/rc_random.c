/* See rc_random.h for why this hard-fails instead of degrading. */

#include "util/rc_random.h"

#include <string.h>

#ifdef __3DS__

#include <3ds.h>

static int s_ready;

int rc_random_init(void)
{
    if (s_ready)
        return 1;
    if (R_FAILED(psInit()))
        return 0;
    s_ready = 1;
    return 1;
}

void rc_random_exit(void)
{
    if (s_ready) {
        psExit();
        s_ready = 0;
    }
}

int rc_random_bytes(uint8_t *out, size_t length)
{
    if (out == NULL)
        return 0;
    if (length == 0)
        return 1;

    /* Zero first, so every failure path below leaves an obviously wrong buffer. */
    memset(out, 0, length);

    if (!s_ready)
        return 0;
    if (R_FAILED(PS_GenerateRandomBytes(out, length))) {
        memset(out, 0, length);
        return 0;
    }
    return 1;
}

#else /* !__3DS__ */

/*
 * Outside __3DS__ there is no entropy source (see the header): rc_random_init returns 0, and
 * rc_random_bytes zeroes the buffer and returns 0.
 */

int rc_random_init(void)
{
    return 0;
}

void rc_random_exit(void)
{
}

int rc_random_bytes(uint8_t *out, size_t length)
{
    if (out != NULL && length != 0)
        memset(out, 0, length);
    return 0;
}

#endif /* __3DS__ */

int rc_random_rng_callback(void *ctx, uint8_t *out, size_t length)
{
    (void)ctx;
    /* Inverted on purpose: mbedtls treats 0 as success. */
    return rc_random_bytes(out, length) ? 0 : -1;
}
