/*
 * ripcord - PIN registration, end to end.
 *
 * Assembles the key exchange (halyard_registration.h), the wire shape (halyard_regist_message.h) and
 * the search probe (halyard_control_arm.h), and is the only one of them that opens a socket.
 *
 * The console answers a wrong PIN, a wrong transport, an unrecognised client and a stale search probe
 * with the same 403 and the same generic application reason. The statuses below distinguish what this
 * side can, and carry the console's own reason when it gives one.
 */
#ifndef HALYARD_REGIST_FLOW_H
#define HALYARD_REGIST_FLOW_H

#include "halyard_regist_message.h"

#include <stddef.h>
#include <stdint.h>

typedef enum {
    HALYARD_REGIST_OK = 0,

    /* Before anything is sent. */
    HALYARD_REGIST_ERR_NO_TABLES,      /* this build carries no registration constants     */
    HALYARD_REGIST_ERR_BAD_PARAMS,     /* a missing host, account id or client address      */
    HALYARD_REGIST_ERR_NO_RANDOM,      /* the platform could not produce random bytes       */

    /* Reaching the console. */
    HALYARD_REGIST_ERR_CONNECT,        /* TCP 9295 refused or unreachable                   */
    HALYARD_REGIST_ERR_SEND,
    HALYARD_REGIST_ERR_NO_REPLY,       /* connected, then silence                           */

    /* The console answered. */
    HALYARD_REGIST_ERR_MALFORMED,      /* not an HTTP response this understands             */
    HALYARD_REGIST_ERR_REFUSED,        /* a non-2xx status; http_status and reason say more */
    HALYARD_REGIST_ERR_BAD_RECORD      /* 2xx, but the decrypted body is not a pairing record:
                                        * not a wrong PIN, which the console refuses (403,
                                        * 80108b09) */
} halyard_regist_status;

/* A short, user-facing sentence for a status. Never NULL. */
const char *halyard_regist_status_text(halyard_regist_status status);

typedef struct {
    char     host[64];        /* the console, dotted quad */
    int      is_ps5;
    char     account_id[64];  /* the PSN account id, as the console expects it */
    uint32_t passcode;        /* the 8 digits shown on the console */
    char     client_ip[24];   /* this machine's LAN address, sent as the HOST header */
} halyard_regist_params;

typedef struct {
    halyard_regist_status status;
    int                   saw_search_reply;  /* whether the console answered the probe */
    int                   http_status;
    char                  console_reason[32];/* RP-Application-Reason, when it gives one */
    halyard_regist_record record;            /* valid only when status is OK */
} halyard_regist_result;

/*
 * Runs the whole flow: probe, connect, POST, read, decrypt, parse. Blocking, bounded by the socket's
 * own timeouts plus the probe window: expect a couple of seconds.
 *
 * Returns 1 when `out->record` is usable, 0 otherwise; `out->status` is always set.
 */
int halyard_regist_run(const halyard_regist_params *params, halyard_regist_result *out);

#endif /* HALYARD_REGIST_FLOW_H */
