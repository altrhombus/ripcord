/*
 * ripcord-ps3 - H.264 parameter sets and slice headers (ITU-T H.264 sec 7.3.2.1, 7.3.2.2, 7.3.3).
 *
 * Two jobs, neither of them decoding: telling a decoder how to configure itself (resolution, entropy
 * mode, reference-frame count), and finding picture boundaries in a stream that carries one slice per
 * MTU. The slice-header parser therefore stops after `redundant_pic_cnt`.
 *
 * Written against the standard, not against the one stream measured. docs/protocol/ps5-av-stream.md
 * records what the console sends: Main profile, CABAC, progressive, I and P slices only, one slice
 * group, 4:2:0, one SPS and one PPS per session.
 *
 * Syntax is read; semantics are mostly not checked.
 */

#ifndef RC_H264_PARAMS_H
#define RC_H264_PARAMS_H

#include <stddef.h>
#include <stdint.h>

/* nal_unit_type values this port cares about (sec 7.4.1). */
#define RC_H264_NAL_SLICE      1u
#define RC_H264_NAL_IDR_SLICE  5u
#define RC_H264_NAL_SEI        6u
#define RC_H264_NAL_SPS        7u
#define RC_H264_NAL_PPS        8u
#define RC_H264_NAL_AUD        9u

/* slice_type % 5 (sec 7.4.3). The stream measured carries only I and P. */
#define RC_H264_SLICE_P   0u
#define RC_H264_SLICE_B   1u
#define RC_H264_SLICE_I   2u
#define RC_H264_SLICE_SP  3u
#define RC_H264_SLICE_SI  4u

typedef struct {
    uint32_t profile_idc;
    uint32_t constraint_flags;        /* the whole constraint-flags and reserved-bits byte, as sent */
    uint32_t level_idc;
    uint32_t sps_id;

    uint32_t chroma_format_idc;       /* 1 == 4:2:0. Defaults to 1 when the profile has no chroma block */
    int separate_colour_plane_flag;
    uint32_t bit_depth_luma;          /* already +8 */
    uint32_t bit_depth_chroma;        /* already +8 */

    uint32_t log2_max_frame_num;      /* already +4 - the width of frame_num in a slice header */
    uint32_t pic_order_cnt_type;
    uint32_t log2_max_pic_order_cnt_lsb;  /* already +4; meaningful when pic_order_cnt_type == 0 */
    int delta_pic_order_always_zero_flag; /* meaningful when pic_order_cnt_type == 1 */
    uint32_t num_ref_frames_in_pic_order_cnt_cycle;

    uint32_t max_num_ref_frames;
    int gaps_in_frame_num_value_allowed_flag;

    uint32_t pic_width_in_mbs;        /* already +1 */
    uint32_t pic_height_in_map_units; /* already +1 */
    int frame_mbs_only_flag;
    int mb_adaptive_frame_field_flag;
    int direct_8x8_inference_flag;

    int frame_cropping_flag;
    uint32_t crop_left, crop_right, crop_top, crop_bottom;  /* in crop units, not pixels */
    int vui_parameters_present_flag;

    /*
     * The VUI colour signalling. Recorded, not acted on. -1 means the stream did not say; H.264's
     * default is then full_range 0 and matrix 2 ("unspecified").
     */
    int video_signal_type_present_flag;
    int video_full_range_flag;      /* -1 not stated; 0 limited (16-235); 1 full (0-255) */
    int colour_description_present_flag;
    int matrix_coefficients;        /* -1 not stated; 1 BT.709, 5/6 BT.601, 2 unspecified */
    int colour_primaries;           /* -1 not stated */
    int transfer_characteristics;   /* -1 not stated */

    /* Derived, in luma samples, before cropping is applied. The display size is smaller when
     * frame_cropping_flag is set (640x368 coded carries 640x360 shown). */
    uint32_t coded_width;
    uint32_t coded_height;
} rc_h264_sps;

typedef struct {
    uint32_t pps_id;
    uint32_t sps_id;
    int entropy_coding_mode_flag;     /* 1 == CABAC. Measured 1 on this console */
    int bottom_field_pic_order_in_frame_present_flag;
    uint32_t num_slice_groups_minus1;
    uint32_t num_ref_idx_l0_default_active_minus1;
    uint32_t num_ref_idx_l1_default_active_minus1;
    int weighted_pred_flag;
    uint32_t weighted_bipred_idc;
    int32_t pic_init_qp;              /* already +26 */
    int32_t pic_init_qs;              /* already +26 */
    int32_t chroma_qp_index_offset;
    int deblocking_filter_control_present_flag;
    int constrained_intra_pred_flag;
    int redundant_pic_cnt_present_flag;
} rc_h264_pps;

typedef struct {
    uint32_t first_mb_in_slice;
    uint32_t slice_type;              /* as coded, 0..9 */
    uint32_t slice_type_base;         /* slice_type % 5 - one of RC_H264_SLICE_* */
    uint32_t pps_id;
    uint32_t frame_num;

    int field_pic_flag;
    int bottom_field_flag;

    int is_idr;                       /* from nal_unit_type, not from the header itself */
    uint32_t nal_ref_idc;
    uint32_t idr_pic_id;              /* meaningful when is_idr */

    uint32_t pic_order_cnt_lsb;       /* pic_order_cnt_type == 0 */
    int32_t delta_pic_order_cnt_bottom;
    int32_t delta_pic_order_cnt[2];   /* pic_order_cnt_type == 1 */

    uint32_t redundant_pic_cnt;
} rc_h264_slice_header;

/*
 * All three parsers take the NAL payload with its start code and one-byte header already removed, and
 * return 1 on success or 0 on a malformed or truncated one. Output structs are fully zeroed first.
 *
 * Refused (returns 0):
 *   - A PPS with num_slice_groups_minus1 != 0 (FMO), which Main profile forbids.
 *   - A PPS whose sps_id does not match the SPS handed to the slice parser.
 */
int rc_h264_sps_parse(const uint8_t *payload, size_t size, rc_h264_sps *out);
int rc_h264_pps_parse(const uint8_t *payload, size_t size, rc_h264_pps *out);

/*
 * Needs both parameter sets. `nal_ref_idc` and `nal_unit_type` come from the NAL header byte the caller
 * already stripped.
 *
 * Reads as far as redundant_pic_cnt and no further, so it cannot drive a decoder on its own.
 */
int rc_h264_slice_header_parse(const uint8_t *payload, size_t size,
                               uint32_t nal_ref_idc, uint32_t nal_unit_type,
                               const rc_h264_sps *sps, const rc_h264_pps *pps,
                               rc_h264_slice_header *out);

/*
 * Does `slice` begin a new primary coded picture, given the previous slice in decode order? `prev` may
 * be NULL, which answers yes.
 *
 * Implements the conditions of sec 7.4.1.2.4 that the fields above can answer, not the shortcut
 * `first_mb_in_slice == 0`.
 */
int rc_h264_slice_begins_new_picture(const rc_h264_slice_header *slice,
                                     const rc_h264_slice_header *prev,
                                     const rc_h264_sps *sps);

#endif /* RC_H264_PARAMS_H */
