/*
 * ripcord-ps3 - the SPU side of the SPE probe.
 *
 * This runs on an SPE, not on the PPE: built with spu-gcc, no access to main memory except by DMA, and
 * 256 KB of local store for code, data and stack together. Nothing in libripcord can be included here
 * and nothing here may call into the PPU side.
 *
 * It copies `size` bytes from one main-memory address to another, 16 KB at a time, then writes a flag
 * the PPE is watching, so the cost of handing an SPE a job can be measured. Single-buffered: issue a
 * get, wait, issue a put, wait.
 *
 * 16 KB is the limit of a single MFC transfer. Both effective addresses and the local-store buffer must
 * share 16-byte alignment, and sizes must be a multiple of 16. The PPU side guarantees that.
 */
#include <spu_intrinsics.h>
#include <spu_mfcio.h>

#include <sys/spu_thread.h>

#include "rc_spu_phase.h"

#define TAG 1

/* The MFC's maximum single transfer. */
#define RC_SPU_CHUNK 16384

/* In local store. 16 KB of the 256 KB budget. */
static unsigned char ls_buffer[RC_SPU_CHUNK] __attribute__((aligned(128)));

/* In local store, read from outside by the PPE. Not static: the Makefile finds its address with spu-nm
 * after linking. See rc_spu_phase.h for its values. */
volatile uint32_t g_rc_spu_heartbeat = RC_SPU_HEARTBEAT_LOADED;

/* The four effective addresses main() was handed, mirrored where the PPE can read them. Aligned for the
 * PPE's 8-byte local-store reads. */
volatile uint64_t g_rc_spu_args[RC_SPU_ARG_COUNT] __attribute__((aligned(16)));

static void wait_for_dma(void)
{
    mfc_write_tag_mask(1u << TAG);
    (void)spu_mfcstat(MFC_TAG_UPDATE_ALL);
}

/* The job block, fetched into local store. 128-byte aligned for the MFC. */
static rc_spu_job job __attribute__((aligned(128)));

/*
 * One argument, the address of the job block: lv2 delivers arg3 as zero (see rc_spu_phase.h). The block
 * holds effective addresses in the PPE's address space.
 *
 * A size of zero is legitimate and measures pure overhead: the loop does not run and the flag is still
 * written.
 */
int main(uint64_t job_ea, uint64_t unused1, uint64_t unused2, uint64_t unused3)
{
    uint64_t moved = 0u;
    uint64_t src_ea, dst_ea, size, done_ea;

    (void)unused1;
    (void)unused2;
    (void)unused3;

    /* Aligned because the MFC requires it of a 4-byte transfer's source as well as its destination. */
    uint32_t phase __attribute__((aligned(16))) = RC_SPU_PHASE_ENTERED;

    /* First, and it touches nothing but local store: if the PPE reads RUNNING here, the SPE executed
     * code. Kept ahead of the DMA below. */
    g_rc_spu_heartbeat = RC_SPU_HEARTBEAT_RUNNING;

    /* The address we were given. */
    g_rc_spu_args[0] = job_ea;

    /* Fetch the job. This is the first DMA the program performs. */
    mfc_get(&job, job_ea, (uint32_t)sizeof(job), TAG, 0, 0);
    wait_for_dma();

    g_rc_spu_heartbeat = RC_SPU_HEARTBEAT_GOTJOB;

    src_ea  = job.src_ea;
    dst_ea  = job.dst_ea;
    size    = job.size;
    done_ea = job.done_ea;

    /* Mirrored so the PPE can confirm the block survived the round trip. */
    g_rc_spu_args[1] = src_ea;
    g_rc_spu_args[2] = size;
    g_rc_spu_args[3] = done_ea;

    /*
     * A progress marker, written before any work. If the SPE does not finish, nothing at all on the PPE
     * means it never got here, and ENTERED means it ran and then died or stalled in the copy.
     */
    mfc_put(&phase, done_ea, 4u, TAG, 0, 0);
    wait_for_dma();

    /* If the PPE reads this, the transfer above returned. An MFC fault stops the SPE. */
    g_rc_spu_heartbeat = RC_SPU_HEARTBEAT_PASTDMA;

    while (moved < size) {
        uint64_t remaining = size - moved;
        uint32_t n = (remaining > (uint64_t)RC_SPU_CHUNK)
                     ? (uint32_t)RC_SPU_CHUNK
                     : (uint32_t)remaining;

        mfc_get(ls_buffer, src_ea + moved, n, TAG, 0, 0);
        wait_for_dma();
        mfc_put(ls_buffer, dst_ea + moved, n, TAG, 0, 0);
        wait_for_dma();

        moved += n;
    }

    /*
     * The completion signal must be the last thing. The wait above is what orders it after the copy:
     * MFC transfers are not ordered against each other without it.
     */
    phase = RC_SPU_PHASE_DONE;
    mfc_put(&phase, done_ea, 4u, TAG, 0, 0);
    wait_for_dma();

    spu_thread_exit(0);
    return 0;
}
