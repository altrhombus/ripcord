/*
 * ripcord-ps3 - the job block for SPE colour conversion, shared by both halves.
 *
 * Like rc_spu_phase.h, it must contain no code and include nothing but stdint, so both toolchains can
 * compile it.
 */
#ifndef RC_SPU_YUV_JOB_H
#define RC_SPU_YUV_JOB_H

#include <stdint.h>

/* How many rows one SPE converts per DMA round trip. Two, because 4:2:0 chroma is shared by a row
 * pair. */
#define RC_SPU_YUV_ROWS_PER_PASS 2u

/* The widest source a line buffer is sized for. The PPE refuses anything wider. */
#define RC_SPU_YUV_MAX_WIDTH 1920u

/* The widest output. */
#define RC_SPU_YUV_MAX_DST_WIDTH 1920u

/*
 * One strip of one picture. The strip is described in output rows, and the planes are given at row
 * zero, not pre-offset: the SPE computes the source row for each output row.
 *
 * 96 bytes. The MFC requires a transfer size of 1, 2, 4, 8 or a multiple of 16 (IBM's Cell Broadband
 * Engine Programmers Guide), so anything added must keep it a multiple of 16, with explicit padding.
 */
typedef struct {
    uint64_t y_ea;           /* luma plane at row 0                                          */
    uint64_t u_ea;           /* chroma planes at row 0                                       */
    uint64_t v_ea;
    uint64_t dst_ea;         /* first output pixel of this strip, inside the display buffer   */
    uint64_t done_ea;        /* where to write the sequence when the strip is finished        */
    uint32_t y_stride;
    uint32_t uv_stride;
    uint32_t dst_stride;     /* bytes per output line - the display pitch, not width * 4      */
    uint32_t src_width;
    uint32_t src_height;
    uint32_t dst_width;
    uint32_t dst_height;     /* of the whole output rect, not this strip - the vertical map
                              * is computed against the full picture or the strips will not
                              * join up                                                      */
    uint32_t first_dst_row;  /* this strip's first row within that rect                       */
    uint32_t dst_rows;       /* rows in this strip                                            */
    uint32_t sequence;

    /*
     * 1 when y_ea points at a packed 32-bit RGB picture (the decoder's VDEC_PICFMT_ARGB32) instead of
     * three planes. The source row is then DMA'd straight into the line buffer and the colour
     * conversion is skipped. The decoder's 0xAARRGGBB matches the 0x00RRGGBB written here; the display
     * ignores the alpha byte.
     */
    uint32_t source_argb;

    /*
     * 0 nearest (the default), 1 interpolate along the row only, 2 interpolate in both directions.
     * Only the packed-RGB path honours it. Mode 2 does not fit a 60 fps frame budget.
     */
    uint32_t bilinear;
    uint32_t pad[2];         /* keeps this a multiple of 16, which the MFC requires */
} rc_spu_yuv_job;

/*
 * Compile-time check of the multiple-of-16 rule. A transfer of any other size can hang on this
 * hardware instead of failing.
 */
typedef char rc_spu_yuv_job_size_is_a_multiple_of_16[(sizeof(rc_spu_yuv_job) % 16u) == 0u ? 1 : -1];

#endif /* RC_SPU_YUV_JOB_H */
