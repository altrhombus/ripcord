/*
 * ripcord-ps3 - reading this console's own PSN account id.
 *
 * Registration needs the account id; reading it here saves typing it on the on-screen keyboard.
 * PSL1GHT has no NP bindings, so it is read from the filesystem. The probe finds where the console
 * keeps it by searching for an id the pairing record already holds.
 *
 * Never log the value in any form: not the account id, the bytes around it, or a filename. The probe
 * reports a directory, an index, an offset and a byte order.
 */
#ifndef RC_ACCOUNT_PS3_H
#define RC_ACCOUNT_PS3_H

#include <stddef.h>

/*
 * The id is in /dev_hdd0/home/<user>/np_cache.dat (248 bytes), a big-endian uint64 at offset 0. The
 * signed-in user's directory is found by matching the current user's name against each directory's
 * `localusername` file.
 */
typedef enum {
    RC_ACCOUNT_OK = 0,
    RC_ACCOUNT_NO_NP,          /* the console says this user has no PSN account linked */
    RC_ACCOUNT_NO_USER,        /* no local user directory matched the signed-in user   */
    RC_ACCOUNT_NO_FILE,        /* ...and it has no np_cache.dat at all                 */
    RC_ACCOUNT_UNREADABLE,     /* ...it has one and it would not give up eight bytes   */
    RC_ACCOUNT_IMPLAUSIBLE     /* it was read and does not look like an account id     */
} rc_account_status;

/*
 * Reads this console's own PSN account id as a decimal string. `out` needs 21 bytes. Callers must not
 * log the value; it belongs only in the pairing record.
 */
rc_account_status rc_account_read(char *out, size_t size);

/* For a caller putting the reason on a screen. Never NULL. */
const char *rc_account_status_text(rc_account_status status);

#define RC_ACCOUNT_HIT_PATH_MAX 96

typedef struct {
    /* SYSUTIL_SYSTEMPARAM_ID_CURRENT_USER_HAS_NP_ACCOUNT: whether this user has a PSN account. */
    int has_np_account;      /* 1, 0, or -1 when the call itself failed */
    int has_np_account_rc;

    int searched;            /* the probe ran - a known account id was supplied */
    int home_users;          /* how many local users /dev_hdd0/home holds */
    int dirs_walked;
    int files_scanned;
    int files_too_big;       /* skipped by the size cap, so a miss is not mistaken for absence */
    int read_errors;

    int hits;                /* files carrying the account id */

    /* The first hit. */
    char     hit_path[RC_ACCOUNT_HIT_PATH_MAX];  /* directory and an index, never a filename */
    unsigned hit_offset;
    int      hit_big_endian; /* 1 = stored big-endian, 0 = little */
    unsigned hit_file_size;
} rc_account_probe;

/*
 * Searches the console's storage for `known_account_id` (the decimal string from the pairing record) as
 * an eight-byte integer in either byte order. `out` is filled either way.
 */
void rc_account_probe_run(const char *known_account_id, rc_account_probe *out);

#endif /* RC_ACCOUNT_PS3_H */
