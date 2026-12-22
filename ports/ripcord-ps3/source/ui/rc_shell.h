/*
 * ripcord-ps3 - the home screen and the settings screen.
 *
 * Owns the two screens and the loop that turns a d-pad into a cursor. The drawing primitives are
 * rc_overlay's and the list arithmetic is ports/libripcord/ui/rc_menu.c's. It draws onto the overlay's
 * surface in main memory, which is copied to video memory once a frame.
 */
#ifndef RC_SHELL_H
#define RC_SHELL_H

typedef enum {
    RC_SHELL_QUIT = 0,   /* the person asked to leave */
    RC_SHELL_CONNECT     /* ...or to stream, with a pairing record in place */
} rc_shell_action;

/*
 * Runs the home screen until one of those two things is chosen, and returns it. It does not connect.
 * `dirs` is the same ordered list of candidate directories the rest of the program uses to find
 * "pairing.txt".
 */
rc_shell_action rc_shell_run(const char *const *dirs, int dir_count);

#endif /* RC_SHELL_H */
