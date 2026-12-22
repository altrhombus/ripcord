/*
 * ripcord-ps3 - the random-bytes seam. ports/libripcord/util/rc_random.h holds the contract: two callers
 * need real entropy (the 16-byte handshakeKey that authenticates the ECDH exchange, and the ephemeral
 * ECDH private scalar), and neither shows a symptom when it does not get it.
 *
 * sysGetRandomNumber(void *addr, u64 size) is declared in <lv2/system.h> and defined in liblv2.a. One
 * call is capped at RANDOM_NUMBER_MAX_SIZE, 4096 bytes. It is a PRX stub that resolves against
 * `sysPrxForUser`, the always-resident user library, so no sysModuleLoad() is needed first.
 *
 *   [X] The return convention. The declared type is u32, and zero-is-success is inferred from the other
 *       lv2-family calls in this SDK, not documented.
 *   [X] Alignment. The header says `void *addr` and nothing about its alignment, so rc_random_init()
 *       probes with an odd address.
 */

#include "util/rc_random.h"

#include <string.h>

#include <lv2/system.h>

/* Set once rc_random_init() has seen the generator produce bytes. No bytes are handed out before then. */
static int s_ready;

/* One draw: the thin wrapper over the SDK call. Returns 1 on success. */
static int rc_ps3_draw(uint8_t *out, size_t length)
{
    /* The cap is enforced here as well, so no caller can get a silently short fill. */
    if (length == 0u || length > (size_t)RANDOM_NUMBER_MAX_SIZE)
        return 0;

    return sysGetRandomNumber(out, (u64)length) == 0u;
}

int rc_random_init(void)
{
    /* 40 bytes so that a 32-byte draw at offset 1 fits. The odd address is the alignment probe: see the
     * note at the top. */
    uint8_t probe[40];
    uint8_t *unaligned = probe + 1;
    const size_t draw = 32u;
    size_t i;

    if (s_ready)
        return 1;

    memset(probe, 0, sizeof(probe));

    if (!rc_ps3_draw(unaligned, draw))
        return 0;

    /*
     * A liveness check only. It catches a call that reports success and writes nothing, leaving the
     * zeros memset put there. Anything that is not all zeros is accepted.
     */
    for (i = 0u; i < draw; i++) {
        if (unaligned[i] != 0u) {
            s_ready = 1;
            break;
        }
    }

    /* Clear the drawn bytes off the stack. */
    memset(probe, 0, sizeof(probe));

    return s_ready;
}

void rc_random_exit(void)
{
    /* Nothing to tear down: sysPrxForUser is always resident. */
    s_ready = 0;
}

int rc_random_bytes(uint8_t *out, size_t length)
{
    size_t done = 0u;

    if (out == NULL)
        return 0;
    if (length == 0u)
        return 1;

    /* Zero first, so every failure path below leaves an obviously wrong buffer. */
    memset(out, 0, length);

    if (!s_ready)
        return 0;

    /* Chunked because of the 4096-byte cap. */
    while (done < length) {
        size_t chunk = length - done;

        if (chunk > (size_t)RANDOM_NUMBER_MAX_SIZE)
            chunk = (size_t)RANDOM_NUMBER_MAX_SIZE;

        if (!rc_ps3_draw(out + done, chunk)) {
            /* A partial fill leaves good entropy in front and stale bytes behind. Discard all of it. */
            memset(out, 0, length);
            return 0;
        }
        done += chunk;
    }

    return 1;
}

int rc_random_rng_callback(void *ctx, uint8_t *out, size_t length)
{
    (void)ctx;
    /* Inverted on purpose: mbedtls treats 0 as success. */

    return rc_random_bytes(out, length) ? 0 : -1;
}
