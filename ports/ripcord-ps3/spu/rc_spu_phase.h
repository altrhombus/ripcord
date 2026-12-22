/*
 * ripcord-ps3 - the values the SPE probe and the PPE both have to agree about.
 *
 * Shared by spu/rc_spu_probe.c (spu-gcc, for the SPE) and source/spu/rc_spu.c (ppu-gcc, for the PPE).
 * It must contain no code and include nothing but stdint.
 *
 * The phase is a progress report written by DMA into a word the PPE polls. On a timeout:
 *
 *   NOTHING   the SPE never ran, or never managed a DMA write. Suspect the image, the thread setup, or
 *             the address handed to it.
 *   ENTERED   the SPE ran, then stalled or died before finishing. Suspect the copy loop, the addresses
 *             it was given, or an MFC alignment fault.
 *   DONE      the job finished.
 */
#ifndef RC_SPU_PHASE_H
#define RC_SPU_PHASE_H

#include <stdint.h>

/* Distinctive values, so a word holding a small integer cannot be mistaken for a report. */
#define RC_SPU_PHASE_NOTHING 0x00000000u
#define RC_SPU_PHASE_ENTERED 0x5350454eu   /* 'SPEN' */
#define RC_SPU_PHASE_DONE    0x53504f4bu   /* 'SPOK' */

/*
 * The heartbeat: a variable in the SPE's local store, written by an ordinary store and read by the PPE
 * with sysSpuThreadReadLocalStorage, so it does not depend on DMA. The Makefile extracts its address
 * from the linked SPU image with spu-nm.
 *
 *   LOADED   the image reached local store but main() never ran. Suspect the entry point, the thread
 *            setup, or the group never being scheduled.
 *   RUNNING  the SPE executed instructions. If the phase is still NOTHING, the SPE stopped at or inside
 *            its first DMA: suspect the address it was handed, or alignment.
 *   PASTDMA  the first transfer completed on the SPE's side. If the PPE still sees no phase, the bytes
 *            went to an address other than the one the PPE is watching.
 *   neither  local store does not contain our program at all. Suspect the import.
 */
#define RC_SPU_HEARTBEAT_LOADED  0x4c4f4144u   /* 'LOAD' - the initialiser in the image */
#define RC_SPU_HEARTBEAT_RUNNING 0x52554e21u   /* 'RUN!' - written by main's first statement */
#define RC_SPU_HEARTBEAT_GOTJOB  0x4a4f4221u   /* 'JOB!' - the job block arrived by DMA */
#define RC_SPU_HEARTBEAT_PASTDMA 0x444d4131u   /* 'DMA1' - the first mfc_put and its wait returned */

/* PPE-side only; the SPE never writes these. UNREAD: not looked at. UNREADABLE: the syscall refused. */
#define RC_SPU_HEARTBEAT_UNREAD     0xffffffffu
#define RC_SPU_HEARTBEAT_UNREADABLE 0xfffffffeu

/*
 * The arguments as the SPE received them, mirrored into local store so the PPE can read them back and
 * compare against what it passed. Four u64s, in main's parameter order.
 */
#define RC_SPU_ARG_COUNT 4

/*
 * The job block. One effective address is passed to the SPE, pointing at this structure in main memory,
 * which the SPE fetches by DMA before doing anything else.
 *
 * The parameters are not passed as thread arguments because lv2 delivered arg3 of
 * sysSpuThreadInitialize as zero on hardware. [X] Whether arg3 is reserved by lv2 or simply not
 * delivered is unknown.
 *
 * 32 bytes. The MFC rejects any transfer whose size is not 0, 1, 2, 4, 8 or a multiple of 16 (IBM's
 * Cell Broadband Engine Programmers Guide), so anything added must keep it a multiple of 16, with
 * explicit padding. Both copies are 128-byte aligned.
 */
typedef struct {
    uint64_t src_ea;
    uint64_t dst_ea;
    uint64_t size;
    uint64_t done_ea;
} rc_spu_job;

#endif /* RC_SPU_PHASE_H */
