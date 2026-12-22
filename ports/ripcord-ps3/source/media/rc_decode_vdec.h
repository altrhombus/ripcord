/*
 * ripcord-ps3 - the console's own H.264 decoder (cellVdec) behind the live-decode seam.
 *
 * Its output is bit-identical to openh264's on the same stream. Three facts this file depends on, none
 * of them stated in an SDK header (ports/ripcord-ps3/DECODE.md):
 *
 *   - vdecType.profile_level is H.264's level_idc. The console accepts exactly
 *     10 11 12 13 20 21 22 30 31 32 40 41 42.
 *   - The output planes are packed at the display size, Y then U then V, stride equal to width. The
 *     reported picture_size is larger (640x368x1.5 for a 640x360 picture): it is a buffer requirement,
 *     not the layout.
 *   - Every buffer the decoder writes into must be 128-byte aligned. A misaligned destination corrupts
 *     the last bytes of every row.
 */
#ifndef RC_DECODE_VDEC_H
#define RC_DECODE_VDEC_H

#include <stddef.h>
#include <stdint.h>

#include "rc_decode_probe.h"

/*
 * Slices per picture above which a warning fires. The decoder produces black pictures, with no error,
 * somewhere between 65 slices (decodes correctly) and 136 (fails); the exact limit is not known. Slice
 * count follows network units per frame, so the remedy is to declare less bandwidth in the launch
 * spec.
 */
#define RC_VDEC_SLICES_WARN 96u

/* 1 if the module loads and the decoder can be opened for a picture this size. */
int  rc_decode_vdec_open(int width, int height);
void rc_decode_vdec_set_sink(rc_decode_picture_fn fn, void *ctx);

/* Setting this switches the decoder's output format to ARGB32 at the next open. */
void rc_decode_vdec_set_rgb_sink(rc_decode_picture_rgb_fn fn, void *ctx);

/*
 * Submits one access unit and delivers every finished picture that is waiting to the sink. Returns 1 if
 * a picture was delivered. The sink runs here, on the caller's thread, not in the library's callback.
 */
int  rc_decode_vdec_feed(const uint8_t *access_unit, size_t length, rc_decode_live_stats *stats);
void rc_decode_vdec_close(void);

/* What the decoder's own thread saw in the buffer immediately after writing it - see rc_decode_vdec.c. */
unsigned rc_decode_vdec_callback_luma_max(void);
unsigned rc_decode_vdec_callback_pictures(void);
int rc_decode_vdec_level(void);
int rc_decode_vdec_num_spus(void);   /* SPEs the decoder was opened with */
unsigned rc_decode_vdec_mem_size(void);
int rc_decode_vdec_sps_profile(void);

/*
 * The stream's colour signalling, from the first SPS. -1 means the stream did not say. Reported only,
 * never acted on: cellVdec takes a colour matrix and has no range input.
 */
int rc_decode_vdec_sps_full_range(void);   /* 0 limited, 1 full, -1 not stated */
int rc_decode_vdec_sps_matrix(void);       /* 1 BT.709, 5/6 BT.601, 2 unspecified, -1 not stated */
int rc_decode_vdec_sps_level(void);     /* as the stream declared it, before any clamp */
int rc_decode_vdec_sps_max_ref(void);   /* level 4.2 allows 4 reference frames at 1080p */
unsigned rc_decode_vdec_level_clamped(void);
int rc_decode_vdec_clamp_safe(void);
unsigned rc_decode_vdec_au_bad_start(void);  /* submitted units not beginning with a start code */
unsigned rc_decode_vdec_au_largest(void);
unsigned rc_decode_vdec_au_max_nals(void);    /* most NAL units seen in one access unit */
unsigned rc_decode_vdec_au_max_slices(void);  /* most coded slices in one access unit */
unsigned rc_decode_vdec_au_last_slices(void); /* coded slices in the most recent one */
unsigned rc_decode_vdec_drop_ring_full(void); /* submissions refused because no slot was free */
unsigned rc_decode_vdec_drop_submit(void);    /* refused by the decoder itself, after waiting */
int      rc_decode_vdec_drop_submit_error(void);
unsigned rc_decode_vdec_submit_waits(void);   /* submissions that had to wait for a queue slot */
unsigned rc_decode_vdec_drop_collect(void);   /* a picture announced and not collectable */
unsigned rc_decode_vdec_pictures_overwritten(void); /* decoded, then replaced before it was taken */

/* 1 if a frame has been lost since the last call, which breaks the reference chain and needs a keyframe
 * to repair. Reading it clears it. */
int rc_decode_vdec_take_chain_broken(void);
unsigned rc_decode_vdec_first_nal_types(void);   /* would the stream's reference frames fit level 4.2's DPB */
unsigned rc_decode_vdec_picture_addr(void);
unsigned rc_decode_vdec_first_au(uint8_t out[8]);   /* returns its length */

/*
 * Decode into RSX local memory instead of main memory, so the RSX can scale the picture in place. Ask
 * before open. The request can be refused; ..._picture_in_vram reports what was obtained.
 *
 * With this on, nothing on the PPE may sample the picture per frame: Cell reads from RSX memory are
 * roughly two orders of magnitude slower than writes.
 */
void rc_decode_vdec_want_vram(int on);
int rc_decode_vdec_picture_in_vram(void);

/* The delivered picture's RSX offset. Valid only inside a sink callback; 0 when it is in main memory. */
uint32_t rc_decode_vdec_delivered_offset(void);

#endif /* RC_DECODE_VDEC_H */