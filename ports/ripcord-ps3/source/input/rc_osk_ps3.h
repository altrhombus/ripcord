/*
 * ripcord-ps3 - asking the user for text, with the console's own keyboard.
 *
 * The system's OSK dialog is asynchronous; this wraps it into one blocking call. Input and output are
 * ASCII, and a character outside ASCII is refused.
 */
#ifndef RC_OSK_PS3_H
#define RC_OSK_PS3_H

#include <stddef.h>

typedef enum {
    RC_OSK_OK = 0,
    RC_OSK_CANCELLED,     /* the user backed out, which is not a failure */
    RC_OSK_UNAVAILABLE,   /* the dialog could not be raised at all */
    RC_OSK_TOO_LONG,      /* what came back does not fit, or is not ASCII */
    RC_OSK_TIMED_OUT
} rc_osk_status;

typedef enum {
    RC_OSK_TEXT = 0,      /* a full keyboard, letters first - addresses */
    RC_OSK_NUMBERS,       /* a keypad only - PINs, which are always eight digits */
    /* Digits first, letters still reachable. For a PSN account id. */
    RC_OSK_DIGITS_FIRST
} rc_osk_kind;

/*
 * Sets what is drawn behind the keyboard. The dialog composites into the application's flip stream, so
 * the hook is called once a frame and must draw and flip. Without one, the existing buffer is flipped.
 */
void rc_osk_set_present_hook(void (*present)(void));

/*
 * Sets what is kept alive while the keyboard is up, such as a control session that must keep answering
 * heartbeats. Called on every pass of the wait loop, before the frame is presented. It must not block.
 * NULL, the default, means nothing.
 */
void rc_osk_set_pump_hook(void (*pump)(void));

/*
 * Raises the keyboard and blocks until the user finishes or backs out. `prompt` is shown above the
 * field and `initial` pre-fills it (either may be NULL). `out` receives NUL-terminated ASCII.
 */
rc_osk_status rc_osk_ask(rc_osk_kind kind, const char *prompt, const char *initial,
                         char *out, size_t out_size);

/* Text for a status, for a caller putting it on the screen. Never NULL. */
const char *rc_osk_status_text(rc_osk_status status);

#endif /* RC_OSK_PS3_H */
