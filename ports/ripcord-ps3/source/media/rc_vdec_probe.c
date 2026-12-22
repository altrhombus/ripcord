#include "rc_vdec_probe.h"

#include <codec/vdec.h>
#include <ppu-asm.h>
#include <sysmodule/sysmodule.h>

#include <string.h>

/*
 * The sweep. 0..255 covers any plausible encoding of the value: a level_idc, a small enum, or a packed
 * profile/level byte. vdecQueryAttr only asks how much memory a configuration would need; it allocates
 * nothing and starts nothing.
 */
#define RC_VDEC_SWEEP_MAX 256

int rc_vdec_probe(rc_vdec_probe_result *out)
{
    int level;

    if (out == NULL)
        return 0;

    memset(out, 0, sizeof(*out));
    out->first_accepted = -1;
    out->last_accepted = -1;
    out->largest_mem_level = -1;

    out->module_load = (int)sysModuleLoad(SYSMODULE_VDEC_H264);
    if (out->module_load != 0)
        return 0;

    for (level = 0; level < RC_VDEC_SWEEP_MAX; level++) {
        vdecType type;
        vdecAttr attr;
        s32 rc;

        memset(&type, 0, sizeof(type));
        memset(&attr, 0, sizeof(attr));
        type.codec_type = VDEC_CODEC_TYPE_H264;
        type.profile_level = (u32)level;

        out->queried++;
        rc = vdecQueryAttr(&type, &attr);
        if (rc != 0) {
            out->last_error = (int)rc;
            continue;
        }

        out->accepted++;
        if (out->level_count < RC_VDEC_LEVELS_MAX)
            out->levels[out->level_count++] = level;
        if (out->first_accepted < 0) {
            out->first_accepted = level;
            out->first_mem_size = (unsigned)attr.mem_size;
            out->cmd_depth = (unsigned)attr.cmd_depth;
            out->ver_major = (unsigned)attr.ver_major;
            out->ver_minor = (unsigned)attr.ver_minor;
        }
        out->last_accepted = level;
        if ((unsigned)attr.mem_size > out->largest_mem_size) {
            out->largest_mem_size = (unsigned)attr.mem_size;
            out->largest_mem_level = level;
        }
    }

    return 1;
}

/* ---------------------------------------------------------------------------------------------------
 * The decode test. See rc_vdec_probe.h.
 * ------------------------------------------------------------------------------------------------ */

#include "rc_decode_probe.h"
#include "rc_h264_annexb.h"
#include "platform/rc_platform.h"

#include <malloc.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>

#define FNV64_OFFSET 0xcbf29ce484222325ULL

/* Implemented in rc_decode_probe.cpp and shared, so both decoders' bytes go through the same hash. */
extern uint64_t rc_decode_probe_hash_plane(const uint8_t *plane, int stride, int width, int height,
                                           uint64_t seed);

/*
 * The alignment the decoder's memory wants is stated nowhere in the SDK headers. 1 MB is over-aligned
 * on purpose. [X] - not confirmed against the console.
 */
#define RC_VDEC_MEM_ALIGN (1024u * 1024u)

/* One 1080p YUV420 picture. Static, because this build caps a stack frame at 8 KB. */
#define RC_VDEC_PICTURE_BYTES (1920 * 1088 * 3 / 2)
/*
 * 128-byte aligned. This hardware moves data in 128-byte units, and a destination that is not itself
 * 128-byte aligned corrupts the last bytes of every row: columns 632..639 of a 640-wide picture. A
 * plain static array gets 8 or 16 byte alignment. With it the two decoders agree plane for plane
 * (DECODE.md, "How it was validated").
 */
static uint8_t s_picture[RC_VDEC_PICTURE_BYTES] __attribute__((aligned(128)));

static rc_vdec_decode_result *s_out;
static int s_want_rgb;
static rc_vdec_log_fn s_log;
static volatile int s_seq_done;
static volatile int s_au_done;   /* access units the decoder has finished reading */

/*
 * What the decoder says, each counted separately. The decoder's own ERROR is never mixed with a
 * refused submission, and a PICOUT whose collection failed is still counted as a PICOUT.
 */
static volatile int s_cb_audone;
static volatile int s_cb_picout;
static volatile int s_cb_seqdone;
static volatile int s_cb_error;
static volatile int s_cb_other;
static volatile unsigned s_cb_other_type;
static volatile int s_decoder_error;    /* what the ERROR callback said, never our own refusals */
static volatile int s_picitem_fail;     /* vdecGetPicItem refused */
static volatile int s_getpicture_fail;  /* vdecGetPicture refused */
static volatile int s_getpicture_error;
static uint64_t s_reference_y;
static uint64_t s_reference_u;

/*
 * The callback's descriptor. GCC emits an ELFv1 function descriptor whose fields are 64-bit, while the
 * firmware reads two 32-bit words, the entry at 0 and the TOC at 4. Given a 64-bit descriptor it reads
 * a zero entry, and no callback ever arrives. __build_opd32 builds the two-word 32-bit form.
 */
static uint32_t s_callback_opd[2] __attribute__((aligned(8)));

/* Formats one line through the log hook. */
static void logf_line(const char *fmt, ...)
{
    char line[160];
    va_list ap;

    if (s_log == NULL)
        return;
    va_start(ap, fmt);
    (void)vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);
    s_log(line);
}

/* Written before the call it names, not after, so a call that hangs is named in the log. */
static void step(rc_vdec_decode_result *out, int which, const char *what)
{
    out->last_step = which;
    if (s_log != NULL)
        s_log(what);
}

/* The library calls this on its own PPU thread. The picture is collected here, while the decoder is
 * announcing it. */
static u32 vdec_callback(u32 handle, u32 msgtype, u32 msgdata, u32 arg)
{
    (void)arg;

    if (s_out == NULL)
        return 0;

    if (msgtype == VDEC_CALLBACK_PICOUT) {
        s_cb_picout++;
        vdecPictureFormat format;
        u32 item_addr = 0;
        s32 rc;

        /*
         * The decoder's own dimensions, not the SPS's. The SPS gives the coded size (640x368 here) and
         * openh264 reports 640x360 because it applies the frame cropping.
         */
        if (vdecGetPicItem(handle, &item_addr) != 0 || item_addr == 0) {
            s_picitem_fail++;
        } else {
            const vdecPicture *pic = (const vdecPicture *)(uintptr_t)item_addr;

            s_out->picture_size = (unsigned)pic->picture_size;
            s_out->picture_attr = (unsigned)pic->attr;
            s_out->picture_status = (unsigned)pic->status;
            if (pic->codec_specific_addr != 0) {
                const vdecH264Info *info = (const vdecH264Info *)(uintptr_t)pic->codec_specific_addr;

                s_out->width = (int)info->width;
                s_out->height = (int)info->height;
            }
        }

        memset(&format, 0, sizeof(format));
        format.format_type = s_want_rgb ? VDEC_PICFMT_ARGB32 : VDEC_PICFMT_YUV420P;
        format.color_matrix = VDEC_COLOR_MATRIX_BT709;
        format.alpha = 0xff;

        rc = vdecGetPicture(handle, &format, s_picture);
        if (s_want_rgb) {
            /* Only whether it is accepted and filled. Correctness is a separate comparison. */
            s_out->rgb_requested = 1;
            s_out->rgb_accepted = (rc == 0);
            if (rc == 0) {
                /* s_out->width/height, not w/h: those are scoped to the GetPicItem block above. */
                size_t n = (size_t)s_out->width * (size_t)s_out->height * 4u;
                size_t at;

                memcpy(s_out->rgb_first, s_picture, sizeof(s_out->rgb_first));
                s_out->rgb_min = 255u;
                s_out->rgb_max = 0u;
                for (at = 0; at < n; at += 997u) {   /* a prime stride, so no channel is favoured */
                    if (s_picture[at] < s_out->rgb_min)
                        s_out->rgb_min = s_picture[at];
                    if (s_picture[at] > s_out->rgb_max)
                        s_out->rgb_max = s_picture[at];
                }
            }
        }
        if (rc != 0) {
            /* Counted, not merged into last_error: a refused collection is not a refused submission. */
            s_getpicture_fail++;
            s_getpicture_error = (int)rc;
            return 0;
        }

        s_out->pictures_out++;
        if (s_out->hashes < (int)(sizeof(s_out->hash) / sizeof(s_out->hash[0]))
            && s_out->width > 0 && s_out->height > 0) {
            int w = s_out->width;
            int h = s_out->height;
            size_t luma = (size_t)w * (size_t)h;
            size_t chroma = (size_t)(w / 2) * (size_t)(h / 2);
            uint64_t hash;

            /* Taken to be tightly packed, Y then U then V. [X] - if it pads its rows the hashes will
             * not match openh264's. */
            hash = rc_decode_probe_hash_plane(s_picture, w, w, h, FNV64_OFFSET);
            hash = rc_decode_probe_hash_plane(s_picture + luma, w / 2, w / 2, h / 2, hash);
            hash = rc_decode_probe_hash_plane(s_picture + luma + chroma, w / 2, w / 2, h / 2, hash);
            /*
             * Stored here and printed by the feeding thread. This runs on the library's own thread, and
             * the log has only ever been written from the main thread on this port.
             *
             * First picture only: the same planes hashed separately, and the chroma hashed at both the
             * visible-height and coded-height offsets, to show where this decoder puts its planes.
             */
            if (s_out->hashes == 0) {
                int padded = (h + 15) & ~15;

                s_out->buffer_addr = (unsigned)(uintptr_t)s_picture;
                s_out->padded_height = padded;
                s_out->hash_y = rc_decode_probe_hash_plane(s_picture, w, w, h, FNV64_OFFSET);
                memcpy(s_out->first_luma, s_picture, sizeof(s_out->first_luma));
                memcpy(s_out->second_row_luma, s_picture + w, sizeof(s_out->second_row_luma));

                /* Diffed against openh264's own first picture, at this decoder's tightly packed stride
                 * (the width). */
                s_out->diff_first_offset = -1;
                if (rc_decode_reference_width == w && rc_decode_reference_height == h) {
                    long i;
                    long total = (long)w * (long)h;
                    int last_diff_row = -1;

                    s_out->diff_valid = 1;
                    s_out->diff_total = total;
                    for (i = 0; i < total; i++) {
                        if (s_picture[i] != rc_decode_reference_luma[i]) {
                            if (s_out->diff_first_offset < 0) {
                                int k;

                                s_out->diff_first_offset = i;
                                s_out->diff_first_row = (int)(i / w);
                                s_out->diff_first_col = (int)(i % w);
                                for (k = 0; k < 8 && i + k < total; k++) {
                                    s_out->diff_reference[k] = rc_decode_reference_luma[i + k];
                                    s_out->diff_actual[k] = s_picture[i + k];
                                }
                            }
                            if (s_out->diff_bytes == 0) {
                                s_out->diff_min_col = (int)(i % w);
                                s_out->diff_max_col = (int)(i % w);
                                s_out->diff_min_row = (int)(i / w);
                            }
                            {
                                int col = (int)(i % w);
                                int row = (int)(i / w);

                                if (col < s_out->diff_min_col)
                                    s_out->diff_min_col = col;
                                if (col > s_out->diff_max_col)
                                    s_out->diff_max_col = col;
                                s_out->diff_max_row = row;
                                if (col >= w - 16)
                                    s_out->diff_in_last_16_cols++;
                                if (row != last_diff_row) {
                                    s_out->diff_rows_affected++;
                                    last_diff_row = row;
                                }
                            }
                            {
                                int delta = (int)s_picture[i] - (int)rc_decode_reference_luma[i];

                                if (delta < 0)
                                    delta = -delta;
                                if (delta > s_out->diff_max_delta)
                                    s_out->diff_max_delta = delta;
                                s_out->diff_delta_sum += delta;
                                if (delta > 4)
                                    s_out->diff_over_4++;
                            }
                            s_out->diff_bytes++;
                        }
                    }

                    /* Three rows with content in them, 16 columns ending at the picture's right edge. */
                    {
                        int want[3];
                        int k;

                        want[0] = h / 3;
                        want[1] = h / 2;
                        want[2] = (h * 5) / 6;
                        for (k = 0; k < 3; k++) {
                            const uint8_t *ref = rc_decode_reference_luma + (size_t)want[k] * (size_t)w
                                                 + (size_t)(w - 16);
                            const uint8_t *act = s_picture + (size_t)want[k] * (size_t)w
                                                 + (size_t)(w - 16);

                            memcpy(s_out->edge_ref[k], ref, 16);
                            memcpy(s_out->edge_act[k], act, 16);
                            s_out->edge_row[k] = want[k];
                        }
                        s_out->edge_rows = 3;
                    }

                    /* Does vdec's last 8 appear anywhere else in the reference's same row? */
                    s_out->edge_found_at = -1;
                    if (s_out->diff_first_row >= 0 && s_out->diff_first_row < h) {
                        const uint8_t *ref_row = rc_decode_reference_luma
                                                 + (size_t)s_out->diff_first_row * (size_t)w;
                        const uint8_t *act_edge = s_picture
                                                  + (size_t)s_out->diff_first_row * (size_t)w
                                                  + (size_t)(w - 8);
                        int at;

                        for (at = 0; at + 8 <= w; at++) {
                            if (memcmp(ref_row + at, act_edge, 8) == 0) {
                                s_out->edge_found_at = at;
                                break;
                            }
                        }
                    }

                    /* Find the stride by finding a row: where the reference's row 1 occurs in this
                     * decoder's plane is where its row 1 starts. */
                    if (s_out->diff_bytes > 0 && h > 1) {
                        int candidate;

                        for (candidate = 1; candidate <= 2048; candidate++) {
                            if ((size_t)candidate + (size_t)w > sizeof(s_picture))
                                break;
                            if (memcmp(s_picture + candidate,
                                       rc_decode_reference_luma + w, (size_t)w) == 0) {
                                s_out->found_row_stride = candidate;
                                break;
                            }
                        }
                    }
                }

                /* Find the stride by reproducing a known answer: whichever stride makes this decoder's
                 * luma hash equal openh264's is this decoder's stride. */
                if (s_reference_y != 0u) {
                    int candidate;

                    for (candidate = w; candidate <= 2048; candidate += 16) {
                        if ((size_t)candidate * (size_t)h > sizeof(s_picture))
                            break;
                        if (rc_decode_probe_hash_plane(s_picture, candidate, w, h, FNV64_OFFSET)
                                == s_reference_y) {
                            s_out->matched_stride = candidate;
                            break;
                        }
                    }
                }

                /* With the stride known, sweep how many luma rows precede the chroma, against
                 * openh264's U. */
                if (s_out->matched_stride > 0 && s_reference_u != 0u) {
                    int rows;
                    int stride = s_out->matched_stride;

                    for (rows = h; rows <= 2048; rows++) {
                        size_t offset = (size_t)stride * (size_t)rows;

                        if (offset + (size_t)(stride / 2) * (size_t)(h / 2) > sizeof(s_picture))
                            break;
                        if (rc_decode_probe_hash_plane(s_picture + offset, stride / 2, w / 2, h / 2,
                                                       FNV64_OFFSET) == s_reference_u) {
                            s_out->matched_luma_rows = rows;
                            break;
                        }
                    }
                }

                {
                    size_t luma_padded = (size_t)w * (size_t)padded;
                    size_t chroma_visible = (size_t)(w / 2) * (size_t)(h / 2);
                    size_t chroma_padded = (size_t)(w / 2) * (size_t)(padded / 2);

                    s_out->hash_u_at_visible =
                        rc_decode_probe_hash_plane(s_picture + luma, w / 2, w / 2, h / 2, FNV64_OFFSET);
                    s_out->hash_v_at_visible =
                        rc_decode_probe_hash_plane(s_picture + luma + chroma_visible,
                                                   w / 2, w / 2, h / 2, FNV64_OFFSET);
                    s_out->hash_u_at_padded =
                        rc_decode_probe_hash_plane(s_picture + luma_padded, w / 2, w / 2, h / 2,
                                                   FNV64_OFFSET);
                    s_out->hash_v_at_padded =
                        rc_decode_probe_hash_plane(s_picture + luma_padded + chroma_padded,
                                                   w / 2, w / 2, h / 2, FNV64_OFFSET);
                }
            }

            s_out->hash[s_out->hashes++] = hash;
        }
    } else if (msgtype == VDEC_CALLBACK_AUDONE) {
        s_cb_audone++;
        /* A queue slot has freed. The queue is only cmd_depth deep. */
        s_au_done++;
    } else if (msgtype == VDEC_CALLBACK_SEQDONE) {
        /* vdecEndSequence finishes here, not when it returns. */
        s_cb_seqdone++;
        s_seq_done = 1;
    } else if (msgtype == VDEC_CALLBACK_ERROR) {
        s_cb_error++;
        s_decoder_error = (int)msgdata;
    } else {
        s_cb_other++;
        s_cb_other_type = msgtype;
    }

    return 0;
}

/* Prints whatever the callback has stored since the last call. Runs on the feeding thread. */
static void drain_hashes(rc_vdec_decode_result *out, int *printed)
{
    while (*printed < out->hashes) {
        logf_line("       frame %2d  0x%016llx  (%dx%d)",
                  *printed, (unsigned long long)out->hash[*printed], out->width, out->height);
        (*printed)++;
    }
}

/*
 * An access unit is a contiguous run of the file, so its start is the start code in front of its first
 * NAL. rc_h264_nal.start points at the header byte, which is just after that code.
 */
static const uint8_t *start_code_of(const uint8_t *file, const uint8_t *nal_start)
{
    if ((size_t)(nal_start - file) >= 4u
        && nal_start[-4] == 0 && nal_start[-3] == 0 && nal_start[-2] == 0 && nal_start[-1] == 1)
        return nal_start - 4;
    if ((size_t)(nal_start - file) >= 3u
        && nal_start[-3] == 0 && nal_start[-2] == 0 && nal_start[-1] == 1)
        return nal_start - 3;
    return nal_start;
}

/*
 * The decoder's command queue is cmd_depth deep, 4 on this console, and vdecDecodeAu is asynchronous:
 * an access unit occupies a slot until the decoder says AUDONE. So this waits for a slot before
 * submitting, and treats a BUSY refusal as back-pressure to retry. Both waits are bounded.
 */
static s32 feed_au(u32 handle, const uint8_t *begin, const uint8_t *end,
                   rc_vdec_decode_result *out, unsigned depth)
{
    vdecAU info;
    uint64_t t0;
    s32 rc;
    int waited = 0;

    if (end <= begin)
        return 0;

    /* 200 ms. A working decoder frees a slot far inside this. */
    while ((out->aus_fed - s_au_done) >= (int)depth && waited < 200) {
        rc_sleep_ms(1u);
        waited++;
    }

    memset(&info, 0, sizeof(info));
    info.packet_addr = (u32)(uintptr_t)begin;
    info.packet_size = (u32)(size_t)(end - begin);
    info.pts.low = VDEC_TS_INVALID;
    info.pts.hi = VDEC_TS_INVALID;
    info.dts.low = VDEC_TS_INVALID;
    info.dts.hi = VDEC_TS_INVALID;

    t0 = rc_tick();
    rc = vdecDecodeAu(handle, VDEC_DECODER_MODE_NORMAL, &info);
    while (rc == (s32)VDEC_ERROR_BUSY && waited < 200) {
        rc_sleep_ms(1u);
        waited++;
        rc = vdecDecodeAu(handle, VDEC_DECODER_MODE_NORMAL, &info);
    }
    out->decode_ticks += rc_tick() - t0;

    if (rc == 0)
        out->aus_fed++;
    return rc;
}

int rc_vdec_decode_probe(const char *path, int level, int max_frames, rc_vdec_log_fn log,
                         uint64_t reference_y, uint64_t reference_u, int want_rgb,
                         rc_vdec_decode_result *out)
{
    vdecType type;
    vdecAttr attr;
    vdecConfig config;
    vdecClosure closure;
    rc_h264_annexb it;
    rc_h264_nal nal;
    /* 19,320 bytes, so static: this build caps a stack frame at 8 KB. */
    static rc_h264_au au;
    rc_h264_au_nal piece;
    const uint8_t *au_begin = NULL;
    uint8_t *file = NULL;
    void *decoder_mem = NULL;
    size_t file_size = 0;
    u32 handle = 0;
    int printed = 0;
    FILE *f;
    s32 rc;
    int ok = 0;

    if (out == NULL)
        return 0;
    memset(out, 0, sizeof(*out));
    out->level = level;
    s_log = log;
    s_reference_y = reference_y;
    s_reference_u = reference_u;
    s_want_rgb = want_rgb;
    s_au_done = 0;
    s_seq_done = 0;
    s_cb_audone = 0;
    s_cb_picout = 0;
    s_cb_seqdone = 0;
    s_cb_error = 0;
    s_cb_other = 0;
    s_cb_other_type = 0;
    s_decoder_error = 0;
    s_picitem_fail = 0;
    s_getpicture_fail = 0;
    s_getpicture_error = 0;

    /* ---- the capture ---- */
    step(out, RC_VDEC_STEP_READ_FILE, "       .. reading the capture");
    f = fopen(path, "rb");
    if (f == NULL)
        return 0;
    (void)fseek(f, 0, SEEK_END);
    {
        long n = ftell(f);

        if (n <= 0) {
            fclose(f);
            return 0;
        }
        file_size = (size_t)n;
    }
    (void)fseek(f, 0, SEEK_SET);
    file = (uint8_t *)malloc(file_size);
    if (file == NULL) {
        fclose(f);
        return 0;
    }
    if (fread(file, 1, file_size, f) != file_size) {
        free(file);
        fclose(f);
        return 0;
    }
    fclose(f);

    /* ---- what this level costs ---- */
    step(out, RC_VDEC_STEP_QUERY_ATTR, "       .. vdecQueryAttr");
    memset(&type, 0, sizeof(type));
    memset(&attr, 0, sizeof(attr));
    type.codec_type = VDEC_CODEC_TYPE_H264;
    type.profile_level = (u32)level;
    rc = vdecQueryAttr(&type, &attr);
    if (rc != 0) {
        out->last_error = (int)rc;
        free(file);
        return 0;
    }
    out->mem_size = (unsigned)attr.mem_size;

    step(out, RC_VDEC_STEP_ALLOC, "       .. allocating the decoder's memory");
    decoder_mem = memalign(RC_VDEC_MEM_ALIGN, attr.mem_size);
    if (decoder_mem == NULL) {
        free(file);
        return 0;
    }

    /* ---- open ---- */
    step(out, RC_VDEC_STEP_OPEN, "       .. vdecOpen  <- if the log stops here, this is the call");
    memset(&config, 0, sizeof(config));
    config.mem_addr = (u32)(uintptr_t)decoder_mem;
    config.mem_size = attr.mem_size;
    config.ppu_thread_prio = 1000;
    config.ppu_thread_stack_size = 256u * 1024u;
    config.spu_thread_prio = 200;   /* [X] - a plausible mid priority, not a confirmed one */
    config.num_spus = 1;            /* one is what is spare; the other five convert colour */

    /* On this ABI a function name already denotes its descriptor's address, so this casts that address
     * and not code. [X] - if the library wants something else, it will fail at open rather than subtly. */
    memset(&closure, 0, sizeof(closure));
    closure.fn = (u32)__build_opd32(vdec_callback, s_callback_opd);
    closure.arg = 0;
    logf_line("       .. callback descriptor at 0x%08X (entry 0x%08X, toc 0x%08X)",
              (unsigned)closure.fn, (unsigned)s_callback_opd[0], (unsigned)s_callback_opd[1]);

    s_out = out;
    rc = vdecOpen(&type, &config, &closure, &handle);
    if (rc != 0) {
        out->last_error = (int)rc;
        s_out = NULL;
        free(decoder_mem);
        free(file);
        return 0;
    }
    out->opened = 1;

    step(out, RC_VDEC_STEP_START_SEQUENCE, "       .. vdecStartSequence");
    rc = vdecStartSequence(handle);
    if (rc != 0) {
        out->last_error = (int)rc;
        goto close_out;
    }

    /* The whole capture stays resident and every access unit points into it: vdecDecodeAu takes an
     * address the decoder reads asynchronously. */
    step(out, RC_VDEC_STEP_DECODE_AU, "       .. feeding access units");
    rc_h264_annexb_init(&it, file, file_size);
    rc_h264_au_init(&au);
    printed = 0;
    while (out->pictures_out < max_frames && rc_h264_annexb_next(&it, &nal)) {
        drain_hashes(out, &printed);
        (void)rc_h264_au_feed(&au, &nal, &piece);

        if (piece.begins_access_unit) {
            const uint8_t *here = start_code_of(file, nal.start);

            if (au_begin != NULL) {
                /* feed_au's own return, not a stale `rc`. */
                s32 frc = feed_au(handle, au_begin, here, out, attr.cmd_depth);

                if (frc != 0) {
                    out->last_error = (int)frc;
                    logf_line("       vdecDecodeAu refused access unit %d with 0x%08X"
                              " (%d submitted, %d finished)",
                              out->aus_fed, (unsigned)frc, out->aus_fed, s_au_done);
                    break;
                }
            }
            au_begin = here;
        }
    }
    /* The last access unit has no successor to close it. */
    if (au_begin != NULL && out->pictures_out < max_frames)
        (void)feed_au(handle, au_begin, file + file_size, out, attr.cmd_depth);

    /* A bounded wait for the decoder to finish announcing. */
    {
        int waited = 0;

        while (out->pictures_out < max_frames && waited < 2000) {
            drain_hashes(out, &printed);
            rc_sleep_ms(5u);
            waited += 5;
        }
        drain_hashes(out, &printed);
    }

    step(out, RC_VDEC_STEP_END_SEQUENCE, "       .. vdecEndSequence");
    logf_line("       .. %d access unit(s) submitted, %d finished, %d picture(s) so far",
              out->aus_fed, s_au_done, out->pictures_out);
    s_seq_done = 0;
    (void)vdecEndSequence(handle);
    {
        int waited = 0;

        while (!s_seq_done && waited < 2000) {
            rc_sleep_ms(5u);
            waited += 5;
        }
        logf_line("       .. sequence ended: SEQDONE %s after %d ms",
                  s_seq_done ? "arrived" : "DID NOT ARRIVE", waited);
        drain_hashes(out, &printed);
    }
    ok = (out->pictures_out > 0);

close_out:
    /*
     * Only if the decoder said it was finished. EndSequence completes on the SEQDONE callback, not on
     * return, and vdecClose on a sequence still running hangs the console. Without SEQDONE, Close is
     * skipped: lv2 reclaims the process's resources at exit.
     */
    if (s_seq_done) {
        step(out, RC_VDEC_STEP_CLOSE, "       .. vdecClose");
        (void)vdecClose(handle);
    } else {
        logf_line("       .. SKIPPING vdecClose - the decoder never said the sequence ended, and"
                  " b147 hung in exactly this call");
    }
    s_out = NULL;
    free(decoder_mem);
    free(file);
    logf_line("       callbacks: AUDONE %d, PICOUT %d, SEQDONE %d, ERROR %d, other %d (type %u)",
              s_cb_audone, s_cb_picout, s_cb_seqdone, s_cb_error, s_cb_other,
              (unsigned)s_cb_other_type);
    logf_line("       decoder's own error 0x%08X; GetPicItem refused %d, GetPicture refused %d (0x%08X)",
              (unsigned)s_decoder_error, s_picitem_fail, s_getpicture_fail,
              (unsigned)s_getpicture_error);
    step(out, RC_VDEC_STEP_DONE, "       .. done");
    return ok;
}
