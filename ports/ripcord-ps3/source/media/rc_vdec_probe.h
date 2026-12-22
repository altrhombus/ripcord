/*
 * ripcord-ps3 - probes for the console's own H.264 decoder (cellVdec, via PSL1GHT's codec/vdec.h).
 *
 * rc_vdec_probe sweeps vdecType.profile_level, which no SDK header defines, and reports which values
 * the console accepts and the memory each wants. It decodes nothing and needs no open decoder.
 *
 * rc_vdec_decode_probe decodes a stream offline with cellVdec and compares the output with openh264's.
 */
#ifndef RC_VDEC_PROBE_H
#define RC_VDEC_PROBE_H

#include <stdint.h>

/* Capacity of the accepted profile_level list that rc_vdec_probe fills, in order. */
#define RC_VDEC_LEVELS_MAX 32

typedef struct {
    int module_load;          /* sysModuleLoad's return for the H.264 decoder module */
    int levels[RC_VDEC_LEVELS_MAX]; /* the accepted profile_level values, in order */
    int level_count;          /* how many entries of levels are filled */
    int queried;              /* how many profile_level values were tried */
    int accepted;             /* how many vdecQueryAttr accepted */
    int first_accepted;       /* the lowest accepted value, -1 if none */
    int last_accepted;        /* the highest accepted value, -1 if none */
    unsigned first_mem_size;  /* what the lowest accepted value asks for */
    unsigned largest_mem_size;/* the largest any accepted value asks for */
    int largest_mem_level;    /* which value that was */
    unsigned cmd_depth;       /* from the lowest accepted value */
    unsigned ver_major;
    unsigned ver_minor;
    int last_error;           /* the error the last REJECTED query returned */
} rc_vdec_probe_result;

/* Loads the module and sweeps profile_level. Returns 1 if the module loaded, whatever the sweep found. */
int rc_vdec_probe(rc_vdec_probe_result *out);

/*
 * The steps of rc_vdec_decode_probe. Each is logged through the caller's log function as it is
 * attempted, before the call, so a hang still names the step it hung in.
 */
typedef enum {
    RC_VDEC_STEP_NONE = 0,
    RC_VDEC_STEP_READ_FILE,
    RC_VDEC_STEP_QUERY_ATTR,
    RC_VDEC_STEP_ALLOC,
    RC_VDEC_STEP_OPEN,
    RC_VDEC_STEP_START_SEQUENCE,
    RC_VDEC_STEP_DECODE_AU,
    RC_VDEC_STEP_GET_PICTURE,
    RC_VDEC_STEP_END_SEQUENCE,
    RC_VDEC_STEP_CLOSE,
    RC_VDEC_STEP_DONE
} rc_vdec_step;

typedef struct {
    int      level;           /* the profile_level asked for */
    unsigned mem_size;        /* what vdecQueryAttr wanted for it */
    int      opened;
    int      aus_fed;
    int      pictures_out;
    int      width, height;
    uint64_t hash[8];         /* RC_DECODE_PROBE_FRAMES - same order, same function */
    int      hashes;
    int      last_error;      /* the library's own return from whatever failed */
    int      last_step;       /* rc_vdec_step - the last call ATTEMPTED */
    uint64_t decode_ticks;    /* feeding only; the hash is not in here */

    /* The first picture, hashed per plane. The chroma is hashed at two candidate offsets, because the
     * coded height (16-aligned) can exceed the visible height. */
    uint64_t hash_y;
    uint64_t hash_u_at_visible;  /* U assuming the planes follow the 360 visible rows */
    uint64_t hash_u_at_padded;   /* U assuming they follow the 368 coded rows */
    uint64_t hash_v_at_visible;
    uint64_t hash_v_at_padded;
    int      padded_height;      /* what the 16-aligned height would be */

    /* The stride that reproduces the reference luma hash, found by sweep. 0 if none in the range
     * does. */
    int      matched_stride;
    int      matched_luma_rows;  /* rows of luma before the chroma begins, once the stride is known */
    unsigned picture_size;       /* what the decoder itself says the picture occupies */
    unsigned picture_attr;
    unsigned picture_status;
    uint8_t  first_luma[16];       /* the first 16 luma bytes */
    uint8_t  second_row_luma[16];  /* at the stride picture_size implies */

    /* The byte diff against openh264's first luma plane. */
    int diff_valid;          /* a reference was available to compare against */
    long diff_bytes;         /* how many of the luma bytes differ */
    long diff_total;         /* out of how many */
    long diff_first_offset;  /* -1 if identical */
    int  diff_first_row, diff_first_col;
    uint8_t diff_reference[8];
    uint8_t diff_actual[8];

    /* Where the differing bytes lie. */
    int  diff_rows_affected;
    int  diff_min_col, diff_max_col;
    int  diff_min_row, diff_max_row;
    long diff_in_last_16_cols;

    /* The offset at which the reference's second row was found in the decoder's output, which is the
     * stride. 0 if it was not found. */
    int found_row_stride;

    /* How large the differences are. */
    int  diff_max_delta;
    long diff_delta_sum;
    long diff_over_4;

    /* The last sixteen columns of up to three rows, from the reference and from this decoder. */
    uint8_t edge_ref[3][16];
    uint8_t edge_act[3][16];
    int     edge_row[3];
    int     edge_rows;

    /* Where this decoder's last eight bytes of a row occur elsewhere in the reference row, or -1. */
    int edge_found_at;

    unsigned buffer_addr;   /* where the picture was written, to show its alignment */
    int      rgb_requested;
    int      rgb_accepted;      /* vdecGetPicture returned success for ARGB32 */
    unsigned rgb_min, rgb_max;  /* the byte range it wrote - all zero means accepted and not filled */
    /* The first RGB pixel. On a limited-range black first frame (Y=0x18) a limited-to-full conversion
     * gives 9 and a full-range reading gives 24. */
    uint8_t  rgb_first[8];
} rc_vdec_decode_result;

/* Called with one already-formatted line per step attempted. Must write through to storage before
 * returning. */
typedef void (*rc_vdec_log_fn)(const char *message);

/*
 * Decodes up to `max_frames` pictures from the Annex-B stream at `path` using the console's decoder.
 * Returns 1 if at least one picture came out. `out` is filled either way.
 *
 * `reference_y` is openh264's luma hash for the first picture, used to identify the stride by sweep.
 * Pass 0 to skip that search. `reference_u` is its U hash, used the same way to find where the chroma
 * begins.
 *
 * `want_rgb` asks the decoder for VDEC_PICFMT_ARGB32 instead of YUV420P and records whether the request
 * is accepted and the buffer filled.
 */
int rc_vdec_decode_probe(const char *path, int level, int max_frames, rc_vdec_log_fn log,
                         uint64_t reference_y, uint64_t reference_u, int want_rgb,
                         rc_vdec_decode_result *out);

#endif /* RC_VDEC_PROBE_H */
