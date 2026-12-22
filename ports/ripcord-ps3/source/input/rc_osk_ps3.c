/* See rc_osk_ps3.h. */
#include "rc_osk_ps3.h"

#include "rc_log.h"

#include <ppu-asm.h>

#include "rc_platform.h"
#include "rc_video_ps3.h"

#include <sys/memory.h>
#include <sysutil/osk.h>
#include <sysutil/sysutil.h>

#include <string.h>


/*
 * How long to wait for the user. It exists only so a dialog that never reports back cannot hang the
 * program. Generous: a PSN account id is nineteen digits entered with a controller.
 */
#define RC_OSK_TIMEOUT_MS 240000u

#define RC_OSK_MAX_CHARS 64

static u16 s_message[RC_OSK_MAX_CHARS + 1];
static u16 s_initial[RC_OSK_MAX_CHARS + 1];
static u16 s_result[RC_OSK_MAX_CHARS + 1];

static unsigned s_container_bytes;

/* Draws behind the keyboard, once a frame while it is up. */
static void (*s_present)(void);

void rc_osk_set_present_hook(void (*present)(void))
{
    s_present = present;
}

/* Called on every pass of the wait loop, so the caller's control session stays answered. */
static void (*s_pump)(void);

void rc_osk_set_pump_hook(void (*pump)(void))
{
    s_pump = pump;
}
static volatile int s_done;
static volatile int s_finished;   /* the user closed it; the text has not been collected yet */

/* The unload's own return structure and the buffer it may fill. Static because the unload is
 * asynchronous and may write to it after the call returns. */
static oskCallbackReturnParam s_unload_result;
static u16 s_unload_text[RC_OSK_MAX_CHARS + 1];
static volatile int s_cancelled;

const char *rc_osk_status_text(rc_osk_status status)
{
    switch (status) {
    case RC_OSK_OK:          return "ok";
    case RC_OSK_CANCELLED:   return "cancelled";
    case RC_OSK_UNAVAILABLE: return "the keyboard could not be shown";
    case RC_OSK_TOO_LONG:    return "that is too long, or has characters this cannot use";
    case RC_OSK_TIMED_OUT:   return "the keyboard was left open too long";
    default:                 return "?";
    }
}

/* ASCII to UTF-16 and back. narrow refuses anything outside ASCII, or longer than the output. */
static void widen(const char *in, u16 *out, size_t out_chars)
{
    size_t i = 0;

    if (in != NULL) {
        for (; in[i] != '\0' && i + 1u < out_chars; i++)
            out[i] = (u16)(unsigned char)in[i];
    }
    out[i] = 0u;
}

static int narrow(const u16 *in, char *out, size_t out_size)
{
    size_t i;

    for (i = 0; in[i] != 0u; i++) {
        if (i + 1u >= out_size)
            return 0;
        if (in[i] > 0x7fu)
            return 0;
        out[i] = (char)in[i];
    }
    out[i] = '\0';
    return 1;
}

/*
 * Every event received is recorded here and logged afterwards by the pump loop: this runs inside a
 * system callback, and rc_log opens and writes a file.
 */
#define RC_OSK_EVENT_LOG 16
static volatile unsigned s_events[RC_OSK_EVENT_LOG];
static volatile unsigned s_event_count;

static void handle_event(u64 status);

/* The one callback. It records events and sets flags, and must not call into the OSK. */
static void osk_event(u64 status, u64 param, void *user)
{
    (void)param;
    (void)user;
    handle_event(status);
}

static void handle_event(u64 status)
{
    if (s_event_count < RC_OSK_EVENT_LOG)
        s_events[s_event_count] = (unsigned)status;
    s_event_count++;

    /*
     * Only records. Calling the dialog's own API from inside its event delivery re-enters the library;
     * when the teardown was done from here, UNLOADED never arrived. The work happens in the pump loop.
     */
    switch (status) {
    case SYSUTIL_OSK_INPUT_CANCELED:
        s_cancelled = 1;
        s_finished = 1;
        break;
    case SYSUTIL_OSK_DONE:
        s_finished = 1;
        break;
    case SYSUTIL_OSK_UNLOADED:
        s_done = 1;
        break;
    default:
        break;
    }
}

rc_osk_status rc_osk_ask(rc_osk_kind kind, const char *prompt, const char *initial,
                         char *out, size_t out_size)
{
    sys_mem_container_t container = 0;
    oskParam param;
    oskInputFieldInfo field;
    uint64_t deadline;
    rc_osk_status status = RC_OSK_UNAVAILABLE;

    if (out == NULL || out_size == 0u)
        return RC_OSK_UNAVAILABLE;
    out[0] = '\0';

    widen(prompt, s_message, RC_OSK_MAX_CHARS + 1u);
    widen(initial, s_initial, RC_OSK_MAX_CHARS + 1u);
    memset(s_result, 0, sizeof(s_result));
    /*
     * Cleared on every call. The teardown's copy is copied over s_result whole and narrow() reads to the
     * first NUL, so a shorter entry could otherwise show the tail of a longer one before it.
     */
    memset(s_unload_text, 0, sizeof(s_unload_text));

    memset(&field, 0, sizeof(field));
    field.message = s_message;
    field.startText = s_initial;
    field.maxLength = (s32)((out_size - 1u < RC_OSK_MAX_CHARS) ? out_size - 1u : RC_OSK_MAX_CHARS);

    s_done = 0;
    s_finished = 0;
    s_cancelled = 0;
    s_container_bytes = 0u;
    s_event_count = 0u;

    {
        s32 rc = sysUtilRegisterCallback(SYSUTIL_EVENT_SLOT0, osk_event, NULL);

        if (rc != 0) {
            rc_log("osk:   sysUtilRegisterCallback refused (0x%08X)\n", (unsigned)rc);
            return RC_OSK_UNAVAILABLE;
        }
        /* One registration. PSL1GHT's plain wrapper delivers every event, and a second registration
         * would run the DONE handler twice. */
    }

    /*
     * The container size is swept, eight megabytes down to one. The load error seen with a one-megabyte
     * container was 0x8002B504, a parameter error, whatever the other parameters were.
     */
    {
        static const unsigned kSizes[] = {
            8u * 1024u * 1024u, 4u * 1024u * 1024u, 2u * 1024u * 1024u, 1024u * 1024u
        };
        unsigned i;
        s32 rc = -1;

        for (i = 0u; i < sizeof(kSizes) / sizeof(kSizes[0]) && rc != 0; i++) {
            oskPoint point;

            if (sysMemContainerCreate(&container, kSizes[i]) != 0) {
                rc_log("osk:   no container of %u bytes\n", kSizes[i]);
                continue;
            }

            memset(&param, 0, sizeof(param));
            param.allowedPanels = (kind == RC_OSK_NUMBERS)
                ? OSK_PANEL_TYPE_NUMERAL
                : (OSK_PANEL_TYPE_ALPHABET | OSK_PANEL_TYPE_NUMERAL);
            param.firstViewPanel = (kind == RC_OSK_TEXT) ? OSK_PANEL_TYPE_ALPHABET
                                                         : OSK_PANEL_TYPE_NUMERAL;
            point.x = 0.0f;
            point.y = 0.0f;
            param.controlPoint = point;
            param.prohibitFlags = OSK_PROHIBIT_RETURN;

            oskSetKeyLayoutOption(OSK_10KEY_PANEL | OSK_FULLKEY_PANEL);
            oskSetInitialInputDevice(OSK_DEVICE_PAD);
            oskSetDeviceMask(OSK_DEVICE_MASK_PAD);

            rc = oskLoadAsync(container, &param, &field);
            if (rc == 0) {
                s_container_bytes = kSizes[i];
                rc_log("osk:   dialog raised with a %u byte container\n", kSizes[i]);
                break;
            }
            rc_log("osk:   refused (0x%08X) with a %u byte container\n", (unsigned)rc, kSizes[i]);
            sysMemContainerDestroy(container);
            container = 0;
        }

        if (rc != 0) {
            sysUtilUnregisterCallback(SYSUTIL_EVENT_SLOT0);
            return RC_OSK_UNAVAILABLE;
        }
    }

    /*
     * Pump, and keep presenting. sysUtilCheckCallback delivers the events above. The dialog composites
     * into the application's flip stream, so an application that stops presenting stops the dialog
     * appearing at all.
     */
    deadline = rc_time_ms() + RC_OSK_TIMEOUT_MS;
    {
        int collected = 0;

        while (!s_done && rc_time_ms() < deadline) {
            sysUtilCheckCallback();

            /* Collected and torn down here, once, outside the callback. The text is read before the
             * unload, which takes the dialog's buffer away. */
            if (s_finished && !collected) {
                oskCallbackReturnParam result;
                s32 got;

                collected = 1;
                memset(&result, 0, sizeof(result));
                result.str = s_result;
                /* `len` is set before the call as well as read after it: whether it is an
                 * out-parameter or an in-out capacity is not documented. */
                result.len = (s32)RC_OSK_MAX_CHARS;
                got = oskGetInputText(&result);

                /*
                 * A call that refused and a call that reported a result other than OK are logged
                 * separately. res is OSK_OK, OSK_CANCELED, OSK_ABORT or OSK_NO_TEXT, and the last is a
                 * dialog that came back empty, not one that was dismissed.
                 */
                rc_log("osk:   getInputText -> 0x%08X, res %d, len %d\n",
                       (unsigned)got, (int)result.res, (int)result.len);
                if (got != 0 || result.res != OSK_OK)
                    s_cancelled = 1;

                /*
                 * The unload's return parameter may be where the text is: it is the same structure
                 * oskGetInputText fills, and nothing documents which the library intends. Both are
                 * captured and reported; whichever says OK is used.
                 */
                memset(&s_unload_result, 0, sizeof(s_unload_result));
                s_unload_result.str = s_unload_text;
                s_unload_result.len = (s32)RC_OSK_MAX_CHARS;
                oskUnloadAsync(&s_unload_result);
            }

            /* Before the frame, not after it: the present hook flips, and a flip waits for the
             * display. */
            if (s_pump != NULL)
                s_pump();

            if (s_present != NULL)
                s_present();
            else
                rc_video_flip();
            rc_sleep_ms(16u);
        }
    }

    sysUtilUnregisterCallback(SYSUTIL_EVENT_SLOT0);
    if (s_container_bytes != 0u)
        sysMemContainerDestroy(container);

    /*
     * What arrived, whatever the outcome. Expected: 0x0502 loaded, 0x0503 done, 0x0504 unloaded, and
     * 0x0505/0x0506 for entered and cancelled. An empty list means the callback never ran; unfamiliar
     * numbers mean it ran and this code does not recognise them.
     */
    {
        unsigned i;
        unsigned shown = (s_event_count < RC_OSK_EVENT_LOG) ? s_event_count : RC_OSK_EVENT_LOG;

        if (s_event_count == 0u) {
            rc_log("osk:   NO events arrived at all - the callback was never invoked\n");
        } else {
            rc_log("osk:   %u event(s):", s_event_count);
            for (i = 0u; i < shown; i++)
                rc_log(" 0x%04X", s_events[i]);
            rc_log("\n");
        }
    }

    rc_log("osk:   unload -> res %d, len %d\n", (int)s_unload_result.res, (int)s_unload_result.len);

    /* If the read refused but the teardown reported a result, take the teardown's. */
    if (s_cancelled && s_unload_result.res == OSK_OK && s_unload_result.len > 0) {
        rc_log("osk:   the TEARDOWN carried the text, not the read\n");
        memcpy(s_result, s_unload_text, sizeof(s_result));
        s_cancelled = 0;
    }

    if (!s_done) {
        rc_log("osk:   no completion event in %u ms\n", (unsigned)RC_OSK_TIMEOUT_MS);
        return RC_OSK_TIMED_OUT;
    }
    if (s_cancelled)
        return RC_OSK_CANCELLED;
    status = narrow(s_result, out, out_size) ? RC_OSK_OK : RC_OSK_TOO_LONG;
    return status;
}
