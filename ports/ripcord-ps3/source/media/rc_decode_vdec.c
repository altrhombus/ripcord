#include "rc_decode_vdec.h"

#include <codec/vdec.h>
#include <ppu-asm.h>
#include <ppu_intrinsics.h>
#include <sysmodule/sysmodule.h>

#include <malloc.h>
#include <string.h>

#include "platform/rc_platform.h"
#include "rc_video_ps3.h"
#include "rc_h264_annexb.h"
#include "rc_h264_params.h"

/*
 * Sizes. Each access-unit slot holds one whole frame. Every buffer is 128-byte aligned: see the header.
 *
 * Sixteen slots: eight fills constantly at 60 fps, and every refused submission is a frame the decoder
 * never sees.
 */
#define RC_VDEC_AU_SLOTS 16

/*
 * How long a submission may wait for the decoder's four-deep command queue: one frame at 60 fps.
 * Giving up costs the frame and breaks the reference chain until a keyframe. The wait stays bounded.
 */
#define RC_VDEC_SUBMIT_WAIT_MS 16
/* Matches RC_FRAME_SLOT_BYTES in rc_connect.c: a 1080p keyframe does not fit in 96 KB. */
#define RC_VDEC_AU_BYTES (256 * 1024)
/*
 * Sized for the widest format, which is packed RGB at four bytes a pixel, not YUV420's one and a half.
 * A slot sized for YUV is overrun by every ARGB32 picture, and the console locks up. The guard in the
 * callback tests the size of the format being requested for the same reason.
 */
#define RC_VDEC_PICTURE_BYTES (1920 * 1088 * 4)
#define RC_VDEC_MEM_ALIGN (1024u * 1024u)

static uint8_t s_au[RC_VDEC_AU_SLOTS][RC_VDEC_AU_BYTES] __attribute__((aligned(128)));

/*
 * A ring of four pictures, so the decoder can fill one while the caller is still blitting another, and
 * a burst of announcements at 60 fps does not replace pictures that have not been taken yet.
 */
#define RC_VDEC_PICTURE_SLOTS 4

/* How many pictures the two content samplers look at. They must not run on every frame: see the
 * callback's grid. */
#define RC_VDEC_SAMPLE_PICTURES 8u
static uint8_t s_picture_main[RC_VDEC_PICTURE_SLOTS][RC_VDEC_PICTURE_BYTES] __attribute__((aligned(128)));

/*
 * Where the decoder puts its pictures: RSX local memory when that was asked for and obtained, so the
 * RSX can scale in place, otherwise the static array above. The array is always allocated, so failing
 * to get RSX memory does not mean failing to decode.
 *
 * The Cell reads RSX memory roughly two orders of magnitude more slowly than it writes it, so nothing
 * on the PPE may sample the picture per frame.
 */
static uint8_t *s_picture[RC_VDEC_PICTURE_SLOTS];
static uint32_t s_picture_offset[RC_VDEC_PICTURE_SLOTS];
static int s_picture_in_vram;
static int s_want_vram;

static u32 s_handle;
static void *s_memory;
static int s_open;

static rc_decode_picture_fn s_sink;
static void *s_sink_ctx;
static rc_decode_picture_rgb_fn s_rgb_sink;
static void *s_rgb_sink_ctx;
static rc_decode_live_stats *s_stats;

/* The access-unit ring. The decoder consumes in order, so AUDONE frees the oldest. */
static volatile int s_au_submitted;
static volatile int s_au_done;
static volatile int s_seq_done;

/*
 * Luma sampled in the callback, where the decoder wrote it. Non-zero here with zeros at the consumer
 * means the buffer is not visible to the reading thread; zero here means the write never landed.
 */
static volatile unsigned s_cb_luma_max;
static volatile unsigned s_cb_pictures;

/* The first access unit submitted, and where pictures are written. */
static uint8_t s_first_au[8];
static unsigned s_first_au_len;
static unsigned s_picture_addr;
static int s_level;
static unsigned s_mem_size;

/* What the stream says about itself, read from the first SPS that arrives. */
static int s_sps_profile = -1;
static int s_sps_level = -1;
static int s_sps_max_ref = -1;
/* The stream's colour signalling, from the first SPS. -1 means not stated. */
static int s_sps_full_range = -1;
static int s_sps_matrix = -1;
static unsigned s_level_clamped;
static int s_clamp_safe;
static volatile int s_chain_broken;

/* Submitted units that do not begin with an Annex-B start code, and the largest unit submitted. */
static unsigned s_au_bad_start;
static unsigned s_au_largest;

/* The most NAL units and the most coded slices seen in one access unit. See RC_VDEC_SLICES_WARN. */
static unsigned s_au_max_nals;
static unsigned s_au_max_slices;
/* The most recent slice count as well: the maximum is sticky and cannot show the stream thinning. */
static unsigned s_au_last_slices;

/* Why a frame was lost, counted apart: the ring refusing a submission, the decoder refusing it, or
 * collection failing afterwards. */
static unsigned s_drop_ring_full;
static unsigned s_drop_submit;
static unsigned s_drop_collect;
static unsigned s_drop_too_large;
static int s_drop_submit_error;
static int s_num_spus;
static unsigned s_submit_waits;


static unsigned s_first_nal_seen;
static unsigned s_first_nal_types;   /* first four NAL types of the first unit, packed one per byte */

/* The picture ring: the callback fills at the tail, the caller drains from the head. */
static volatile unsigned s_pic_head;
static volatile unsigned s_pic_tail;
static uint32_t s_pic_offset_of[RC_VDEC_PICTURE_SLOTS];
static uint32_t s_delivered_offset;
static volatile int s_pic_w[RC_VDEC_PICTURE_SLOTS];
static volatile int s_pic_h[RC_VDEC_PICTURE_SLOTS];
static unsigned s_pic_overwritten;

static uint32_t s_callback_opd[2] __attribute__((aligned(8)));

/*
 * The decoder tops out at level 4.2: vdecQueryAttr accepts exactly the level_idc values 10..42. A
 * decoder opened below what a stream declares accepts every access unit, reports no error and produces
 * uniformly black pictures.
 *
 * Lowering the declared level is sound only when the content fits the lower one, and the binding
 * constraint is the decoded picture buffer, not the macroblock rate. The console uses nine reference
 * frames: 32,400 macroblocks of DPB at 720p, inside level 4.0's 32,768, but 73,440 at 1080p against
 * 4.2's 34,816.
 *
 * So the clamp fires only when the stream's own max_num_ref_frames fits the target level's DPB at the
 * stream's own resolution. At 1080p against this console it will not fire.
 */
#define RC_VDEC_MAX_LEVEL 42

/* Table A-1's MaxDpbMbs for level 4.2. */
#define RC_VDEC_MAX_DPB_MBS 34816u

static int clamp_is_safe(const rc_h264_sps *sps)
{
    unsigned mbs;
    unsigned frames;

    if (sps->coded_width == 0u || sps->coded_height == 0u)
        return 0;

    mbs = (sps->coded_width / 16u) * (sps->coded_height / 16u);
    if (mbs == 0u)
        return 0;

    frames = RC_VDEC_MAX_DPB_MBS / mbs;
    if (frames > 16u)
        frames = 16u;                      /* the format's own ceiling */
    return sps->max_num_ref_frames <= frames;
}

static void clamp_level(uint8_t *au, size_t length)
{
    rc_h264_annexb it;
    rc_h264_nal nal;

    rc_h264_annexb_init(&it, au, length);
    while (rc_h264_annexb_next(&it, &nal)) {
        rc_h264_sps sps;
        uint8_t *level_byte;

        if (nal.type != 7 || nal.payload_size < 3u)   /* 7 is an SPS */
            continue;
        if (!rc_h264_sps_parse(nal.payload, nal.payload_size, &sps))
            continue;

        if (s_sps_profile < 0) {
            s_sps_profile = (int)nal.payload[0];
            s_sps_level = (int)nal.payload[2];
            s_sps_max_ref = (int)sps.max_num_ref_frames;
            s_sps_full_range = sps.video_full_range_flag;
            s_sps_matrix = sps.matrix_coefficients;
            s_clamp_safe = clamp_is_safe(&sps);
        }

        if (nal.payload[2] <= RC_VDEC_MAX_LEVEL || !clamp_is_safe(&sps))
            continue;

        /* payload is profile_idc, constraint flags, level_idc: the third byte. The write goes into this
         * file's own copy of the access unit. */
        level_byte = (uint8_t *)(uintptr_t)(nal.payload + 2);
        *level_byte = RC_VDEC_MAX_LEVEL;
        s_level_clamped++;
    }
}

static u32 vdec_callback(u32 handle, u32 msgtype, u32 msgdata, u32 arg)
{
    (void)arg;
    (void)msgdata;

    if (msgtype == VDEC_CALLBACK_AUDONE) {
        s_au_done++;
        return 0;
    }

    if (msgtype == VDEC_CALLBACK_PICOUT) {
        vdecPictureFormat format;
        u32 item_addr = 0;
        int w = 0, h = 0;
        int slot;

        if (vdecGetPicItem(handle, &item_addr) == 0 && item_addr != 0) {
            const vdecPicture *pic = (const vdecPicture *)(uintptr_t)item_addr;

            if (pic->codec_specific_addr != 0) {
                const vdecH264Info *info = (const vdecH264Info *)(uintptr_t)pic->codec_specific_addr;

                w = (int)info->width;
                h = (int)info->height;
            }
        }
        /* Against the size of the format actually being requested - see RC_VDEC_PICTURE_BYTES. */
        {
            long needed = (long)w * (long)h * ((s_rgb_sink != NULL) ? 4 : 3) / ((s_rgb_sink != NULL) ? 1 : 2);

            if (w <= 0 || h <= 0 || needed > RC_VDEC_PICTURE_BYTES) {
                s_drop_too_large++;
                return 0;
            }
        }

        /* The tail of the ring. If it has caught the head, the oldest waiting picture is dropped and
         * counted. */
        if (s_pic_tail - s_pic_head >= (unsigned)RC_VDEC_PICTURE_SLOTS) {
            s_pic_head++;
            s_pic_overwritten++;
        }
        slot = (int)(s_pic_tail % (unsigned)RC_VDEC_PICTURE_SLOTS);

        memset(&format, 0, sizeof(format));
        /* Whichever sink is set decides the format. */
        format.format_type = (s_rgb_sink != NULL) ? VDEC_PICFMT_ARGB32 : VDEC_PICFMT_YUV420P;
        format.color_matrix = VDEC_COLOR_MATRIX_BT709;
        format.alpha = 0xff;

        if (vdecGetPicture(handle, &format, s_picture[slot]) != 0) {
            if (s_stats != NULL)
                s_stats->errors++;
            return 0;
        }

        /*
         * Only for the first few pictures. Left running it is 4,096 PPE loads a frame, and with the
         * picture in RSX local memory that would cost the frame rate.
         */
        if (s_cb_pictures < RC_VDEC_SAMPLE_PICTURES) {
            const uint8_t *py = s_picture[slot];
            int gy, gx;

            for (gy = 0; gy < 64; gy++) {
                size_t base = (size_t)(gy * (h / 64)) * (size_t)w;

                for (gx = 0; gx < 64; gx++) {
                    unsigned sample = py[base + (size_t)(gx * (w / 64))];

                    if (sample > s_cb_luma_max)
                        s_cb_luma_max = sample;
                }
            }
            s_cb_pictures++;
        }

        s_picture_addr = (unsigned)(uintptr_t)s_picture[slot];
        s_pic_offset_of[slot] = s_picture_offset[slot];
        s_pic_w[slot] = w;
        s_pic_h[slot] = h;

        /*
         * The barrier is required. This runs on the library's thread and the consumer on the decode
         * thread; PowerPC is weakly ordered, so without it the consumer can observe the published index
         * before the picture data it refers to, and blits black with every counter reporting success.
         */
        __lwsync();
        s_pic_tail++;        /* published last, and only after the data is visible */
        return 0;
    }

    if (msgtype == VDEC_CALLBACK_SEQDONE) {
        s_seq_done = 1;
        return 0;
    }

    if (msgtype == VDEC_CALLBACK_ERROR && s_stats != NULL) {
        s_stats->last_error = (int)msgdata;
        s_stats->errors++;
    }
    return 0;
}

void rc_decode_vdec_set_sink(rc_decode_picture_fn fn, void *ctx)
{
    s_sink = fn;
    s_sink_ctx = ctx;
}

void rc_decode_vdec_set_rgb_sink(rc_decode_picture_rgb_fn fn, void *ctx)
{
    s_rgb_sink = fn;
    s_rgb_sink_ctx = ctx;
}

int rc_decode_vdec_open(int width, int height)
{
    vdecType type;
    vdecAttr attr;
    vdecConfig config;
    vdecClosure closure;

    /* A picture larger than the output buffers would be written past their end. */
    if ((long)width * (long)height * 4 > RC_VDEC_PICTURE_BYTES)
        return 0;

    if (s_open)
        return 1;

    s_au_submitted = 0;
    s_au_done = 0;
    s_pic_head = 0;
    s_pic_tail = 0;
    s_pic_overwritten = 0;
    s_seq_done = 0;
    s_cb_luma_max = 0;
    s_cb_pictures = 0;
    s_sps_profile = -1;
    s_sps_level = -1;
    s_sps_max_ref = -1;
    s_sps_full_range = -1;
    s_sps_matrix = -1;
    s_level_clamped = 0;
    s_clamp_safe = 0;
    s_au_bad_start = 0;
    s_au_largest = 0;
    s_au_max_nals = 0;
    s_au_max_slices = 0;
    s_au_last_slices = 0;
    s_drop_ring_full = 0;
    s_drop_submit = 0;
    s_drop_collect = 0;
    s_drop_too_large = 0;
    s_drop_submit_error = 0;
    s_submit_waits = 0;
    s_chain_broken = 0;
    s_first_nal_types = 0;
    s_first_nal_seen = 0;

    if (sysModuleLoad(SYSMODULE_VDEC_H264) != 0)
        return 0;

    memset(&type, 0, sizeof(type));
    memset(&attr, 0, sizeof(attr));
    type.codec_type = VDEC_CODEC_TYPE_H264;
    /*
     * The highest level the console accepts, not one chosen from the resolution. A decoder opened high
     * decodes anything below it; one opened below the stream's level reports no error and produces
     * black pictures. The cost is memory reserved up front.
     */
    type.profile_level = 42u;

    if (vdecQueryAttr(&type, &attr) != 0)
        return 0;
    s_level = (int)type.profile_level;
    s_mem_size = (unsigned)attr.mem_size;

    {
        int i;

        /* The fallback is wired first, so every later failure leaves valid pointers. */
        for (i = 0; i < RC_VDEC_PICTURE_SLOTS; i++) {
            s_picture[i] = s_picture_main[i];
            s_picture_offset[i] = 0u;
        }
        s_picture_in_vram = 0;

        if (s_want_vram) {
            uint8_t *p[RC_VDEC_PICTURE_SLOTS];
            uint32_t off[RC_VDEC_PICTURE_SLOTS];
            int got = 0;

            for (i = 0; i < RC_VDEC_PICTURE_SLOTS; i++) {
                p[i] = (uint8_t *)rc_video_alloc_rsx(RC_VDEC_PICTURE_BYTES, &off[i]);
                if (p[i] == NULL)
                    break;
                got++;
            }
            /* All or nothing, so the blit path never has to ask where a picture came from. PSL1GHT's
             * RSX heap has no free, so a partial allocation is left. */
            if (got == RC_VDEC_PICTURE_SLOTS) {
                for (i = 0; i < RC_VDEC_PICTURE_SLOTS; i++) {
                    s_picture[i] = p[i];
                    s_picture_offset[i] = off[i];
                }
                s_picture_in_vram = 1;
            }
        }
    }

    s_memory = memalign(RC_VDEC_MEM_ALIGN, attr.mem_size);
    if (s_memory == NULL)
        return 0;

    memset(&config, 0, sizeof(config));
    config.mem_addr = (u32)(uintptr_t)s_memory;
    config.mem_size = attr.mem_size;
    config.ppu_thread_prio = 1000;
    config.ppu_thread_stack_size = 256u * 1024u;
    config.spu_thread_prio = 200;
    /*
     * Three SPEs. One decodes about 41 frames a second against 60 arriving. Two refuse the largest
     * frames at 720p60, and a refusal breaks the reference chain until a keyframe. The third comes
     * from the colour converter, which only scales when the decoder produces RGB.
     */
    config.num_spus = 3;
    s_num_spus = (int)config.num_spus;

    memset(&closure, 0, sizeof(closure));
    /* A 32-bit {entry, toc} descriptor, not GCC's 64-bit one. See rc_vdec_probe.c. */
    closure.fn = (u32)__build_opd32(vdec_callback, s_callback_opd);
    closure.arg = 0;

    if (vdecOpen(&type, &config, &closure, &s_handle) != 0) {
        free(s_memory);
        s_memory = NULL;
        return 0;
    }
    if (vdecStartSequence(s_handle) != 0) {
        (void)vdecClose(s_handle);
        free(s_memory);
        s_memory = NULL;
        return 0;
    }

    s_open = 1;
    return 1;
}

unsigned rc_decode_vdec_callback_luma_max(void)
{
    return s_cb_luma_max;
}

unsigned rc_decode_vdec_callback_pictures(void)
{
    return s_cb_pictures;
}

int rc_decode_vdec_level(void)
{
    return s_level;
}

int rc_decode_vdec_num_spus(void)
{
    return s_num_spus;
}

unsigned rc_decode_vdec_mem_size(void)
{
    return s_mem_size;
}

int rc_decode_vdec_sps_profile(void) { return s_sps_profile; }
int rc_decode_vdec_sps_level(void)   { return s_sps_level; }
int rc_decode_vdec_sps_max_ref(void) { return s_sps_max_ref; }
int rc_decode_vdec_sps_full_range(void) { return s_sps_full_range; }
int rc_decode_vdec_sps_matrix(void) { return s_sps_matrix; }
unsigned rc_decode_vdec_level_clamped(void) { return s_level_clamped; }
int rc_decode_vdec_clamp_safe(void) { return s_clamp_safe; }
unsigned rc_decode_vdec_au_bad_start(void) { return s_au_bad_start; }
unsigned rc_decode_vdec_au_largest(void) { return s_au_largest; }
unsigned rc_decode_vdec_au_max_nals(void) { return s_au_max_nals; }
unsigned rc_decode_vdec_au_max_slices(void) { return s_au_max_slices; }
unsigned rc_decode_vdec_au_last_slices(void) { return s_au_last_slices; }
unsigned rc_decode_vdec_drop_ring_full(void) { return s_drop_ring_full; }
unsigned rc_decode_vdec_drop_submit(void) { return s_drop_submit; }
int rc_decode_vdec_drop_submit_error(void) { return s_drop_submit_error; }
unsigned rc_decode_vdec_submit_waits(void) { return s_submit_waits; }
unsigned rc_decode_vdec_drop_collect(void) { return s_drop_collect + s_drop_too_large; }
unsigned rc_decode_vdec_pictures_overwritten(void) { return s_pic_overwritten; }

int rc_decode_vdec_take_chain_broken(void)
{
    int broken = s_chain_broken;

    s_chain_broken = 0;
    return broken;
}
unsigned rc_decode_vdec_first_nal_types(void) { return s_first_nal_types; }

unsigned rc_decode_vdec_picture_addr(void)
{
    return s_picture_addr;
}

unsigned rc_decode_vdec_first_au(uint8_t out[8])
{
    memcpy(out, s_first_au, sizeof(s_first_au));
    return s_first_au_len;
}

int rc_decode_vdec_feed(const uint8_t *access_unit, size_t length, rc_decode_live_stats *stats)
{
    int delivered = 0;

    if (!s_open || stats == NULL)
        return 0;
    s_stats = stats;

    if (access_unit != NULL && length > 0u && length <= RC_VDEC_AU_BYTES) {
        int in_flight = s_au_submitted - s_au_done;

        /* A full ring drops the unit and does not wait: the caller is the decode thread, and blocking
         * it would stop the deliveries that free a slot. */
        if (in_flight < RC_VDEC_AU_SLOTS) {
            int slot = s_au_submitted % RC_VDEC_AU_SLOTS;
            vdecAU info;
            uint64_t t0;

            memcpy(s_au[slot], access_unit, length);
            clamp_level(s_au[slot], length);

            if (length > s_au_largest)
                s_au_largest = (unsigned)length;

            {
                rc_h264_annexb scan;
                rc_h264_nal one;
                unsigned nals = 0;
                unsigned slices = 0;

                rc_h264_annexb_init(&scan, s_au[slot], length);
                while (rc_h264_annexb_next(&scan, &one)) {
                    /* Only for the first access unit, and only its first four NALs. The guard is on the
                     * unit, not on the packed value. */
                    if (s_first_nal_seen == 0u && nals < 4u)
                        s_first_nal_types |= ((unsigned)one.type & 0xffu) << (8u * (3u - nals));
                    nals++;
                    if (one.type == 1u || one.type == 5u)   /* coded slices */
                        slices++;
                }
                s_first_nal_seen = 1u;
                if (nals > s_au_max_nals)
                    s_au_max_nals = nals;
                s_au_last_slices = slices;
                if (slices > s_au_max_slices)
                    s_au_max_slices = slices;
            }
            if (length < 4u
                || !((access_unit[0] == 0 && access_unit[1] == 0 && access_unit[2] == 0
                      && access_unit[3] == 1)
                     || (access_unit[0] == 0 && access_unit[1] == 0 && access_unit[2] == 1)))
                s_au_bad_start++;
            if (s_first_au_len == 0u) {
                memcpy(s_first_au, access_unit, sizeof(s_first_au));
                s_first_au_len = (unsigned)length;
            }

            memset(&info, 0, sizeof(info));
            info.packet_addr = (u32)(uintptr_t)s_au[slot];
            info.packet_size = (u32)length;
            info.pts.low = VDEC_TS_INVALID;
            info.pts.hi = VDEC_TS_INVALID;
            info.dts.low = VDEC_TS_INVALID;
            info.dts.hi = VDEC_TS_INVALID;

            stats->frames_in++;
            t0 = rc_tick();
            {
                /* BUSY is back-pressure, not a failure: the decoder's command queue is four deep. Wait
                 * briefly and retry. */
                s32 rc = vdecDecodeAu(s_handle, VDEC_DECODER_MODE_NORMAL, &info);
                int waited = 0;

                while (rc == (s32)VDEC_ERROR_BUSY && waited < RC_VDEC_SUBMIT_WAIT_MS) {
                    rc_sleep_ms(1u);
                    waited++;
                    rc = vdecDecodeAu(s_handle, VDEC_DECODER_MODE_NORMAL, &info);
                }
                if (waited > 0)
                    s_submit_waits++;

                if (rc == 0) {
                    s_au_submitted++;
                } else {
                    s_drop_submit++;
                    s_drop_submit_error = (int)rc;
                    stats->errors++;
                    s_chain_broken = 1;
                }
            }
            stats->decode_ticks += rc_tick() - t0;
        } else {
            /* The ring is full: the decoder has not finished with any slot. The drop breaks the
             * reference chain as packet loss does, so the stream needs a keyframe. */
            s_drop_ring_full++;
            stats->errors++;
            s_chain_broken = 1;
        }
    }

    /*
     * Everything the decoder has finished, not just the newest, handed to the sink on this thread.
     * Announcements arrive in bursts, and taking one per call leaves the rest to be overwritten.
     */
    while (s_pic_head != s_pic_tail) {
        unsigned slot = s_pic_head % (unsigned)RC_VDEC_PICTURE_SLOTS;
        const uint8_t *y;
        const uint8_t *u;
        const uint8_t *v;
        int w, h;

        /* Pairs with the __lwsync in the callback: the tail was published after the data, so do not
         * read the data before observing the tail. */
        __lwsync();
        w = s_pic_w[slot];
        h = s_pic_h[slot];
        y = s_picture[slot];
        u = y + (size_t)w * (size_t)h;
        v = u + (size_t)(w / 2) * (size_t)(h / 2);

        /* Sampled before it is handed on, to tell a picture from a black rectangle. First few pictures
         * only, as in the callback. */
        if (stats->pictures_out < (int)RC_VDEC_SAMPLE_PICTURES) {
            int i;

            for (i = 0; i < 256; i++) {
                size_t at = ((size_t)h / 2u) * (size_t)w + (size_t)(i * (w / 256));
                unsigned sample = y[at];

                if (stats->pictures_out == 0 && i == 0) {
                    stats->luma_min = sample;
                    stats->luma_max = sample;
                }
                if (sample < stats->luma_min)
                    stats->luma_min = sample;
                if (sample > stats->luma_max)
                    stats->luma_max = sample;
            }
        }

        stats->width = w;
        stats->height = h;
        stats->pictures_out++;
        s_delivered_offset = s_pic_offset_of[slot];
        if (s_rgb_sink != NULL)
            s_rgb_sink(s_rgb_sink_ctx, y, w * 4, w, h);
        else if (s_sink != NULL)
            s_sink(s_sink_ctx, y, u, v, w, w / 2, w, h);

        s_pic_head++;
        delivered = 1;
    }

    return delivered;
}

void rc_decode_vdec_close(void)
{
    if (!s_open)
        return;

    /*
     * EndSequence completes on a callback, and vdecClose before that callback arrives hangs the
     * console. The wait is bounded, and Close is skipped if the decoder never says it finished.
     */
    s_seq_done = 0;
    (void)vdecEndSequence(s_handle);
    {
        int waited = 0;

        while (!s_seq_done && waited < 1000) {
            rc_sleep_ms(5u);
            waited += 5;
        }
    }
    if (s_seq_done)
        (void)vdecClose(s_handle);

    free(s_memory);
    s_memory = NULL;
    s_open = 0;
    s_sink = NULL;
    s_stats = NULL;
}

/* Must be called before open. It is only a request: rc_decode_vdec_picture_in_vram says what happened. */
void rc_decode_vdec_want_vram(int on)
{
    s_want_vram = on;
}

int rc_decode_vdec_picture_in_vram(void)
{
    return s_picture_in_vram;
}

/* The RSX offset of the picture being delivered. Valid only inside a sink callback; 0 when the pictures
 * are in main memory. */

uint32_t rc_decode_vdec_delivered_offset(void)
{
    return s_delivered_offset;
}
