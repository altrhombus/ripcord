/*
 * libripcord - the directory the running program was launched from.
 *
 * Turns argv[0] into a directory prefix an on-device program can use to find a file that travels with
 * it (the log, the pairing record).
 */
#ifndef RC_PROGRAM_DIR_H
#define RC_PROGRAM_DIR_H

#include <stddef.h>

/*
 * The writable root used when argv[0] carries no directory. The default is the 3DS's SD card root; a
 * port whose root differs defines its own at build time. Where the default device does not exist, the
 * only symptom is a file that never appears.
 */
#ifndef RC_PROGRAM_DIR_FALLBACK
#define RC_PROGRAM_DIR_FALLBACK "sdmc:/"
#endif

/*
 * Writes the directory containing argv0 (trailing slash included) into out, NUL-terminated and
 * truncated to fit out_size. Falls back to RC_PROGRAM_DIR_FALLBACK if argv0 is NULL or contains no
 * '/', as when launched over a network loader.
 */
void rc_program_dir(const char *argv0, char *out, size_t out_size);

#endif /* RC_PROGRAM_DIR_H */
