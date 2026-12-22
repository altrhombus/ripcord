/*
 * ripcord-ps3 - the two-button chord state machine (rc_chord.c), exercised on the host.
 *
 * The buttons are named as the wire sees them (Options/Create); on the pad they are START/SELECT. Every
 * case drives rc_chord_apply step by step and asserts what the console would receive.
 */
#include "../source/input/rc_chord.h"
#include "../../libripcord/input/halyard_input.h"

#include <stdio.h>
#include <string.h>

static int g_passed;
static int g_failed;

#define CHECK(cond, ...) do { \
    if (cond) { g_passed++; } \
    else { g_failed++; printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } \
} while (0)

#define CHORD (HALYARD_PAD_OPTIONS | HALYARD_PAD_CREATE)
#define A HALYARD_PAD_OPTIONS   /* START on the pad */
#define B HALYARD_PAD_CREATE    /* SELECT on the pad */

/* A lone tap still reaches the console: withheld while held inside the window, then replayed briefly
 * once released. */
static void test_lone_tap_is_replayed(void)
{
    rc_chord c;
    memset(&c, 0, sizeof(c));

    /* t=0: A goes down. Withheld - it could be the start of a chord. */
    CHECK(rc_chord_apply(&c, CHORD, A, 0u) == 0u, "a lone press is withheld inside the window");
    /* t=100: still held, still inside the window, still withheld. */
    CHECK(rc_chord_apply(&c, CHORD, A, 100u) == 0u, "and stays withheld while held inside the window");
    /* t=150: released as a tap. From here it is replayed. */
    CHECK((rc_chord_apply(&c, CHORD, 0u, 150u) & A) == A, "a tap released inside the window is replayed");
    /* t=200: replay still active (started at 150, lasts RC_CHORD_REPLAY_MS). */
    CHECK((rc_chord_apply(&c, CHORD, 0u, 200u) & A) == A, "the replay outlives the release briefly");
    /* well past the replay window: gone. */
    CHECK((rc_chord_apply(&c, CHORD, 0u, 150u + RC_CHORD_REPLAY_MS + 1u) & A) == 0u,
          "and then it stops - a tap is a tap, not a hold");
    CHECK(c.edges == 0u, "a lone tap is not a chord");
}

/* Both buttons together fire the chord once, and neither reaches the console. */
static void test_chord_fires_and_swallows(void)
{
    rc_chord c;
    memset(&c, 0, sizeof(c));

    CHECK(rc_chord_apply(&c, CHORD, A, 0u) == 0u, "first button withheld");
    /* t=40: the partner arrives inside the window - the chord. */
    CHECK(rc_chord_apply(&c, CHORD, CHORD, 40u) == 0u, "both buttons together reach the console as nothing");
    CHECK(c.edges == 1u, "the chord completed once");
    /* Holding it does not re-fire. */
    CHECK(rc_chord_apply(&c, CHORD, CHORD, 60u) == 0u, "still swallowed while held");
    CHECK(c.edges == 1u, "and does not count again while held");
}

/* Releasing the chord one thumb at a time leaves no stray press: the latch swallows both buttons until
 * both are up. */
static void test_staggered_release_leaves_nothing(void)
{
    rc_chord c;
    memset(&c, 0, sizeof(c));

    (void)rc_chord_apply(&c, CHORD, A, 0u);
    (void)rc_chord_apply(&c, CHORD, CHORD, 30u);   /* chord fires */
    CHECK(c.edges == 1u, "chord fired");
    /* Release A, keep B down: B must NOT travel, and must NOT be replayed later. */
    CHECK(rc_chord_apply(&c, CHORD, B, 60u) == 0u, "the button still down after a chord is swallowed");
    /* Release B too: both up, nothing sent, nothing replayed. */
    CHECK(rc_chord_apply(&c, CHORD, 0u, 90u) == 0u, "and releasing the second leaves no stray press");
    CHECK(rc_chord_apply(&c, CHORD, 0u, 300u) == 0u, "still nothing, well past any window");
    CHECK(c.edges == 1u, "the staggered release did not fire a second chord");
}

/* A fumbled chord (one button, a long pause, then the other) lets the first button through after the
 * window and still fires the chord. */
static void test_fumbled_chord_leaks_the_first_then_fires(void)
{
    rc_chord c;
    memset(&c, 0, sizeof(c));

    CHECK(rc_chord_apply(&c, CHORD, A, 0u) == 0u, "first button withheld at once");
    /* Past the window with only A held: it now travels. */
    CHECK((rc_chord_apply(&c, CHORD, A, RC_CHORD_WINDOW_MS + 10u) & A) == A,
          "after the window a still-held lone button travels - it was not a chord in time");
    /* Now the partner arrives late: the chord still fires. */
    CHECK(rc_chord_apply(&c, CHORD, CHORD, RC_CHORD_WINDOW_MS + 50u) == 0u,
          "the late partner still forms the chord");
    CHECK(c.edges == 1u, "and it counts");
}

/* A button that is not part of the chord always passes straight through. */
static void test_unrelated_button_untouched(void)
{
    rc_chord c;
    memset(&c, 0, sizeof(c));

    CHECK(rc_chord_apply(&c, CHORD, HALYARD_PAD_CROSS, 0u) == HALYARD_PAD_CROSS,
          "an unrelated button is passed through unchanged");
    /* Even while a chord button is pending, the unrelated one is untouched and the chord one withheld. */
    CHECK(rc_chord_apply(&c, CHORD, (uint32_t)(HALYARD_PAD_CROSS | A), 20u) == HALYARD_PAD_CROSS,
          "a pending chord button is withheld but the unrelated one still travels");
    CHECK(c.edges == 0u, "no chord from one button plus an unrelated one");
}

int main(void)
{
    test_lone_tap_is_replayed();
    test_chord_fires_and_swallows();
    test_staggered_release_leaves_nothing();
    test_fumbled_chord_leaks_the_first_then_fires();
    test_unrelated_button_untouched();

    if (g_failed != 0) {
        printf("chord: %d passed, %d failed\n", g_passed, g_failed);
        return 1;
    }
    printf("chord: %d passed, 0 failed\n", g_passed);
    return 0;
}
