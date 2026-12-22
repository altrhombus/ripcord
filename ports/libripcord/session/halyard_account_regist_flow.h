/*
 * ripcord - account ("web"/no-PIN) registration, the part that touches the platform.
 *
 * Draws the randomness (rc_random_bytes) for the data1/data2 the cloud tier sends in its `commands`
 * call, and for the context and material of the /sess/rgst request. The request reaches the console
 * through a transport callback that this file does not implement.
 *
 * The whole account pairing:
 *
 *   cloud tier    sign in; open the push WebSocket; create a session; send `commands` with
 *                 base64(data1), base64(data2); wait for the console to join and publish customData1;
 *                 exchange OFFER / ACCEPT / RESULT signaling; leave the session afterwards.
 *   this core     halyard_account_regist_generate_key_material     data1/data2
 *                 halyard_account_seed_recover_custom_data1         customData1 -> seed
 *                 the 9303 control association                      (halyard_dgram_session.h)
 *                 halyard_account_regist_run                        /sess/rgst -> pairing record
 *
 * The transport: the console serves /sess/rgst over UDP 9303, inside the control association, which
 * then carries /sess/init and /sess/ctrl. The callback over the real association is
 * halyard_dgram_regist_exchange (halyard_dgram_session.h), with the channel as `user`.
 *
 * [X] Whether this route needs the search probe before the POST is unconfirmed. This file does not
 * send it. To send it, call halyard_control_arm_probe(host, is_ps5) before
 * halyard_account_regist_run.
 */
#ifndef HALYARD_ACCOUNT_REGIST_FLOW_H
#define HALYARD_ACCOUNT_REGIST_FLOW_H

#include "halyard_account_regist.h"

#include <stddef.h>
#include <stdint.h>

/*
 * Fresh data1 (the seed-delivery field key) and data2 (its material) for one cloud `commands` call.
 * Returns 1, or 0 if the platform could not produce random bytes, in which case both are zeroed.
 */
int halyard_account_regist_generate_key_material(uint8_t data1[16], uint8_t data2[16]);

/*
 * The transport: send `request` as one HTTP request on the account control association and return the
 * complete reply in `response` (halyard_dgram_http_complete decides "complete"). Returns 1
 * with *out_response_length set, or 0 on any failure, which is reported as ERR_TRANSPORT.
 */
typedef int (*halyard_account_regist_exchange_fn)(void *user,
                                                  const uint8_t *request, size_t request_length,
                                                  uint8_t *response, size_t response_size,
                                                  size_t *out_response_length);

typedef struct {
    int     is_ps5;
    char    account_id[64];  /* the signed-in PSN account id, from the cloud tier                  */
    char    client_ip[24];   /* this machine's address toward the console, the HOST header          */
    uint8_t seed[16];        /* from halyard_account_seed_recover_custom_data1                      */
} halyard_account_regist_params;

typedef struct {
    halyard_account_regist_status status;
    int                   http_status;
    char                  console_reason[32];  /* RP-Application-Reason, when the console gives one */
    halyard_regist_record record;              /* valid only when status is OK                      */
} halyard_account_regist_result;

/*
 * Builds the request from fresh randomness, hands it to `exchange`, and opens the reply.
 * Returns 1 when `out->record` is usable, 0 otherwise; `out->status` is always set.
 *
 * Not reentrant: the request and reply buffers are file-scope statics. One registration at a time.
 */
int halyard_account_regist_run(const halyard_account_regist_params *params,
                               halyard_account_regist_exchange_fn exchange, void *user,
                               halyard_account_regist_result *out);

#endif /* HALYARD_ACCOUNT_REGIST_FLOW_H */
