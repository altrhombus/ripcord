#include "rc_soc.h"

#include <malloc.h>
#include <stdlib.h>

static u32 *s_soc_buffer = NULL;

int rc_soc_init(void)
{
    if (s_soc_buffer != NULL)
        return 0;

    /* memalign, not malloc: socInit requires 0x1000 alignment. A misaligned buffer links and boots,
     * and only drops packets under load. */
    s_soc_buffer = (u32 *)memalign(0x1000, RC_SOC_BUFFER_SIZE);
    if (s_soc_buffer == NULL)
        return -1;

    Result rc = socInit(s_soc_buffer, RC_SOC_BUFFER_SIZE);
    if (R_FAILED(rc)) {
        free(s_soc_buffer);
        s_soc_buffer = NULL;
        return (int)rc;
    }
    return 0;
}

void rc_soc_exit(void)
{
    if (s_soc_buffer == NULL)
        return;

    socExit();
    free(s_soc_buffer);
    s_soc_buffer = NULL;
}

struct in_addr rc_soc_local_address(void)
{
    struct in_addr addr;
    addr.s_addr = (in_addr_t)gethostid();
    return addr;
}
