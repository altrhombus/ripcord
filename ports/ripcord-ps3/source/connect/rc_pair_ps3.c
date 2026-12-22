/* See rc_pair_ps3.h. */
#include "rc_pair_ps3.h"

#include "halyard_pairing_file.h"
#include "rc_account_ps3.h"
#include "halyard_account_id.h"
#include "halyard_regist_flow.h"
#include "halyard_control_arm.h"
#include "rc_log.h"
#include "rc_osk_ps3.h"
#include "rc_platform.h"
#include "rc_session_state.h"
#include "rc_status_screen.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <unistd.h>
#include <net/net.h>
#include <net/netctl.h>

static rc_session_state s_state;

/*
 * What a first pairing asks for on this hardware. The measurements are in DECODE.md.
 *
 *   1280x720 at 60    the level 4.2 decoder's ceiling
 *   20,000 kbps       64 to 68 slices a picture; 25,000 saturates the decoder
 *   RGB from vdec     removes the colour pass
 *   RSX scaling       far cheaper than the SPE scaler
 *   bilinear          free on the RSX
 *   the system font   read from flash, with the drawn font behind it
 *
 * Applied only when there was no record to load.
 */
void rc_pair_apply_port_defaults(halyard_pairing_record *record)
{
    record->stream_width = 1280;
    record->stream_height = 720;
    record->fps = 60;
    record->stream_bitrate_kbps = 20000;
    record->decoder_rgb = 1;
    record->hardware_scale = 1;
    record->bilinear_upscale = 1;
    record->system_font = 1;
    rc_log("pair:  first pairing - applying this port's measured defaults (720p60, 20000 kbps)\n");
}

/* Drawn behind the keyboard once a frame, so the dialog has something to composite over. See
 * rc_osk_set_present_hook. */
static void present_behind_keyboard(void)
{
    rc_status_screen_draw(&s_state);
}

static void show(rc_phase phase, const char *headline, const char *detail, const char *hint)
{
    rc_session_set(&s_state, phase, headline, detail, hint);
    if (rc_status_screen_wants_draw(&s_state))
        rc_status_screen_draw(&s_state);
}

/* Asks one question and puts a failure on screen. Returns 1 with a non-empty answer. Cancelling ends
 * the flow without an error card. */
static int ask(rc_osk_kind kind, const char *prompt, const char *initial, char *out, size_t out_size,
               const char *what)
{
    rc_osk_status status = rc_osk_ask(kind, prompt, initial, out, out_size);

    if (status == RC_OSK_OK && out[0] != '\0')
        return 1;
    if (status == RC_OSK_CANCELLED)
        show(RC_PHASE_IDLE, "Pairing cancelled", NULL, NULL);
    else if (status == RC_OSK_OK)
        show(RC_PHASE_FAILED, "Nothing was entered", what, "Try again and fill the field in");
    else
        show(RC_PHASE_FAILED, "Could not ask for that", rc_osk_status_text(status), NULL);
    return 0;
}

/*
 * Our own LAN address, which the registration request carries in its HOST header.
 *
 * Read back from a UDP socket connected towards the console, which gives the address on the interface
 * that reaches it. No packet is sent. netCtlGetInfo is the fallback, and it needs netCtlInit first.
 */
static int local_address(const char *console_host, char *out, size_t out_size)
{
    int sock;
    struct sockaddr_in peer;
    struct sockaddr_in mine;
    socklen_t len = (socklen_t)sizeof(mine);

    out[0] = '\0';

    sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (sock >= 0) {
        memset(&peer, 0, sizeof(peer));
        peer.sin_family = AF_INET;
        peer.sin_port = htons(HALYARD_REGIST_PORT);
        if (inet_aton(console_host, &peer.sin_addr) != 0
            && connect(sock, (struct sockaddr *)&peer, sizeof(peer)) == 0
            && getsockname(sock, (struct sockaddr *)&mine, &len) == 0) {
            const char *text = inet_ntoa(mine.sin_addr);

            if (text != NULL && strlen(text) + 1u <= out_size && strcmp(text, "0.0.0.0") != 0)
                snprintf(out, out_size, "%s", text);
        }
        close(sock);
    }
    if (out[0] != '\0') {
        rc_log("pair:  our address on the route to the console is %s\n", out);
        return 1;
    }

    {
        union net_ctl_info info;

        if (netCtlInit() == 0 && netCtlGetInfo(NET_CTL_INFO_IP_ADDRESS, &info) == 0
            && info.ip_address[0] != '\0' && strlen(info.ip_address) + 1u <= out_size) {
            snprintf(out, out_size, "%s", info.ip_address);
            rc_log("pair:  our address from netCtl is %s\n", out);
            return 1;
        }
    }
    rc_log("pair:  could not determine this PS3's own address\n");
    return 0;
}

/* Where the record lives: the port's own USRDIR. It must be a directory rc_connect searches. */
#define RC_PAIR_DIR "/dev_hdd0/game/" RC_PS3_APPID "/USRDIR/"

const char *rc_pair_record_dir(void)
{
    return RC_PAIR_DIR;
}

/*
 * Which family is at this address, when nobody has said.
 *
 * The arming probe is "SRC3" for a PS5 and "SRC2" for a PS4, on TCP 9295's own UDP port, answered with
 * "RES3"/"RES2". Sending it also arms the registration listener. PS5 is tried first; a wrong order
 * costs one two-second window. Returns 1 for PS5, 0 for PS4, and -1 when neither answered.
 */
static int detect_family(const char *host)
{
    if (halyard_control_arm_probe(host, 1)) {
        rc_log("pair:  %s answered the PS5 probe\n", host);
        return 1;
    }
    if (halyard_control_arm_probe(host, 0)) {
        rc_log("pair:  %s answered the PS4 probe\n", host);
        return 0;
    }
    rc_log("pair:  %s answered neither the PS5 nor the PS4 probe\n", host);
    return -1;
}

int rc_pair_run(const char *host, const char *name, const char *console_id, const char *host_type)
{
    halyard_pairing_record record;
    halyard_regist_params params;
    halyard_regist_result result;
    char pin_text[16];

    rc_session_state_reset(&s_state);
    rc_osk_set_present_hook(present_behind_keyboard);
    memset(&params, 0, sizeof(params));

    /* Loaded first, so settings somebody chose survive a re-pairing. */
    if (!halyard_pairing_file_load(RC_PAIR_DIR, &record))
        rc_pair_apply_port_defaults(&record);

    show(RC_PHASE_PAIRING, "Pairing", "Enter the console's address", NULL);
    if (!ask(RC_OSK_TEXT, "Console IP address",
             (host != NULL) ? host : (record.host[0] != '\0' ? record.host : NULL),
             params.host, sizeof(params.host), "the console's address is needed"))
        return 0;

    /*
     * The account id is pre-filled from the record, or from this PS3 when the record has none
     * (rc_account_ps3.h). It is still shown, so a wrong one can be seen and corrected.
     */
    {
        const char *prefill = (record.account_id[0] != '\0') ? record.account_id : NULL;
        char from_console[HALYARD_ACCOUNT_ID_TEXT_MAX];
        char typed[64];
        const char *hint = NULL;
        halyard_account_id_status parsed;

        if (prefill == NULL) {
            rc_account_status found = rc_account_read(from_console, sizeof(from_console));

            if (found == RC_ACCOUNT_OK) {
                prefill = from_console;
                hint = "This PS3's own account id is filled in - check it and press Start";
                rc_log("pair:  the account id came from this PS3 - check it before continuing\n");
            } else if (found == RC_ACCOUNT_NO_NP) {
                /* The one failure with an easy way out: signing this PS3 in to PSN. */
                hint = "Sign in to PSN on this PS3 and Ripcord will fill this in by itself";
            } else {
                hint = "Ripcord could not read it from this PS3 - enter it yourself";
            }
            rc_log("pair:  account id from the console: %s\n", rc_account_status_text(found));
        }

        show(RC_PHASE_PAIRING, "Pairing", "Enter your PSN account id", hint);
        if (!ask(RC_OSK_DIGITS_FIRST, "PSN account id", prefill, typed, sizeof(typed),
                 "the account id is needed"))
            return 0;

        /* Normalised before it is sent: anything not all-decimal would go out as its own characters
         * and be refused. See halyard_account_id.h. */
        parsed = halyard_account_id_normalise(typed, params.account_id, sizeof(params.account_id));
        if (parsed != HALYARD_ACCOUNT_ID_OK) {
            rc_log("pair:  the account id was not usable - %s\n",
                   halyard_account_id_status_text(parsed));
            show(RC_PHASE_FAILED, "That account id cannot be used",
                 halyard_account_id_status_text(parsed),
                 "Start pairing again and enter it as a plain number");
            return 0;
        }
    }

    show(RC_PHASE_PAIRING, "Pairing",
         "Enter the PIN from the console", "Settings, System, Remote Play, Link Device");
    if (!ask(RC_OSK_NUMBERS, "PIN from the console", NULL, pin_text, sizeof(pin_text),
             "the PIN is needed"))
        return 0;
    params.passcode = (uint32_t)strtoul(pin_text, NULL, 10);

    /* The family, from discovery or else from the console itself. Never assumed: a PS4 taken for a PS5
     * prompts for a PIN and is then refused. */
    if (host_type != NULL && host_type[0] != '\0') {
        params.is_ps5 = (strcmp(host_type, "PS4") != 0);
        rc_log("pair:  discovery says this is a %s\n", params.is_ps5 ? "PS5" : "PS4");
    } else {
        int family = detect_family(params.host);

        if (family < 0) {
            show(RC_PHASE_FAILED, "That address did not answer",
                 "Neither a PS5 nor a PS4 replied there",
                 "Check the address, and that the console is on and on the same network");
            return 0;
        }
        params.is_ps5 = family;
    }
    if (!local_address(params.host, params.client_ip, sizeof(params.client_ip))) {
        /* Named as the PS3, because "this console" reads as the PS5. */
        show(RC_PHASE_FAILED, "This PS3 has no network address",
             "It could not find its own address on the network",
             "Check the PS3's network settings, not the PlayStation 5's");
        return 0;
    }

    show(RC_PHASE_PAIRING, "Pairing", "Talking to the console", NULL);
    rc_log("pair:  registering with %s\n", params.host);

    if (!halyard_regist_run(&params, &result)) {
        char detail[96];

        /* The console's own reason code is carried through when it gave one. On this route 80108b09 is how
         * it refuses a wrong PIN. */
        if (strcmp(result.console_reason, "80108b09") == 0)
            snprintf(detail, sizeof(detail), "%s (console said %s) - check the PIN",
                     halyard_regist_status_text(result.status), result.console_reason);
        else if (result.console_reason[0] != '\0')
            snprintf(detail, sizeof(detail), "%s (console said %s)",
                     halyard_regist_status_text(result.status), result.console_reason);
        else
            snprintf(detail, sizeof(detail), "%s", halyard_regist_status_text(result.status));

        rc_log("pair:  failed - %s\n", detail);
        /* For the log. HALYARD_REGIST_ERR_REFUSED means a non-2xx status, and a console refuses a
         * registration that was not preceded by a matching search probe. */
        rc_log("       HTTP status %d; the search probe was %s\n",
               result.http_status,
               result.saw_search_reply ? "answered" : "NOT answered - the console ignores a"
                                                      " registration that did not follow one");
        show(RC_PHASE_FAILED, "Pairing failed", detail,
             result.status == HALYARD_REGIST_ERR_BAD_RECORD
                 ? "Check the PIN and that it has not expired, then try again"
                 : "Check the address and that the console is showing its PIN screen");
        return 0;
    }

    snprintf(record.host, sizeof(record.host), "%s", params.host);
    /* What discovery called it, if anything. Never on the wire. */
    if (name != NULL && name[0] != '\0')
        snprintf(record.name, sizeof(record.name), "%s", name);
    else
        record.name[0] = '\0';
    /* The console's stable id, which lets the record follow a changed address. */
    if (console_id != NULL && console_id[0] != '\0')
        snprintf(record.console_id, sizeof(record.console_id), "%s", console_id);
    else
        record.console_id[0] = '\0';
    /* Remembered so the next pairing does not ask for it again. */
    snprintf(record.account_id, sizeof(record.account_id), "%s", params.account_id);
    record.is_ps5 = result.record.is_ps5;
    memcpy(record.registkey, result.record.registration_key, result.record.registration_key_length);
    record.registkey_length = result.record.registration_key_length;
    memcpy(record.companion, result.record.companion, sizeof(record.companion));

    /* halyard_pairing_file_save merges: it adds or replaces the entry at this address, selects it and
     * keeps the others. */
    if (!halyard_pairing_file_save(RC_PAIR_DIR, &record)) {
        show(RC_PHASE_FAILED, "Paired, but could not save it",
             "The console accepted the pairing and the record could not be written",
             "Check there is space, and that no more than eight consoles are already paired");
        return 0;
    }

    rc_log("pair:  paired with %s\n", params.host);
    show(RC_PHASE_ENDED, "Paired", "This console is now linked", NULL);
    return 1;
}
