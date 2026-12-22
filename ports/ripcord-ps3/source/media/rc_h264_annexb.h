/*
 * ripcord-ps3 - Annex-B splitting and access-unit / picture-boundary tracking.
 *
 * `rc_h264_annexb` walks a byte buffer and yields NAL units. `rc_h264_au` takes those units, absorbs the
 * parameter sets, parses the slice headers, and reports where one picture ends and the next begins
 * (ITU-T H.264 sec 7.4.1.2.3, 7.4.1.2.4). Boundaries come from the slice headers, not from the stream
 * framing's frame index (docs/protocol/ps5-av-stream.md).
 *
 * Zero copy: a NAL unit is a pointer into the caller's buffer and a length. The buffer must outlive the
 * iteration, and must not be one another thread is still writing into.
 *
 * Zero bytes between the end of one NAL and the next start code are not part of the unit. A unit left
 * empty once they are removed is skipped and counted in `empty_units`.
 *
 * An access unit can start before its picture does: a delimiter, parameter sets and SEI precede the
 * first slice. `begins_access_unit` marks the first NAL of the unit whatever its type; `begins_picture`
 * marks the slice that starts the primary coded picture.
 */

#ifndef RC_H264_ANNEXB_H
#define RC_H264_ANNEXB_H

#include "rc_h264_params.h"

#include <stddef.h>
#include <stdint.h>

/*
 * The full id ranges of the standard: sps_id is 0..31 and pps_id is 0..255 (sec 7.4.2). This makes an
 * rc_h264_au around twenty kilobytes: put it in static or heap storage, not on a thread stack.
 */
#define RC_H264_MAX_SPS 32u
#define RC_H264_MAX_PPS 256u

/* A NAL unit located in the caller's buffer. `start` points at the header byte; `payload` at the byte
 * after it, which is what every parser in rc_h264_params.h expects. */
typedef struct {
    const uint8_t *start;
    size_t size;              /* header byte + RBSP, trailing zeros already removed */
    const uint8_t *payload;   /* start + 1 */
    size_t payload_size;      /* size - 1 */
    unsigned type;            /* nal_unit_type - one of RC_H264_NAL_* */
    unsigned ref_idc;         /* nal_ref_idc */
    int forbidden_zero;       /* sec 7.4.1 says this bit shall be zero, so a set bit is corruption */
} rc_h264_nal;

typedef struct {
    const uint8_t *data;
    size_t size;
    size_t pos;
    uint32_t empty_units;     /* start codes with nothing between them - a damage signal, not an error */
} rc_h264_annexb;

void rc_h264_annexb_init(rc_h264_annexb *it, const uint8_t *data, size_t size);

/* Yields the next NAL unit. Returns 1 and fills `out`, or 0 once the buffer is exhausted. Bytes before
 * the first start code are skipped, and both start-code forms are accepted. */
int rc_h264_annexb_next(rc_h264_annexb *it, rc_h264_nal *out);

typedef enum {
    RC_H264_AU_ERROR = 0,     /* malformed, or a refusal - see below */
    RC_H264_AU_NEED_PARAMS,   /* well-formed slice naming a parameter set not yet seen */
    RC_H264_AU_NON_VCL,       /* a parameter set was absorbed, or a NAL with no picture in it */
    RC_H264_AU_SLICE          /* a coded slice; `out` says whether it opened a picture */
} rc_h264_au_result;

typedef struct {
    int begins_access_unit;   /* first NAL of a new access unit, whatever its type */
    int begins_picture;       /* slices only: starts a new primary coded picture (sec 7.4.1.2.4) */
    rc_h264_slice_header slice;
    const rc_h264_sps *sps;   /* the parameter sets in force, pointing into the tracker's tables */
    const rc_h264_pps *pps;
} rc_h264_au_nal;

typedef struct {
    rc_h264_sps sps[RC_H264_MAX_SPS];
    rc_h264_pps pps[RC_H264_MAX_PPS];
    uint8_t sps_valid[RC_H264_MAX_SPS];
    uint8_t pps_valid[RC_H264_MAX_PPS];

    rc_h264_slice_header prev;
    int have_prev;
    int started;              /* anything fed at all */
    int seen_slice;           /* a slice has arrived since the current access unit opened */

    /* Diagnostic counters. */
    uint32_t access_units;
    uint32_t pictures;
    uint32_t slices;
    uint32_t dropped_no_params;
} rc_h264_au;

void rc_h264_au_init(rc_h264_au *au);

/*
 * Feeds one NAL unit, in decode order. `out` is always fully written, whatever the result.
 *
 * Data partitioning (nal_unit_type 2, 3 or 4) is refused with RC_H264_AU_ERROR: partitions B and C
 * carry no slice header, so the boundary rule cannot see them.
 *
 * A slice naming an unseen parameter set is RC_H264_AU_NEED_PARAMS, not an error: drop slices until the
 * parameter sets arrive. `prev` is left alone for such a slice.
 */
rc_h264_au_result rc_h264_au_feed(rc_h264_au *au, const rc_h264_nal *nal, rc_h264_au_nal *out);

#endif /* RC_H264_ANNEXB_H */
