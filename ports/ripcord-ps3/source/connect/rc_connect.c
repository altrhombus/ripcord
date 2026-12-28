/* See rc_connect.h. Nothing in this file logs or returns anything from the pairing record. */
#include "rc_connect.h"

#include <sys/thread.h>
#include <sys/mutex.h>
#include <sys/cond.h>
#include <lv2/thread.h>

#include "halyard_discovery.h"
#include "halyard_wake.h"
#include "halyard_pairing_file.h"
#include "halyard_control_session.h"
#include "takion_reliable_channel.h"
#include "rc_udp.h"
#include "rc_ecdh.h"
#include <sysutil/sysutil.h>

#include "rc_log.h"
#include "rc_platform_ps3.h"
#include "rc_stack_ps3.h"
#include "takion_control_sealer.h"
#include "stream_header.h"
#include "stream_demux.h"
#include "senkusha_echo.h"
#include "rc_decode_probe.h"
#include "rc_decode_vdec.h"
#include "rc_audio_ps3.h"
#include "rc_spu_yuv.h"
#include "rc_video_ps3.h"
#include "rc_pad_ps3.h"
#include "rc_osk_ps3.h"
#include "rc_session_state.h"
#include "rc_status_screen.h"
#include "halyard_input.h"
#include "rc_overlay.h"
#include "rc_sysfont.h"
#include <stdio.h>
#include "rc_build_id.h"
#include "takion_control_proto.h"
#include "takion_session_negotiator.h"
#include "takion_data_chunk.h"
#include "halyard_launch_spec.h"
#include "rc_base64.h"
#include "rc_random.h"
#include "halyard_control_arm.h"
#include "halyard_ctrl_message.h"
#include "platform/rc_platform.h"

#include <fcntl.h>
#include <string.h>
#include <unistd.h>
#include <sys/select.h>
#include <sys/time.h>

#include <net/net.h>
#include <net/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>

/* A directory, not a filename, and the trailing slash is required: halyard_pairing_file_load appends
 * the fixed name "pairing.txt" to the directory part of the path. */
#ifndef RC_CONNECT_PAIRING_DIR
#define RC_CONNECT_PAIRING_DIR "/dev_hdd0/"
#endif

/* sin_len is set because PSL1GHT's samples do. It is not required. */
static void fill_addr(struct sockaddr_in *a, const char *ip, unsigned short port)
{
    memset(a, 0, sizeof(*a));
    a->sin_len = (uint8_t)sizeof(*a);
    a->sin_family = AF_INET;
    a->sin_port = htons(port);
    if (ip == NULL)
        a->sin_addr.s_addr = INADDR_ANY;
    else
        (void)inet_pton(AF_INET, ip, &a->sin_addr);
}

/* Which family's discovery profile, from the record. The ports and the protocol version differ between
 * the families, so a PS4 sent a PS5 SRCH never hears it. */
static const halyard_discovery_profile *profile_for(int is_ps5)
{
    return is_ps5 ? &halyard_discovery_profile_ps5 : &halyard_discovery_profile_ps4;
}

/*
 * Broadcast SRCH, for a console whose address has changed since the record was written.
 *
 * When `want_id` (the console's id from the record) is set, replies are read until one carries it, so
 * the record is never re-pointed at another console. `found_addr` and `found_id` receive what answered,
 * for the caller to compare with the record. Neither is logged.
 */
static int broadcast_find(int is_ps5, char *found_addr, size_t addr_size, char *found_id, size_t id_size,
                          const char *want_id, unsigned timeout_ms)
{
    const halyard_discovery_profile *profile = profile_for(is_ps5);
    char probe[128];
    size_t probe_len;
    struct sockaddr_in local, bcast;
    int sock, on = 1, got = 0;
    uint64_t deadline;

    probe_len = halyard_discovery_build_probe(profile, probe, sizeof(probe));
    if (probe_len == 0u)
        return 0;

    sock = socket(PF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (sock < 0)
        return 0;
    if (setsockopt(sock, SOL_SOCKET, SO_BROADCAST, &on, (socklen_t)sizeof(on)) < 0) {
        (void)close(sock);
        return 0;
    }

    fill_addr(&local, NULL, 0);
    (void)bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local));

    fill_addr(&bcast, "255.255.255.255", profile->port);
    if (sendto(sock, probe, probe_len, 0, (struct sockaddr *)&bcast, (socklen_t)sizeof(bcast)) < 0) {
        (void)close(sock);
        return 0;
    }

    deadline = rc_time_ms() + (uint64_t)timeout_ms;
    while (rc_time_ms() < deadline) {
        char buf[1024];
        struct sockaddr_in from;
        socklen_t from_len = (socklen_t)sizeof(from);
        halyard_discovered_console found;
        ssize_t n;

        memset(&from, 0, sizeof(from));
        n = recvfrom(sock, buf, sizeof(buf) - 1u, MSG_DONTWAIT, (struct sockaddr *)&from, &from_len);
        if (n <= 0) {
            rc_sleep_ms(20u);
            continue;
        }
        buf[n] = '\0';
        if (halyard_discovery_parse_response(buf, (size_t)n, NULL, &found)) {
            /* Not the one being looked for: keep listening. */
            if (want_id != NULL && want_id[0] != '\0' && strcmp(found.host_id, want_id) != 0)
                continue;
            if (inet_ntop(AF_INET, &from.sin_addr, found_addr, (socklen_t)addr_size) != NULL)
                got = 1;
            if (found_id != NULL && id_size > 0u) {
                strncpy(found_id, found.host_id, id_size - 1u);
                found_id[id_size - 1u] = '\0';
            }
            break;
        }
    }

    (void)close(sock);
    return got;
}

/* One unicast SRCH to the address in the record. */
static int probe_once(int is_ps5, const char *host, unsigned short src_port, int *is_awake,
                      unsigned timeout_ms)
{
    const halyard_discovery_profile *profile = profile_for(is_ps5);
    char probe[128];
    size_t probe_len;
    struct sockaddr_in local, peer;
    int sock;
    uint64_t deadline;
    int got = 0;

    probe_len = halyard_discovery_build_probe(profile, probe, sizeof(probe));
    if (probe_len == 0u)
        return 0;

    sock = socket(PF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (sock < 0)
        return 0;

    /* The spec names a source port for the post-wake poll. Bind it where possible and fall back to
     * ephemeral. */
    fill_addr(&local, NULL, src_port);
    if (bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local)) < 0) {
        fill_addr(&local, NULL, 0);
        (void)bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local));
    }

    fill_addr(&peer, host, profile->port);
    if (sendto(sock, probe, probe_len, 0, (struct sockaddr *)&peer, (socklen_t)sizeof(peer)) < 0) {
        (void)close(sock);
        return 0;
    }

    deadline = rc_time_ms() + (uint64_t)timeout_ms;
    while (rc_time_ms() < deadline) {
        char buf[1024];
        halyard_discovered_console found;
        ssize_t n = recvfrom(sock, buf, sizeof(buf) - 1u, MSG_DONTWAIT, NULL, NULL);

        if (n <= 0) {
            rc_sleep_ms(20u);
            continue;
        }
        buf[n] = '\0';
        if (halyard_discovery_parse_response(buf, (size_t)n, NULL, &found)) {
            *is_awake = found.is_awake;
            got = 1;
            break;
        }
    }

    (void)close(sock);
    return got;
}

static int send_wakeup(const halyard_pairing_record *rec, rc_connect_result *out)
{
    const halyard_discovery_profile *profile = profile_for(rec->is_ps5);
    char credential[HALYARD_WAKE_CREDENTIAL_MAX];
    char payload[256];
    size_t payload_len;
    struct sockaddr_in local, peer;
    int sock;
    int sent;

    if (!halyard_wake_credential(rec->registkey, rec->registkey_length,
                                 credential, sizeof(credential)))
        return 0;
    out->credential_ok = 1;

    payload_len = halyard_wake_build_payload(profile, credential, payload, sizeof(payload));
    if (payload_len == 0u)
        return 0;

    sock = socket(PF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (sock < 0)
        return 0;

    /* A sleeping console may only honour a wake that originates on the vendor's own source port. */
    fill_addr(&local, NULL, profile->wake_source_port);
    if (bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local)) == 0) {
        out->wake_source_bound = 1;
    } else {
        fill_addr(&local, NULL, 0);
        (void)bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local));
    }

    fill_addr(&peer, rec->host, profile->port);
    sent = (sendto(sock, payload, payload_len, 0,
                   (struct sockaddr *)&peer, (socklen_t)sizeof(peer)) >= 0);

    /* Nothing acknowledges a WAKEUP, so close at once (halyard_wake.h). */
    (void)close(sock);
    return sent;
}

/*
 * A bounded pre-flight of the control port: non-blocking connect, select with a deadline, then close.
 * If the port does not accept, halyard_control_session_open is never entered.
 */
static int tcp_port_accepts(const char *host, unsigned short port, unsigned timeout_ms)
{
    struct sockaddr_in addr;
    struct timeval tv;
    fd_set wr;
    int sock;
    int ok = 0;

    sock = socket(PF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (sock < 0)
        return 0;

    fill_addr(&addr, host, port);
    (void)fcntl(sock, F_SETFL, O_NONBLOCK);

    if (connect(sock, (struct sockaddr *)&addr, (socklen_t)sizeof(addr)) == 0) {
        ok = 1;
    } else {
        FD_ZERO(&wr);
        /* FD_SET's macros convert the descriptor through the fd_set mask type, which this port's
         * -Wconversion objects to inside the SDK's own header. The conversion is theirs. */
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wsign-conversion"
#pragma GCC diagnostic ignored "-Wconversion"
        FD_SET(sock, &wr);
#pragma GCC diagnostic pop
        tv.tv_sec = (long)(timeout_ms / 1000u);
        tv.tv_usec = (long)((timeout_ms % 1000u) * 1000u);

        if (select(sock + 1, NULL, &wr, NULL, &tv) > 0) {
            int err = 0;
            socklen_t len = (socklen_t)sizeof(err);
            if (getsockopt(sock, SOL_SOCKET, SO_ERROR, &err, &len) == 0 && err == 0)
                ok = 1;
        }
    }

    (void)close(sock);
    return ok;
}

const char *rc_connect_stage_name(rc_connect_stage stage)
{
    switch (stage) {
    case RC_CONNECT_NO_RECORD:     return "no pairing record - skipped";
    case RC_CONNECT_BAD_RECORD:    return "the pairing record is unusable";
    case RC_CONNECT_NO_CONSOLE:    return "no console answered at the recorded address";
    case RC_CONNECT_WAKE_SENT:     return "WAKEUP sent, but it did not wake in time";
    case RC_CONNECT_AWAKE:         return "awake";
    case RC_CONNECT_SESSION_OPEN:  return "control session open";
    case RC_CONNECT_SESSION_READY: return "SESSION_ID seen - willing to stream";
    case RC_CONNECT_SENKUSHA_UP:   return "senkusha channel up, stream channel did not follow";
    case RC_CONNECT_TAKION_UP:     return "Takion established on the stream channel";
    case RC_CONNECT_STREAM_KEYS:   return "stream keys derived - the session is negotiated";
    case RC_CONNECT_STREAM_READY:  return "sealed, and the console has described the stream";
    default:                       return "unknown";
    }
}

#define SAY(text) do { if (log != NULL) log(text); } while (0)

/*
 * Takion's two UDP ports. Senkusha (9297) comes up first: the console will not answer the stream
 * channel's SESSION exchange unless a senkusha bring-up has happened. The stream's own Takion
 * handshake is on 9296.
 */
#define RC_SENKUSHA_PORT      9297u
#define RC_STREAM_PORT        9296u
#define RC_SENKUSHA_ATTEMPTS  10u
#define RC_SENKUSHA_ATTEMPT_MS 300u
#define RC_STREAM_ATTEMPTS    20u
#define RC_STREAM_ATTEMPT_MS  300u

/* The receive buffer asked for. This socket later carries the A/V stream, and a keyframe arrives as a
 * burst of back-to-back datagrams whose tail the stack drops if the buffer is smaller than the burst. */
#define RC_UDP_RCVBUF (1024 * 1024)

/* Static: these are too large for the stack. Driven from one thread, so no lock. */
static takion_reliable_channel g_senkusha_channel;
static takion_reliable_channel g_stream_channel;

/*
 * The heartbeat pump. The console resets the session 15-30 s after heartbeat replies stop, and the
 * Takion handshakes wait longer than that, so takion_channel_connect_ticked calls this about every
 * 20 ms while it waits. halyard_control_session_service answers HEARTBEAT_REQ internally, so the event
 * is ignored. Must not block.
 */
static void service_control_tick(void *ctx)
{
    halyard_control_session *session = (halyard_control_session *)ctx;
    halyard_control_event ev;

    if (session == NULL)
        return;
    memset(&ev, 0, sizeof(ev));
    (void)halyard_control_session_service(session, &ev);
}

/* Brings up one Takion channel. Returns 1 if the four-way handshake completed. */
static int takion_bring_up(takion_reliable_channel *channel, const char *host, unsigned port,
                           unsigned attempts, unsigned attempt_ms,
                           halyard_control_session *session, int *out_sock)
{
    struct sockaddr_in peer;
    int sock = rc_udp_open(host, port, &peer, RC_UDP_RCVBUF);

    *out_sock = -1;
    if (sock < 0)
        return 0;

    memset(channel, 0, sizeof(*channel));
    if (!takion_channel_connect_ticked(channel, sock, peer, attempts, attempt_ms,
                                       service_control_tick, session)) {
        (void)close(sock);
        return 0;
    }
    *out_sock = sock;
    return 1;
}

/* Reported rather than assumed - see rc_udp_rcvbuf_actual. */
static int g_stream_rcvbuf;

/* How long to wait for each control reply on a Takion channel. */
#define RC_TAKION_REPLY_MS 5000u

/* How long to wait for STREAM_INFO after sealing comes on. Longer than a control reply: the console
 * sends it when its encoder is ready, not in answer to anything. */
#define RC_STREAM_INFO_WAIT_MS 10000u

/* How long the session ran, read from the clock at both ends. Every rate in the summary divides by
 * this. */
static unsigned g_hold_ms;

/* What the viewer is told. Every phase change is drawn immediately. */
static rc_session_state g_session;

/* How long a card that ends a session is held before anything else may draw. Progress cards get no
 * dwell. */
#define RC_SESSION_DWELL_MS 3000u

static void say(rc_phase phase, const char *headline, const char *detail, const char *hint)
{
    unsigned before = g_session.revision;

    rc_session_set(&g_session, phase, headline, detail, hint);
    if (g_session.revision == before || !rc_status_screen_wants_draw(&g_session))
        return;

    rc_status_screen_draw(&g_session);
    if (phase == RC_PHASE_FAILED || phase == RC_PHASE_ENDED)
        rc_sleep_ms(RC_SESSION_DWELL_MS);
}

const rc_session_state *rc_connect_session_state(void)
{
    return &g_session;
}

/* See rc_connect.h. Each stage gets a headline, a detail and, where the viewer can act, a hint. */
void rc_connect_report_outcome(rc_connect_stage stage, const rc_connect_result *result)
{
    /* Each of these has already said something more specific than anything below. */
    if (result->stream_stalled || result->login_blocked)
        return;

    if (result->menu_disconnect) {
        say(RC_PHASE_ENDED, "Disconnected", NULL, NULL);
        return;
    }

    switch (stage) {
    case RC_CONNECT_NO_RECORD:
        say(RC_PHASE_FAILED, "Not paired with a console",
            "No pairing record was found",
            "Pair with the console first");
        break;
    case RC_CONNECT_BAD_RECORD:
        say(RC_PHASE_FAILED, "The pairing is unusable",
            "The record is present but malformed",
            "Pair with the console again");
        break;
    case RC_CONNECT_NO_CONSOLE:
        say(RC_PHASE_FAILED, "The console did not answer",
            "Nothing replied at the recorded address",
            "Check the console is on the same network and its address has not changed");
        break;
    case RC_CONNECT_WAKE_SENT:
        say(RC_PHASE_FAILED, "The console did not wake",
            "A wake request was sent and went unanswered",
            "Turn the console on, or enable waking from rest mode in its settings");
        break;
    case RC_CONNECT_AWAKE:
    case RC_CONNECT_SESSION_OPEN:
        say(RC_PHASE_FAILED, "The console refused the session",
            "It answered, then would not start Remote Play",
            "Check Remote Play is enabled on the console and no one else is using it");
        break;
    case RC_CONNECT_SESSION_READY:
    case RC_CONNECT_SENKUSHA_UP:
    case RC_CONNECT_TAKION_UP:
    case RC_CONNECT_STREAM_KEYS:
        say(RC_PHASE_FAILED, "The stream did not start",
            "The session was agreed but no video followed",
            "Try again; if it repeats, restart the console's Remote Play");
        break;
    case RC_CONNECT_STREAM_READY:
        say(RC_PHASE_ENDED, "Session ended", NULL, NULL);
        break;
    default:
        say(RC_PHASE_FAILED, "Something went wrong", rc_connect_stage_name(stage), NULL);
        break;
    }
}


/* Set once the parameter sets are classified. See where it is assigned. */
static int g_stream_is_hevc;

/* How long without a picture counts as the stream having stopped. */
#define RC_STREAM_STALL_MS          4000u

/* Input cadences. The pad is polled every 4 ms (250 Hz). State goes out every 15 ms; history on a
 * transition and again every 200 ms. */
#define RC_INPUT_POLL_INTERVAL_MS   4u
#define RC_INPUT_STATE_INTERVAL_MS  15u
#define RC_INPUT_HISTORY_REPEAT_MS  200u

static halyard_input_writer g_input;
/* When the last picture reached the screen. A stream that stops does not close the socket, so the
 * stall check in the hold loop reads this. */
static uint64_t g_last_picture_ms;

static uint64_t g_next_input_poll;
static uint64_t g_last_input_state_ms;
static uint64_t g_last_input_history_ms;
static unsigned g_chord_edges_seen;
static int g_stream_channel_ready;

/* Defined below, between its two callers. */
static void draw_overlay(void);

/* ------------------------------------------------------------------------------------------------
 * The in-session menu
 *
 * Ours, because the system's in-game menu cannot be extended. The system consumes the PS press before
 * any application sees it, so the one sent to the console is synthesised. The chord opens this menu,
 * and the diagnostics overlay is one of its entries.
 */
/* The menu's two pages and their rows. Row counts are taken from the tables. There is no Resume entry:
 * Circle backs out of every page. */
static const char *const kMenuRows[] = {
    "Send the PS button to the console",
    "Diagnostics overlay",
    "Disconnect",
};
static const char *const kRestRows[] = {
    "Disconnect, leave the console on",
    "Disconnect and put the console to rest",
};
#define RC_MENU_ROW_COUNT ((int)(sizeof(kMenuRows) / sizeof(kMenuRows[0])))
#define RC_REST_ROW_COUNT ((int)(sizeof(kRestRows) / sizeof(kRestRows[0])))

#define RC_MENU_PS_MS 120u   /* a momentary press - see the note where it is sent */

static int g_menu_open;
/* Which page: 0 is the menu, 1 is the question Disconnect asks (rest the console or leave it awake). */
static int g_menu_page;

/*
 * What the menu last drew, so it is rasterised only when it changes. Rebuilding the panel every frame
 * starves the thread that drains the socket and feeds the decoder. The blit still happens every frame,
 * because the picture underneath is redrawn.
 */
static int g_menu_drawn;
static int g_menu_row;
static uint32_t g_menu_prev_buttons;
static uint64_t g_ps_until;
static unsigned g_ps_sent;

/* Disconnect was chosen in the menu. The hold loop has no timer and ends when this is set. */
static int g_menu_quit;

/* ...and whether the console was asked to rest on the way out. */
static int g_menu_rest;

/* The standing preference from the pairing record: 0 ask, 1 rest, 2 leave awake. Unless it is "ask",
 * the question is not put. */
static int g_rest_pref;

/* Whether to stop showing pictures after a loss until a clean one arrives. Off by default. A fresh
 * picture is requested either way; this only decides what is on screen in the meantime. */
static int g_skip_until_keyframe;

static void draw_session_menu(void);

/* How many rows the current page has. */
static int menu_rows(void)
{
    return (g_menu_page == 0) ? RC_MENU_ROW_COUNT : RC_REST_ROW_COUNT;
}

/* What the overlay reports that is not a live counter: the asks, settled when the stream opens, and
 * the clock the rates are measured against. rc_connect_result is filled only at the end of a session. */
static uint64_t g_overlay_t0;

/* A thirty-second window for the overlay's rates: one bucket a second, oldest overwritten. Cumulative
 * totals are kept too, for faults (IDR requests, overruns). */
#define RC_OVERLAY_WINDOW 30u

typedef struct {
    unsigned frames;        /* blitted in this second   */
    unsigned long bytes;    /* video bytes in this second */
    unsigned lost;          /* units lost in this second  */
} rc_overlay_bucket;

static rc_overlay_bucket g_win[RC_OVERLAY_WINDOW];
static unsigned g_win_slot;
static uint64_t g_win_next;
static unsigned long g_win_last_bytes;
static unsigned long g_win_last_lost;

/* Rolls the window on if a second has passed. Called from the present path at an irregular rate, so it
 * must be cheap. */
static void overlay_tick(void)
{
    uint64_t now = rc_time_ms();

    if (g_win_next == 0u) {
        g_win_next = now + 1000u;
        return;
    }
    while (now >= g_win_next) {
        g_win_slot = (g_win_slot + 1u) % RC_OVERLAY_WINDOW;
        g_win[g_win_slot].frames = 0u;
        g_win[g_win_slot].bytes = 0ul;
        g_win[g_win_slot].lost = 0u;
        g_win_next += 1000u;
    }
}

/* The most recently completed second, not the one in progress, which always reads low. */
static const rc_overlay_bucket *overlay_latest(void)
{
    return &g_win[(g_win_slot + RC_OVERLAY_WINDOW - 1u) % RC_OVERLAY_WINDOW];
}
static int g_overlay_asked_w, g_overlay_asked_h, g_overlay_asked_fps, g_overlay_asked_kbps;
static int g_overlay_hw_scale;
static unsigned long g_overlay_units_lost;

/* Declared here because draw_overlay reads it. */
static unsigned g_idr_requests;

/* How often the console is told what arrived. This is its rate controller's sampling period. */
#define RC_LOSS_REPORT_INTERVAL_MS 200u

/* How often a CONNECTION_QUALITY report may go out, and how far each one steps the ask down. The report
 * states what this client can consume, which changes slowly. */
#define RC_CONNQUALITY_INTERVAL_MS 2000u
#define RC_CONNQUALITY_STEP_PERCENT 75u
#define RC_CONNQUALITY_FLOOR_KBPS 4000u

/* See the CONNECTION_QUALITY block in send_periodic for why this policy lives in the port. */
static int g_connquality_enabled;
static unsigned g_connquality_target;
static uint64_t g_next_connquality;


/* The shortest interval between IDR requests. One IDR repairs the entire reference chain. */
#define RC_IDR_REQUEST_MIN_MS 200u

/* RC_AV_DRAIN_BURST is defined in rc_connect.h. */

/* PROTOCOL_VERSION_ACK's message type. */
#define RC_TAKION_PROTOCOL_VERSION_ACK 32u

/* The declared MTU, a protocol figure and not the interface's. senkusha_mtu_probe tests this one value
 * in both directions; the launch spec declares it whether or not the probe confirmed it. */
#define RC_DECLARED_MTU 1454

/* How long to wait for one echo, and for an MTU-sized datagram. The echo window is short: a slower
 * reply on a LAN is counted as a lost ping. */
#define RC_SENKUSHA_ECHO_TIMEOUT_MS 80u
#define RC_SENKUSHA_MTU_TIMEOUT_MS 600u

/* Whole-probe backstops, for whatever the per-reply timeouts do not catch. */
#define RC_SENKUSHA_ECHO_BUDGET_MS 3000u
#define RC_SENKUSHA_MTU_BUDGET_MS 3000u

/* Measured by the legs below; 0 until they succeed, which is what the launch spec falls back on. */
static int g_measured_rtt_ms;
static int g_measured_mtu;

/* The PROTOCOL_VERSION round trip, used as a fallback RTT sample - see senkusha_echo_probe. */
static int g_version_rtt_ms;

/*
 * The RTT probe: ten pings, each timed against its own echo (matched by sequence), and the minimum
 * taken. A majority of echoes (five of ten) is enough, because a healthy session can lose one.
 */
static void senkusha_echo_probe(halyard_control_session *session, rc_connect_result *out)
{
    static uint8_t ping[SENKUSHA_ECHO_PAYLOAD + 64];
    static uint8_t rx[SENKUSHA_ECHO_PAYLOAD + 64];
    uint8_t payload[256];
    unsigned samples = 0u;
    uint64_t best_ms = 0u;
    uint64_t budget_end = rc_time_ms() + RC_SENKUSHA_ECHO_BUDGET_MS;
    size_t n;
    uint8_t seq;

    /* Seeded with the PROTOCOL_VERSION round trip as a fallback, which is safe because the result is a
     * minimum. The echo count is reported separately, so a non-zero RTT does not mean the echo probe
     * succeeded. */
    if (g_version_rtt_ms > 0) {
        best_ms = (uint64_t)g_version_rtt_ms;
        out->handshake_rtt_ms = g_version_rtt_ms;
    }

    /* Arm echo mode. */
    n = takion_control_build_echo_command(1, payload, sizeof(payload));
    if (n == 0u || !takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_BANDWIDTH, payload, n))
        return;

    for (seq = 0u; seq < (uint8_t)SENKUSHA_PING_COUNT; seq++) {
        uint64_t sent_ms = rc_time_ms();
        uint64_t deadline;

        if (sent_ms > budget_end)
            break;   /* the backstop - see RC_SENKUSHA_ECHO_BUDGET_MS */

        n = senkusha_echo_build(seq, sent_ms * 1000u, SENKUSHA_ECHO_PAYLOAD, 0x00u,
                                ping, sizeof(ping));
        if (n == 0u)
            break;
        if (sendto(g_senkusha_channel.sock, ping, n, 0,
                   (struct sockaddr *)&g_senkusha_channel.peer,
                   sizeof(g_senkusha_channel.peer)) < 0)
            continue;

        deadline = sent_ms + RC_SENKUSHA_ECHO_TIMEOUT_MS;
        while (rc_time_ms() < deadline) {
            uint8_t got;
            ssize_t r;

            service_control_tick(session);
            r = recvfrom(g_senkusha_channel.sock, rx, sizeof(rx), 0, NULL, NULL);
            if (r > 0 && senkusha_echo_is_echo(rx, (size_t)r, &got) && got == seq) {
                uint64_t rtt = rc_time_ms() - sent_ms;

                if (best_ms == 0u || rtt < best_ms)
                    best_ms = rtt;
                samples++;
                break;
            }
            if (r <= 0)
                rc_sleep_ms(1u);
        }
    }

    /* Disarm, whatever happened. */
    n = takion_control_build_echo_command(0, payload, sizeof(payload));
    if (n > 0u)
        (void)takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_BANDWIDTH, payload, n);

    out->echo_samples = samples;

    /* A majority of echoes, or fall back to the handshake sample. */
    if (samples * 2u >= SENKUSHA_PING_COUNT) {
        g_measured_rtt_ms = (int)best_ms;
        out->rtt_from_echo = 1;
    } else if (g_version_rtt_ms > 0) {
        g_measured_rtt_ms = g_version_rtt_ms;
        out->rtt_from_echo = 0;
    }
    out->measured_rtt_ms = g_measured_rtt_ms;
}

/*
 * The MTU legs, downstream then upstream.
 *
 * Downstream: ask the console for one datagram of the candidate size. Its arrival intact is the entire
 * result, so the contents are never inspected.
 *
 * Upstream: put the console into echo mode for one large packet and send it, padded with 0x47 so that a
 * link doing compression cannot pass a size the path cannot carry.
 *
 * The close is unconditional: past the open the console is in client-MTU mode, so state=false goes out
 * on every exit path including failure.
 *
 * Only the value to be declared is tested. The vendor probes a smaller size upstream than downstream.
 */
static void senkusha_mtu_probe(halyard_control_session *session, rc_connect_result *out)
{
    static uint8_t probe[1600];
    static uint8_t rx[1600];
    uint8_t payload[256];
    size_t probe_len = (size_t)RC_DECLARED_MTU - SENKUSHA_IP_UDP_OVERHEAD;
    uint64_t budget_end = rc_time_ms() + RC_SENKUSHA_MTU_BUDGET_MS;
    uint64_t deadline;
    size_t n;
    int downstream = 0;
    int upstream = 0;

    n = takion_control_build_mtu_command(1u, (uint32_t)RC_DECLARED_MTU, 1u, payload, sizeof(payload));
    if (n > 0u && takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_BANDWIDTH, payload, n)) {
        deadline = rc_time_ms() + RC_SENKUSHA_MTU_TIMEOUT_MS;
        if (deadline > budget_end)
            deadline = budget_end;
        while (rc_time_ms() < deadline && !downstream) {
            ssize_t r;

            service_control_tick(session);
            r = recvfrom(g_senkusha_channel.sock, rx, sizeof(rx), 0, NULL, NULL);
            if (r > 0 && (rx[0] & 0x0fu) == 0x02u)
                downstream = 1;     /* base type 2 - the console's MTU datagram, arrived intact */
            else if (r <= 0)
                rc_sleep_ms(1u);
        }
    }

    if (downstream) {
        n = takion_control_build_client_mtu_command(1u, (uint32_t)RC_DECLARED_MTU, 1,
                                                    payload, sizeof(payload));
        if (n > 0u && takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_BANDWIDTH, payload, n)) {
            size_t m = senkusha_echo_build(0u, rc_time_ms() * 1000u, probe_len, 0x47u,
                                           probe, sizeof(probe));

            if (m > 0u && sendto(g_senkusha_channel.sock, probe, m, 0,
                                 (struct sockaddr *)&g_senkusha_channel.peer,
                                 sizeof(g_senkusha_channel.peer)) >= 0) {
                deadline = rc_time_ms() + RC_SENKUSHA_MTU_TIMEOUT_MS;
                if (deadline > budget_end)
                    deadline = budget_end;
                while (rc_time_ms() < deadline && !upstream) {
                    uint8_t got;
                    ssize_t r;

                    service_control_tick(session);
                    r = recvfrom(g_senkusha_channel.sock, rx, sizeof(rx), 0, NULL, NULL);
                    if (r > 0 && senkusha_echo_is_echo(rx, (size_t)r, &got) && got == 0u)
                        upstream = 1;
                    else if (r <= 0)
                        rc_sleep_ms(1u);
                }
            }
        }

        /* Unconditional - see above. */
        n = takion_control_build_client_mtu_command(2u, (uint32_t)RC_DECLARED_MTU, 0,
                                                    payload, sizeof(payload));
        if (n > 0u)
            (void)takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_BANDWIDTH, payload, n);
    }

    out->mtu_downstream = downstream;
    out->mtu_upstream = upstream;
    if (downstream && upstream) {
        g_measured_mtu = RC_DECLARED_MTU;
        out->measured_mtu = g_measured_mtu;
    }
}

/* Static: together these would breach the port's -Wframe-larger-than=8192. */
static char g_launch_spec[HALYARD_LAUNCH_SPEC_MAX];
static char g_launch_spec_b64[HALYARD_LAUNCH_SPEC_B64_MAX];
static uint8_t g_session_request[HALYARD_LAUNCH_SPEC_B64_MAX + 512];
static takion_session_negotiator g_negotiator;
static takion_control_sealer g_sealer;
static takion_control_verifier g_verifier;

/* The demuxer, and a tally of what comes out of it. Static: its assembly buffer alone is
 * FEC_MAX_TOTAL_UNITS * 4 KB. */
static stream_demux g_demux;

typedef struct {
    unsigned video_frames;
    unsigned keyframes;
    unsigned audio_frames;
    unsigned long video_bytes;
    unsigned long audio_bytes;
    unsigned corrupt_events;
    unsigned largest_frame;
} rc_demux_tally;

static rc_demux_tally g_tally;

static rc_decode_live_stats g_live_stats;
static int g_live_open;

/*
 * A frame queue, so that decoding does not happen inside the receive loop: the sink copies and returns.
 * lv2 caps the receive buffer at 124800 bytes whatever is asked for, and it overruns if the socket goes
 * unread for a few decodes.
 *
 * Sized in whole frames: eight rides out a keyframe followed by a burst of inter-frames.
 */
#define RC_FRAME_QUEUE_SLOTS 8
/* A whole frame, sized for 1080p. The demuxer can assemble about a megabyte
 * (STREAM_DEMUX_ASSEMBLY_CAPACITY); anything larger than a slot is skipped. */
#define RC_FRAME_SLOT_BYTES (256 * 1024)

static uint8_t g_frame_queue[RC_FRAME_QUEUE_SLOTS][RC_FRAME_SLOT_BYTES];
static size_t g_frame_length[RC_FRAME_QUEUE_SLOTS];
static int g_frame_head;
static int g_frame_count;
static unsigned g_frames_queued;
static unsigned g_frames_overrun;
/* Pictures that arrived and were deliberately not shown. See the gate in on_video_frame. */
static unsigned g_frames_skipped;
static unsigned g_frames_oversized;
static unsigned g_queue_worst;

/*
 * The decoder runs on its own thread, so a decode cannot stop the socket being read.
 *
 * The consumer copies the frame out of the ring while holding the lock, then decodes outside it.
 * Decoding in place would let the producer overwrite the slot mid-decode once the ring wraps.
 *
 * The wait has a timeout, so the thread notices the quit flag within 50 ms without a wakeup.
 *
 * The priority is read from the receive thread and set one step below it: the thread that drains the
 * socket must win.
 */
#define RC_DECODE_THREAD_STACK (256u * 1024u)
#define RC_DECODE_WAIT_US      50000ull

static sys_ppu_thread_t g_decode_thread;
static sys_mutex_t g_decode_mutex;
static sys_cond_t g_decode_cond;
static int g_decode_thread_up;
static volatile int g_decode_quit;
static int g_decode_priority;
static int g_decode_receive_priority;
static uint8_t g_decode_buf[RC_FRAME_SLOT_BYTES];

/*
 * The picture sinks (on_picture and on_picture_rgb) put a decoded frame on the screen from the
 * decoder's callback. That is on the decode side of the frame queue, so a slow blit delays the next
 * decode and not the socket drain. The blit is timed and its worst reported.
 *
 * RC_BLIT_WAIT_MS is how long a sink waits for the display: longer than a 60 Hz vsync, short enough
 * that a stalled display cannot wedge the decode thread.
 */
#define RC_BLIT_WAIT_MS 25u
static unsigned g_blit_worst_wait_ms;
static unsigned g_pictures_dropped;
static unsigned g_rgb_scale_failed;
static int g_decoder_rgb;
static unsigned g_blit_us_total;
static unsigned g_blit_worst_us;
static unsigned g_blits;

/* Set while the decoder is waiting for a keyframe. See on_video_loss. */
static const char *g_decode_backend = "none";
static int g_decode_backend_id;
static int g_awaiting_keyframe;
static void request_idr(uint64_t now);

/*
 * Controller input, up the stream channel.
 *
 * A history packet (type 1) goes whenever a button transitioned, and again every 200 ms unchanged. It
 * carries the last several transitions, which are cumulative, so a dropped packet cannot leave a button
 * held. A state packet (type 6) is the analog snapshot, every 15 ms whether or not anything moved.
 *
 * Sent from the periodic tick, not the drain. The sealer encrypts and tags together, and input shares
 * its keystream offset: see takion_control_sealer_seal_input.
 */
static void send_input(rc_connect_result *out)
{
    halyard_input_state in;
    uint8_t packet[HALYARD_INPUT_MAX_PACKET];
    size_t payload_len;
    uint64_t now;

    if (!g_stream_channel_ready)
        return;
    if (!rc_pad_read(&in)) {
        /* Nothing is sent when no pad is connected. Neutral is a position, and sending it is a
         * different statement from an absent controller. */
        return;
    }

    /* The chord is watched for a change in its completion count, so a long hold toggles once. */
    {
        unsigned edges = rc_pad_chord_edges();

        if (edges != g_chord_edges_seen) {
            g_chord_edges_seen = edges;
            g_menu_open = !g_menu_open;
            g_menu_page = 0;
            g_menu_row = 0;
            g_menu_drawn = -1;      /* opening is a change, even onto the same page and row */
            g_menu_prev_buttons = in.buttons;
            out->overlay_toggles++;
        }
    }

    /* While the menu is up the console is sent a neutral state, not silence: sending nothing means "no
     * controller", and letting presses through would act on the game as well as the menu. */
    if (g_menu_open) {
        uint32_t pressed = in.buttons & ~g_menu_prev_buttons;

        g_menu_prev_buttons = in.buttons;

        if (pressed & (HALYARD_PAD_DPAD_UP | HALYARD_PAD_DPAD_LEFT))
            g_menu_row = (g_menu_row + menu_rows() - 1) % menu_rows();
        if (pressed & (HALYARD_PAD_DPAD_DOWN | HALYARD_PAD_DPAD_RIGHT))
            g_menu_row = (g_menu_row + 1) % menu_rows();

        /* Circle backs out of one page, not out of the menu. */
        if (pressed & HALYARD_PAD_CIRCLE) {
            if (g_menu_page != 0) {
                g_menu_page = 0;
                g_menu_row = 2;     /* back onto Disconnect, where they just were */
            } else {
                g_menu_open = 0;
            }
        }

        if ((pressed & HALYARD_PAD_CROSS) && g_menu_page != 0) {
            /* Row 0 leaves the console awake, row 1 asks it to rest. Both disconnect. */
            g_menu_rest = (g_menu_row == 1);
            g_menu_quit = 1;
            g_menu_open = 0;
        } else if (pressed & HALYARD_PAD_CROSS) {
            switch (g_menu_row) {
            case 0:
                /* A momentary press: a PS5 opens its control centre on a tap and offers to power down
                 * on a hold. 120 ms is the figure a withheld tap is replayed for (RC_CHORD_REPLAY_MS). */
                g_ps_until = rc_time_ms() + RC_MENU_PS_MS;
                g_ps_sent++;
                out->ps_presses_sent = g_ps_sent;
                g_menu_open = 0;
                break;
            case 1:
                rc_overlay_show(!rc_overlay_shown());
                break;
            default:
                /* Last in the list, as far from the default row as possible. It asks only when the
                 * setting says to ask. */
                if (g_rest_pref == 0) {
                    g_menu_page = 1;
                    g_menu_row = 0;
                } else {
                    g_menu_rest = (g_rest_pref == 1);
                    g_menu_quit = 1;
                    g_menu_open = 0;
                }
                break;
            }
        }

        memset(&in.buttons, 0, sizeof(in.buttons));
        in.left_x = in.left_y = in.right_x = in.right_y = 0;
        in.left_trigger = in.right_trigger = 0u;
    }

    /* The synthesised press, laid over whatever the pad is doing. It outlives the menu closing, so the
     * press still reaches the console. */
    if (g_ps_until != 0u) {
        if (rc_time_ms() < g_ps_until)
            in.buttons |= HALYARD_PAD_PS;
        else
            g_ps_until = 0u;
    }

    now = rc_time_ms();

    payload_len = halyard_input_build_history_payload(&g_input, &in,
                                                      packet + HALYARD_INPUT_HEADER_LENGTH,
                                                      sizeof(packet) - HALYARD_INPUT_HEADER_LENGTH);
    if (payload_len == 0u && now - g_last_input_history_ms >= RC_INPUT_HISTORY_REPEAT_MS)
        payload_len = halyard_input_repeat_history_payload(&g_input, packet + HALYARD_INPUT_HEADER_LENGTH,
                                                           sizeof(packet) - HALYARD_INPUT_HEADER_LENGTH);
    if (payload_len > 0u) {
        size_t total = HALYARD_INPUT_HEADER_LENGTH + payload_len;

        g_last_input_history_ms = now;
        (void)halyard_input_write_header(0x01u, g_input.history_seq++, packet, sizeof(packet));
        takion_control_sealer_seal_input(&g_sealer, packet, total, HALYARD_INPUT_HEADER_LENGTH);
        if (sendto(g_stream_channel.sock, packet, total, 0,
                   (struct sockaddr *)&g_stream_channel.peer,
                   sizeof(g_stream_channel.peer)) >= 0)
            out->input_history_packets++;
    }

    if (!g_input.have_previous || now - g_last_input_state_ms >= RC_INPUT_STATE_INTERVAL_MS) {
        size_t total;

        payload_len = halyard_input_build_state_payload(&in, packet + HALYARD_INPUT_HEADER_LENGTH,
                                                        sizeof(packet) - HALYARD_INPUT_HEADER_LENGTH);
        total = HALYARD_INPUT_HEADER_LENGTH + payload_len;
        (void)halyard_input_write_header(0x06u, g_input.state_seq++, packet, sizeof(packet));
        takion_control_sealer_seal_input(&g_sealer, packet, total, HALYARD_INPUT_HEADER_LENGTH);
        if (sendto(g_stream_channel.sock, packet, total, 0,
                   (struct sockaddr *)&g_stream_channel.peer,
                   sizeof(g_stream_channel.peer)) >= 0)
            out->input_state_packets++;
        g_last_input_state_ms = now;
    }

    /* Updated once both payloads are built: the history diff is against the previous frame. */
    g_input.previous = in;
    g_input.have_previous = 1;
}

/*
 * What this client owes the console on a timer: input, loss reports, the CONNECTION_QUALITY step and
 * the repeated keyframe request. Called at the top of the hold loop and from inside the drain.
 */
static void send_periodic(halyard_control_session *session, rc_connect_result *out,
                          uint64_t *next_loss_report)
{
    uint64_t now = rc_time_ms();

    (void)session;

    if (now >= g_next_input_poll) {
        send_input(out);
        g_next_input_poll = now + RC_INPUT_POLL_INTERVAL_MS;
    }

    /* Loss reports: what arrived and what did not, from the demuxer. stream_demux_take_packet_stats
     * resets on read, so each report covers its own window. */
    if (out->demux_ready && now >= *next_loss_report) {
        long got = 0, missed = 0;
        uint8_t report[TAKION_LOSS_REPORT_SIZE];
        size_t fn;

        stream_demux_take_packet_stats(&g_demux, &got, &missed);
        out->units_received += got;
        out->units_lost += missed;
        g_overlay_units_lost = (unsigned long)out->units_lost;

        fn = takion_loss_report_build((unsigned long)(got < 0 ? 0 : got),
                                     (unsigned long)(missed < 0 ? 0 : missed),
                                     report, sizeof(report));
        if (fn > 0u) {
            takion_control_sealer_seal_loss_report(&g_sealer, report, fn);
            if (sendto(g_stream_channel.sock, report, fn, 0,
                       (struct sockaddr *)&g_stream_channel.peer,
                       sizeof(g_stream_channel.peer)) >= 0)
                out->loss_reports_sent++;
        }
        *next_loss_report = now + RC_LOSS_REPORT_INTERVAL_MS;
    }

    /*
     * Ask for less when the pictures are too finely sliced for this decoder. The policy lives in the
     * port because the trigger is a property of cellVdec: slice count follows the bitrate, and loss
     * reports cannot express it because nothing is being lost.
     */
    if (g_connquality_enabled && out->demux_ready && now >= g_next_connquality) {
        unsigned slices = rc_decode_vdec_au_max_slices();

        if (slices >= RC_VDEC_SLICES_WARN && g_connquality_target > RC_CONNQUALITY_FLOOR_KBPS) {
            uint8_t msg[48];
            size_t mn;

            g_connquality_target = (g_connquality_target * RC_CONNQUALITY_STEP_PERCENT) / 100u;
            if (g_connquality_target < RC_CONNQUALITY_FLOOR_KBPS)
                g_connquality_target = RC_CONNQUALITY_FLOOR_KBPS;

            mn = takion_control_build_connection_quality(g_connquality_target,
                                                         (double)out->measured_rtt_ms,
                                                         0.0, msg, sizeof(msg));
            if (mn > 0u
                && takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION, msg, mn)) {
                out->connquality_sent++;
                out->connquality_target = (int)g_connquality_target;

                /* Do not set g_awaiting_keyframe here: the check below would then repeat an IDR
                 * request every 200 ms until a keyframe arrives. */
            }
        }
        g_next_connquality = now + RC_CONNQUALITY_INTERVAL_MS;
    }

    /* A frame the decoder never saw breaks the reference chain as a lost packet does, so it needs a
     * keyframe too. */
    if (rc_decode_vdec_take_chain_broken())
        g_awaiting_keyframe = 1;

    /* Still waiting for a keyframe, so ask again. */
    if (g_awaiting_keyframe)
        request_idr(now);
}

/* The longest the socket goes unread, measured. */
static uint64_t g_last_drain_ms;
static unsigned g_worst_read_gap_ms;

/* Each phase of the loop is timed and its worst reported. */
static unsigned g_worst_drain_ms;
static unsigned g_worst_decode_ms;
static unsigned g_worst_other_ms;
static uint64_t g_ingest_ticks;
static unsigned g_ingest_calls;

/* Times the crypto share of stream_demux_ingest by wrapping the demuxer's crypto seam: this callback
 * does exactly what stream_demux_packet_crypto's does and times it. */
static uint64_t g_crypto_ticks;
static unsigned g_crypto_calls;

static int timed_open_packet(void *ctx, uint8_t *packet, size_t packet_length,
                             uint32_t keystream_offset, int payload_offset)
{
    stream_packet_crypto *crypto = (stream_packet_crypto *)ctx;
    uint64_t t0 = rc_tick();
    int ok;

    if (!stream_packet_crypto_verify(crypto, keystream_offset, packet, packet_length,
                                     STREAM_HEADER_TAG_OFFSET, 0)) {
        ok = 0;
    } else {
        stream_packet_crypto_crypt_payload(crypto, keystream_offset, packet + payload_offset,
                                           packet_length - (size_t)payload_offset);
        ok = 1;
    }

    g_crypto_ticks += rc_tick() - t0;
    g_crypto_calls++;
    return ok;
}

/*
 * Takes whatever A/V is waiting, up to RC_AV_DRAIN_BURST datagrams, and feeds it to the demuxer.
 * Returns how many datagrams it took. The socket must not go more than one decode unread.
 */
static int drain_av(halyard_control_session *session, rc_connect_result *out,
                    uint64_t *next_loss_report)
{
    int drained;

    uint64_t drain_started;

    {
        uint64_t now = rc_time_ms();

        if (g_last_drain_ms != 0u) {
            uint64_t gap = now - g_last_drain_ms;

            if (gap > (uint64_t)g_worst_read_gap_ms)
                g_worst_read_gap_ms = (unsigned)gap;
        }
        drain_started = now;
    }

    drained = 0;
    while (drained < RC_AV_DRAIN_BURST) {
        /* The timers are checked in here too. See send_periodic. */
        send_periodic(session, out, next_loss_report);

        uint8_t peek[STREAM_HEADER_LENGTH];
        ssize_t peeked = recvfrom(g_stream_channel.sock, peek, sizeof(peek), MSG_PEEK,
                                  NULL, NULL);

        if (peeked <= 0)
            break;                                   /* nothing waiting */
        if ((unsigned)(peek[0] & 0x0fu) == 0u)
            break;                                   /* control - takion_channel_poll owns it */
        drained++;
        {
            /* Not the control association - take it and account for it here. */
            uint8_t packet[TAKION_MAX_PACKET];
            ssize_t n = recvfrom(g_stream_channel.sock, packet, sizeof(packet), 0, NULL, NULL);

            if (n >= (ssize_t)STREAM_HEADER_LENGTH) {
                unsigned base = (unsigned)(packet[0] & 0x0fu);

                out->av_packets++;
                out->av_bytes += (unsigned long)n;
                if (base == STREAM_HEADER_TYPE_VIDEO)
                    out->av_video++;
                else if (base == STREAM_HEADER_TYPE_AUDIO)
                    out->av_audio++;
                else
                    out->av_other++;

                /*
                 * No separate verify here: the demuxer verifies and decrypts each packet through its
                 * own crypto seam. The A/V rule it enforces: tag at offset 10, keystream offset read
                 * from the packet at 14, and only the tag zeroed in the AAD, which is not the control
                 * rule. av_ingested counts what was handed to the demuxer.
                 */
                if (out->demux_ready) {
                    /* Timed for the summary. */
                    uint64_t t0 = rc_tick();

                    stream_demux_ingest(&g_demux, packet, (size_t)n);
                    g_ingest_ticks += rc_tick() - t0;
                    g_ingest_calls++;
                    out->av_ingested++;
                }
            }
        }
    }
    if ((unsigned)drained > out->av_worst_burst)
        out->av_worst_burst = (unsigned)drained;

    {
        uint64_t now = rc_time_ms();
        uint64_t spent = now - drain_started;

        if (spent > (uint64_t)g_worst_drain_ms)
            g_worst_drain_ms = (unsigned)spent;
        /* The gap is measured from the END of a drain: that is when the socket was last emptied. */
        g_last_drain_ms = now;
    }
    return drained;
}

static void on_picture(void *ctx, const unsigned char *y, const unsigned char *u,
                       const unsigned char *v, int y_stride, int uv_stride, int width, int height)
{
    unsigned us;

    (void)ctx;

    /* Wait up to RC_BLIT_WAIT_MS for the display, asking before converting, then drop the picture
     * whole. This is the decode thread, so the wait does not stop the socket being drained. */
    {
        unsigned waited = 0u;

        while (!rc_video_present_ready()) {
            if (waited >= RC_BLIT_WAIT_MS) {
                g_pictures_dropped++;
                return;
            }
            rc_sleep_ms(1u);
            waited++;
        }
        if (waited > g_blit_worst_wait_ms)
            g_blit_worst_wait_ms = waited;
    }

    us = rc_video_blit_yuv420(y, u, v, y_stride, uv_stride, width, height);
    if (us == 0u)
        return;   /* the display is not open, or the picture does not fit - not an error here */

    if (g_menu_open)
        draw_session_menu();
    else
        draw_overlay();

    rc_video_flip();
    g_blits++;
    g_last_picture_ms = rc_time_ms();
    if (g_session.phase != RC_PHASE_STREAMING)
        say(RC_PHASE_STREAMING, "Streaming", NULL, NULL);
    g_blit_us_total += us;
    if (us > g_blit_worst_us)
        g_blit_worst_us = us;
}

/* Design pixels, against a 1920x1080 screen. rc_overlay_px converts each to what the television
 * negotiated. */
#define OV_PAD      rc_overlay_px(20)
#define OV_HEAD_H   rc_overlay_px(48)
#define OV_LABEL_X  rc_overlay_px(24)
#define OV_VALUE_X  rc_overlay_px(186)
#define OV_NUM_R    rc_overlay_px(330)     /* right edge of the value column */
#define OV_SPARK_X  rc_overlay_px(354)
#define OV_SPARK_W  rc_overlay_px(240)
#define OV_ROW_H    rc_overlay_px(34)

/* The asked bitrate in the unit of the live figure beside it (the launch spec carries kbps). Writes
 * the number into `out` and returns the unit. */
static const char *bitrate_text(int kbps, char *out, size_t out_size)
{
    if (kbps >= 1000) {
        int whole = kbps / 1000;
        int tenth = (kbps % 1000) / 100;

        /* No trailing .0 on a round number. */
        if (tenth == 0)
            snprintf(out, out_size, "%d", whole);
        else
            snprintf(out, out_size, "%d.%d", whole, tenth);
        return " Mbit/s asked";
    }
    snprintf(out, out_size, "%d", kbps);
    return " kbit/s asked";
}

/* The panel's geometry, read by the fill, the blit and the row layout. The height counts the hint line
 * at the bottom. */
static void menu_geometry(int *out_w, int *out_h, int *out_rows)
{
    int n = menu_rows();

    *out_rows = n;
    *out_w = rc_overlay_width();
    *out_h = rc_overlay_px(24)                    /* top padding                  */
           + rc_overlay_px(44)                    /* the title's own advance      */
           + rc_overlay_px(46) * n                /* the rows                     */
           + rc_overlay_px(4) + rc_overlay_px(46) /* the hint, in a row's own box */
           + rc_overlay_px(24);                   /* bottom padding               */
}

/* Rasterises the panel. Only called when something on it has changed - see g_menu_drawn. */
static void paint_session_menu(void)
{
    const char *const *rows = (g_menu_page == 0) ? kMenuRows : kRestRows;
    const char *title = (g_menu_page == 0) ? "Ripcord" : "Disconnect";
    /* The Disconnect row says what it will do under the standing preference. */
    const char *disconnect = (g_rest_pref == 1) ? "Disconnect and rest the console"
                           : (g_rest_pref == 2) ? "Disconnect"
                                                : "Disconnect...";
    /* What Circle does, shown as the button's shape and then the word. */
    const char *hint = (g_menu_page == 0) ? "Resume" : "Back";
    int pad = rc_overlay_px(24);
    int row_h = rc_overlay_px(46);
    int w, h, n, y, i;

    menu_geometry(&w, &h, &n);
    y = pad;

    rc_overlay_rect(0, 0, w, h, 0xE80E1218u);
    (void)rc_overlay_text(pad, y, 2, RC_OV_TEXT, "%s", title);
    y += rc_overlay_px(44);

    for (i = 0; i < n; i++) {
        if (i == g_menu_row)
            rc_overlay_blend_rect(pad / 2, y - rc_overlay_px(6), w - pad, row_h, 0x402D7DF6u);
        (void)rc_overlay_text(pad, y, 1, (i == g_menu_row) ? RC_OV_TEXT : RC_OV_LABEL, "%s",
                              (g_menu_page == 0 && i == 2) ? disconnect : rows[i]);
        if (g_menu_page == 0 && i == 1)
            rc_overlay_text_right(w - pad, y, 1, rc_overlay_shown() ? RC_OV_GOOD : RC_OV_TRACK,
                                  "%s", rc_overlay_shown() ? "on" : "off");
        y += row_h;
    }

    /* The glyph is a square box `g` on a side, and the word is centred against that box
     * (rc_overlay_text_y). */
    {
        int g = rc_overlay_cap_height(1) + rc_overlay_px(6);
        int gy = y + rc_overlay_px(4);
        int gx = pad;

        gx += rc_overlay_glyph(HALYARD_PAD_CIRCLE, gx, gy, g, RC_OV_TEXT) + rc_overlay_px(12);
        gx += rc_overlay_text(gx, rc_overlay_text_y(gy, g, 1), 1, RC_OV_LABEL, "%s", hint);

        /* Only on the menu page: the picture behind this panel is still live. */
        if (g_menu_page == 0)
            (void)rc_overlay_text(gx + rc_overlay_px(36), rc_overlay_text_y(gy, g, 1), 1,
                                  RC_OV_TRACK, "%s", "the session is still running");
    }
}

/* Drawn in the diagnostics panel's own space: the two are never shown at once. */
static void draw_session_menu(void)
{
    /* Everything this panel shows, as one number. If it has not changed, the cached bitmap is blitted
     * again and nothing is drawn. */
    int state = (g_menu_page * 4096) + (g_menu_row * 64) + (g_rest_pref * 8)
              + (rc_overlay_shown() ? 1 : 0);
    int w, h, n;

    menu_geometry(&w, &h, &n);

    if (state != g_menu_drawn && rc_overlay_begin_now()) {
        g_menu_drawn = state;
        paint_session_menu();
    }

    /* Blitted every frame either way, because the picture underneath is redrawn each time. */
    rc_overlay_end_now(rc_overlay_px(48), rc_overlay_px(32), w, h);
}

/*
 * The diagnostics panel. rc_overlay.c owns the bitmap and the primitives; this owns what is shown.
 *
 * Everything is read from counters in main memory: the buffer being drawn on is RSX memory and must
 * only be written.
 *
 * Two columns, with numbers right-aligned to a fixed edge.
 */
static void draw_overlay(void)
{
    const rc_overlay_bucket *now;
    unsigned peak_fps = 0u, low_fps = 0xffffffffu, peak_lost = 0u;
    unsigned long peak_bytes = 0ul;
    unsigned fps_series[RC_OVERLAY_WINDOW];
    unsigned mbps_series[RC_OVERLAY_WINDOW];
    unsigned lost_series[RC_OVERLAY_WINDOW];
    unsigned series_n = 0u;
    unsigned i;
    int y;
    int small_drop;

    if (!rc_overlay_on())
        return;

    /* Fed every frame; the bitmap behind it is only rebuilt a few times a second. */
    overlay_tick();
    g_win[g_win_slot].frames++;
    g_win[g_win_slot].bytes += (unsigned long)(g_tally.video_bytes - g_win_last_bytes);
    g_win_last_bytes = (unsigned long)g_tally.video_bytes;
    g_win[g_win_slot].lost += (unsigned)(g_overlay_units_lost - g_win_last_lost);
    g_win_last_lost = g_overlay_units_lost;

    /* rc_overlay_end must run even when begin declines: the text is rebuilt a few times a second, but
     * the copy is queued every frame because the picture blit overwrites the back buffer each time. */
    if (!rc_overlay_begin()) {
        rc_overlay_end();
        return;
    }

    now = overlay_latest();

    /* How far to drop the small text so it shares a baseline with the large figure beside it. */
    small_drop = rc_overlay_ascent(2) - rc_overlay_ascent(1);

    /* Oldest to newest, skipping the bucket in progress, which always reads low. */
    for (i = 1u; i <= RC_OVERLAY_WINDOW; i++) {
        unsigned at = (g_win_slot + i) % RC_OVERLAY_WINDOW;

        if (at == g_win_slot)
            continue;
        fps_series[series_n] = g_win[at].frames;
        mbps_series[series_n] = (unsigned)((g_win[at].bytes * 8ul) / 100000ul);   /* tenths of a Mbps */
        lost_series[series_n] = g_win[at].lost;
        series_n++;

        if (g_win[at].frames > peak_fps)
            peak_fps = g_win[at].frames;
        if (g_win[at].frames < low_fps)
            low_fps = g_win[at].frames;
        if (g_win[at].bytes > peak_bytes)
            peak_bytes = g_win[at].bytes;
        if (g_win[at].lost > peak_lost)
            peak_lost = g_win[at].lost;
    }
    if (low_fps == 0xffffffffu)
        low_fps = 0u;

    /* ---- panel ------------------------------------------------------------------------------- */
    rc_overlay_rect(0, 0, rc_overlay_width(), rc_overlay_height(), RC_OV_PANEL);
    rc_overlay_rect(0, 0, rc_overlay_width(), OV_HEAD_H, RC_OV_HEADER);
    rc_overlay_rect(0, 0, rc_overlay_px(7), OV_HEAD_H, RC_OV_ACCENT);
    rc_overlay_rect(0, OV_HEAD_H, rc_overlay_width(), 1, RC_OV_EDGE);
    /* A one-pixel edge on all four sides. */
    rc_overlay_rect(0, 0, rc_overlay_width(), 1, RC_OV_EDGE);
    rc_overlay_rect(0, rc_overlay_height() - 1, rc_overlay_width(), 1, RC_OV_EDGE);
    rc_overlay_rect(0, 0, 1, rc_overlay_height(), RC_OV_EDGE);
    rc_overlay_rect(rc_overlay_width() - 1, 0, 1, rc_overlay_height(), RC_OV_EDGE);

    /* One baseline, two sizes: each run is placed at (baseline - its own ascent). */
    {
        int base = rc_overlay_px(34);
        int big = rc_overlay_ascent(2);
        int small = rc_overlay_ascent(1);
        int at = OV_PAD;

        at += rc_overlay_text(at, base - big, 2, RC_OV_TEXT, "Ripcord");
        /* The version as the XMB states it, not our build counter. See rc_shell.c. */
        rc_overlay_num(at + rc_overlay_px(12), base - small, 1, RC_OV_LABEL, RC_PS3_VERSION);
        rc_overlay_text_right(rc_overlay_width() - OV_PAD, base - small, 1, RC_OV_LABEL,
                              "PlayStation 3");
    }

    /* ---- what the stream is ------------------------------------------------------------------ */
    y = OV_HEAD_H + rc_overlay_px(14);
    rc_overlay_text(OV_LABEL_X, y + 2, 1, RC_OV_LABEL, "Stream");
    if (g_stream_is_hevc) {
        rc_overlay_text(OV_VALUE_X, y, 1, RC_OV_BAD, "HEVC - this decoder is H.264 only");
    } else {
        /* The geometry is monospaced because it is read as a value. */
        int at = OV_VALUE_X;

        at += rc_overlay_num(at, y, 1, RC_OV_TEXT, "%dx%d @%d",
                             g_live_stats.width, g_live_stats.height, g_overlay_asked_fps);
        rc_overlay_text(at + rc_overlay_px(20), y, 1, RC_OV_TEXT, "H.264 hardware");
    }

    y += OV_ROW_H;
    rc_overlay_text(OV_LABEL_X, y + 2, 1, RC_OV_LABEL, "Path");
    {
        int at = OV_VALUE_X;

        /* Kept short: the panel shrinks with the screen and the text does not. */
        at += rc_overlay_text(at, y, 1, RC_OV_LABEL, "%s scaler, %s, ",
                              g_overlay_hw_scale ? "RSX" : "SPE",
                              rc_decode_vdec_picture_in_vram() ? "zero copy" : "one copy");
        {
            char rate[16];
            const char *unit = bitrate_text(g_overlay_asked_kbps, rate, sizeof(rate));

            at += rc_overlay_num(at, y, 1, RC_OV_LABEL, "%s", rate);
            rc_overlay_text(at + rc_overlay_px(4), y, 1, RC_OV_LABEL, "%s", unit);
        }
    }

    y += OV_ROW_H - rc_overlay_px(2);
    rc_overlay_rect(OV_PAD, y, rc_overlay_width() - OV_PAD * 2, 1, RC_OV_EDGE);

    /* ---- the live figures -------------------------------------------------------------------- */
    y += rc_overlay_px(12);
    rc_overlay_text(OV_LABEL_X, y + small_drop, 1, RC_OV_LABEL, "Frames/s");
    rc_overlay_num_right(OV_NUM_R, y, 2,
                         now->frames >= 55u ? RC_OV_GOOD
                                            : (now->frames >= 40u ? RC_OV_WARN : RC_OV_BAD),
                         "%u", now->frames);
    rc_overlay_bars(OV_SPARK_X, y, OV_SPARK_W, rc_overlay_px(20), fps_series, series_n,
                    (peak_fps > 60u) ? peak_fps : 60u, RC_OV_ACCENT);
    /* The label is placed from the number's measured width, here and on the two rows below. */
    {
        int w = rc_overlay_num_width(1, "%u", low_fps);

        rc_overlay_text_right(rc_overlay_width() - OV_PAD - w - rc_overlay_px(10), y + small_drop, 1, RC_OV_LABEL, "low");
        rc_overlay_num_right(rc_overlay_width() - OV_PAD, y + small_drop, 1, RC_OV_LABEL, "%u", low_fps);
    }

    y += OV_ROW_H + rc_overlay_px(4);
    rc_overlay_text(OV_LABEL_X, y + small_drop, 1, RC_OV_LABEL, "Mbit/s");
    rc_overlay_num_right(OV_NUM_R, y, 2, RC_OV_TEXT, "%lu.%lu",
                         (now->bytes * 8ul) / 1000000ul, ((now->bytes * 8ul) / 100000ul) % 10ul);
    rc_overlay_bars(OV_SPARK_X, y, OV_SPARK_W, rc_overlay_px(20), mbps_series, series_n,
                    (unsigned)((peak_bytes * 8ul) / 100000ul), RC_OV_GOOD);
    {
        unsigned long whole = (peak_bytes * 8ul) / 1000000ul;
        unsigned long tenth = ((peak_bytes * 8ul) / 100000ul) % 10ul;
        int w = rc_overlay_num_width(1, "%lu.%lu", whole, tenth);

        rc_overlay_text_right(rc_overlay_width() - OV_PAD - w - rc_overlay_px(10), y + small_drop, 1, RC_OV_LABEL, "peak");
        rc_overlay_num_right(rc_overlay_width() - OV_PAD, y + small_drop, 1, RC_OV_LABEL, "%lu.%lu",
                             whole, tenth);
    }

    y += OV_ROW_H + rc_overlay_px(4);
    rc_overlay_text(OV_LABEL_X, y + small_drop, 1, RC_OV_LABEL, "Lost/s");
    rc_overlay_num_right(OV_NUM_R, y, 2, peak_lost > 0u ? RC_OV_WARN : RC_OV_TEXT, "%u", now->lost);
    /* A sparkline for loss too, scaled against its own peak: loss has no natural maximum. */
    rc_overlay_bars(OV_SPARK_X, y, OV_SPARK_W, rc_overlay_px(20), lost_series, series_n,
                    (peak_lost > 0u) ? peak_lost : 1u,
                    peak_lost > 0u ? RC_OV_WARN : RC_OV_TRACK);
    {
        int w = rc_overlay_num_width(1, "%u", peak_lost);

        rc_overlay_text_right(rc_overlay_width() - OV_PAD - w - rc_overlay_px(10), y + small_drop, 1, RC_OV_LABEL, "peak");
        rc_overlay_num_right(rc_overlay_width() - OV_PAD, y + small_drop, 1, RC_OV_LABEL, "%u", peak_lost);
    }

    /* ---- timing and faults ------------------------------------------------------------------- */
    y += OV_ROW_H + rc_overlay_px(2);
    rc_overlay_rect(OV_PAD, y, rc_overlay_width() - OV_PAD * 2, 1, RC_OV_EDGE);
    y += rc_overlay_px(14);

    {
        unsigned long hz = (unsigned long)rc_tick_hz();
        unsigned decode_us = (hz > 0ul && g_live_stats.frames_in > 0)
            ? (unsigned)(((g_live_stats.decode_ticks * 1000000ull) / hz)
                         / (unsigned long long)g_live_stats.frames_in)
            : 0u;

        int at = OV_VALUE_X;

        rc_overlay_text(OV_LABEL_X, y, 1, RC_OV_LABEL, "Time");
        at += rc_overlay_num(at, y, 1, RC_OV_TEXT, "%u", decode_us);
        at += rc_overlay_text(at + rc_overlay_px(6), y, 1, RC_OV_LABEL, " us decode") + rc_overlay_px(6);
        at += rc_overlay_num(at + rc_overlay_px(20), y, 1, RC_OV_TEXT, "%u",
                             g_blits ? (unsigned)(g_blit_us_total / g_blits) : 0u) + rc_overlay_px(20);
        rc_overlay_text(at + rc_overlay_px(6), y, 1, RC_OV_LABEL, " us present");
    }

    /* Faults stay cumulative: one that happened and stopped is still worth showing. */
    y += OV_ROW_H;
    {
        rc_audio_stats a;
        int bad;

        rc_audio_stats_get(&a);
        bad = (g_idr_requests > 8u || g_frames_overrun > 0u
               || a.decode_errors > 0u || a.silence_written > 0u);

        int at = OV_VALUE_X;
        uint32_t c = bad ? RC_OV_WARN : RC_OV_LABEL;

        rc_overlay_text(OV_LABEL_X, y, 1, RC_OV_LABEL, "Since start");
        at += rc_overlay_num(at, y, 1, c, "%u", g_idr_requests);
        at += rc_overlay_text(at + rc_overlay_px(6), y, 1, RC_OV_LABEL, " keyframes,") + rc_overlay_px(6);
        at += rc_overlay_num(at + rc_overlay_px(12), y, 1, c, "%u", g_frames_overrun) + rc_overlay_px(12);
        at += rc_overlay_text(at + rc_overlay_px(6), y, 1, RC_OV_LABEL, " overrun,") + rc_overlay_px(6);
        at += rc_overlay_num(at + rc_overlay_px(12), y, 1, c, "%u",
                             a.decode_errors + a.silence_written) + rc_overlay_px(12);
        rc_overlay_text(at + rc_overlay_px(6), y, 1, RC_OV_LABEL, " audio");
    }

    rc_overlay_end();
}

/*
 * The packed-RGB sink: on_picture without the conversion, which the decoder has already done. If the
 * SPE scale returns 0 the picture is dropped and counted, because there is no PPE scaler.
 */
static void on_picture_rgb(void *ctx, const unsigned char *argb, int stride, int width, int height)
{
    unsigned us;

    (void)ctx;

    if (!g_live_open)
        return;

    {
        unsigned waited = 0u;

        while (!rc_video_present_ready()) {
            if (waited >= RC_BLIT_WAIT_MS) {
                g_pictures_dropped++;
                return;
            }
            rc_sleep_ms(1u);
            waited++;
        }
        if (waited > g_blit_worst_wait_ms)
            g_blit_worst_wait_ms = waited;
    }

    /* No copy at all when the decoder wrote its picture where the RSX can read it: the scaled blit is
     * then the whole present path. Falls back to the copying path on a zero, which is what it answers
     * when the RSX scaler is not selected. */
    us = 0u;
    if (rc_decode_vdec_picture_in_vram()) {
        uint32_t off = rc_decode_vdec_delivered_offset();

        if (off != 0u)
            us = rc_video_blit_rsx_offset(off, width, height);
    }
    if (us == 0u)
        us = rc_video_blit_argb32(argb, stride, width, height);
    if (us == 0u) {
        g_rgb_scale_failed++;
        return;
    }

    if (g_menu_open)
        draw_session_menu();
    else
        draw_overlay();

    rc_video_flip();
    g_blits++;
    g_last_picture_ms = rc_time_ms();
    if (g_session.phase != RC_PHASE_STREAMING)
        say(RC_PHASE_STREAMING, "Streaming", NULL, NULL);
    g_blit_us_total += us;
    if (us > g_blit_worst_us)
        g_blit_worst_us = us;
}

static void on_video_frame(void *userdata, const uint8_t *data, size_t length, int is_keyframe)
{
    (void)userdata;
    g_tally.video_frames++;

    /* Drop everything until a clean picture, when asked to. Counted as arrived first. See
     * g_skip_until_keyframe. */
    if (g_skip_until_keyframe && g_awaiting_keyframe && !is_keyframe) {
        g_frames_skipped++;
        return;
    }

    if (is_keyframe) {
        g_tally.keyframes++;
        /* Cleared when a keyframe arrives, not when the request went out. */
        g_awaiting_keyframe = 0;
    }
    g_tally.video_bytes += (unsigned long)length;
    if (length > (size_t)g_tally.largest_frame)
        g_tally.largest_frame = (unsigned)length;

    /* Counted and dropped, never fed: cellVdec would take these and return success. The tally keeps
     * running so the report can say how much arrived. */
    if (g_stream_is_hevc)
        return;

    /* Copied, not decoded: the demuxer's bytes live only for this call. A frame too large for a slot
     * is counted and dropped. */
    if (length > RC_FRAME_SLOT_BYTES)
        g_frames_oversized++;

    if (g_live_open && length > 0u && length <= RC_FRAME_SLOT_BYTES) {
        int slot;

        /* The decoder thread is the other user of this ring. */
        if (g_decode_thread_up)
            (void)sysMutexLock(g_decode_mutex, 0);

        if (g_frame_count == RC_FRAME_QUEUE_SLOTS) {
            /* Behind. The oldest goes, not the newest, which is the one closest to live. Either way
             * the reference chain is broken, so ask for a keyframe. */
            g_frame_head = (g_frame_head + 1) % RC_FRAME_QUEUE_SLOTS;
            g_frame_count--;
            g_frames_overrun++;
            g_awaiting_keyframe = 1;
        }

        slot = (g_frame_head + g_frame_count) % RC_FRAME_QUEUE_SLOTS;
        memcpy(g_frame_queue[slot], data, length);
        g_frame_length[slot] = length;
        g_frame_count++;
        g_frames_queued++;
        if ((unsigned)g_frame_count > g_queue_worst)
            g_queue_worst = (unsigned)g_frame_count;

        if (g_decode_thread_up) {
            (void)sysMutexUnlock(g_decode_mutex);
            /* Signalled outside the lock: the woken thread would only block re-acquiring it. */
            (void)sysCondSignal(g_decode_cond);
        }
    }
}

/* The consumer. Takes one frame per turn, copies it out under the lock, and decodes with the lock
 * released. */
static void decode_thread_entry(void *arg)
{
    (void)arg;

    for (;;) {
        size_t length = 0u;
        uint64_t started;

        (void)sysMutexLock(g_decode_mutex, 0);
        while (g_frame_count == 0 && !g_decode_quit)
            (void)sysCondWait(g_decode_cond, RC_DECODE_WAIT_US);

        if (g_frame_count > 0) {
            int slot = g_frame_head;

            length = g_frame_length[slot];
            if (length > sizeof(g_decode_buf))
                length = 0u;          /* cannot happen - the producer bounds it - but do not trust it */
            else
                memcpy(g_decode_buf, g_frame_queue[slot], length);

            g_frame_head = (g_frame_head + 1) % RC_FRAME_QUEUE_SLOTS;
            g_frame_count--;
        }
        (void)sysMutexUnlock(g_decode_mutex);

        if (length == 0u) {
            if (g_decode_quit)
                break;              /* asked to stop, and the queue is empty */
            continue;
        }

        started = rc_time_ms();
        (void)rc_decode_live_feed(g_decode_buf, length, &g_live_stats);
        {
            unsigned spent = (unsigned)(rc_time_ms() - started);

            if (spent > g_worst_decode_ms)
                g_worst_decode_ms = spent;
        }
    }

    sysThreadExit(0);
}

static int decode_thread_start(void)
{
    sys_mutex_attr_t mattr;
    sys_cond_attr_t cattr;
    sys_ppu_thread_t self;
    s32 priority = 1001;
    static char name[] = "rc_decode";

    g_decode_quit = 0;

    /* One step below whoever is draining the socket. A larger number is a lower priority on this
     * scheduler. */
    if (sysThreadGetId(&self) == 0) {
        s32 mine = 0;

        if (sysThreadGetPriority(self, &mine) == 0) {
            priority = (mine < 3000) ? mine + 1 : mine;
            g_decode_receive_priority = (int)mine;
        }
    }

    sysMutexAttrInitialize(mattr);
    if (sysMutexCreate(&g_decode_mutex, &mattr) != 0)
        return 0;

    sysCondAttrInitialize(cattr);
    if (sysCondCreate(&g_decode_cond, g_decode_mutex, &cattr) != 0) {
        (void)sysMutexDestroy(g_decode_mutex);
        return 0;
    }

    if (sysThreadCreate(&g_decode_thread, decode_thread_entry, NULL, priority,
                        RC_DECODE_THREAD_STACK, THREAD_JOINABLE, name) != 0) {
        (void)sysCondDestroy(g_decode_cond);
        (void)sysMutexDestroy(g_decode_mutex);
        return 0;
    }

    g_decode_thread_up = 1;
    g_decode_priority = (int)priority;
    return 1;
}

static void decode_thread_stop(void)
{
    u64 retval = 0;

    if (!g_decode_thread_up)
        return;

    /* Set under the lock so a consumer about to wait sees it. A missed signal costs 50 ms. */
    (void)sysMutexLock(g_decode_mutex, 0);
    g_decode_quit = 1;
    (void)sysMutexUnlock(g_decode_mutex);
    (void)sysCondSignal(g_decode_cond);

    (void)sysThreadJoin(g_decode_thread, &retval);
    (void)sysCondDestroy(g_decode_cond);
    (void)sysMutexDestroy(g_decode_mutex);
    g_decode_thread_up = 0;
}

static void on_audio_frame(void *userdata, const uint8_t *data, size_t length)
{
    (void)userdata;
    g_tally.audio_frames++;
    g_tally.audio_bytes += (unsigned long)length;

    /* Decoded here, on the receive thread: Opus is about 1% of a frame's work. See rc_audio_ps3.h. */
    rc_audio_submit(data, length);
}

static uint64_t g_last_idr_request_ms;


/* Asks for a keyframe, throttled: one IDR repairs the whole reference chain. */
static void request_idr(uint64_t now)
{
    uint8_t request[8];
    size_t request_len;

    if (now - g_last_idr_request_ms < RC_IDR_REQUEST_MIN_MS)
        return;
    g_last_idr_request_ms = now;

    request_len = takion_control_build_bare(TAKION_CONTROL_IDR_REQUEST, request, sizeof(request));
    if (request_len > 0u
        && takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION, request, request_len))
        g_idr_requests++;
}

/*
 * Loss breaks the reference chain, and every frame after it is undecodable until the next keyframe,
 * which the console sends only when asked. One request per loss event is not enough: this sets
 * g_awaiting_keyframe, and send_periodic repeats the request until a keyframe arrives.
 */
static void on_video_loss(void *userdata, int first_frame_index, int last_frame_index)
{
    uint64_t now;

    (void)userdata;
    (void)first_frame_index;
    (void)last_frame_index;
    g_tally.corrupt_events++;

    /* Ask for a fresh IDR, throttled. */
    g_awaiting_keyframe = 1;
    now = rc_time_ms();
    request_idr(now);
}

/*
 * The senkusha legs the console gates on. Before it will answer the stream channel's SESSION_REQUEST it
 * wants the PROTOCOL_VERSION exchange and a keyless SESSION exchange to have happened on this channel.
 *
 * The echo and MTU measurement legs run last, after that exchange. They produce the rtt and mtu the
 * launch spec declares. A probe that fails leaves the defaults declared: rtt 0 and RC_DECLARED_MTU.  [X]
 */
static int senkusha_legs(halyard_control_session *session, rc_connect_result *out)
{
    uint8_t payload[256];
    size_t payload_len;

    /* PROTOCOL_VERSION_REQUEST{supportedVersions=[9]}, as a literal. Field 31 length-delimited is
     * (31 << 3) | 2 = 250, which is >= 0x80 and therefore a two-byte varint tag: 0xFA 0x01. */
    {
        static const uint8_t kVersionRequest[] = {
            0x08, 0x1F,                   /* field 1 (type) varint = 31, PROTOCOL_VERSION_REQUEST */
            0xFA, 0x01, 0x02, 0x08, 0x09  /* field 31, length 2: { field 1 varint = 9 }           */
        };
        memcpy(payload, kVersionRequest, sizeof(kVersionRequest));
        payload_len = sizeof(kVersionRequest);
    }

    if (!takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_PROTOCOL_VERSION, payload, payload_len))
        return 0;
    {
        /* Timed: answering a version request is very nearly all path time. */
        uint64_t asked_ms = rc_time_ms();

        if (takion_channel_await_control(&g_senkusha_channel, RC_TAKION_PROTOCOL_VERSION_ACK,
                                         RC_TAKION_REPLY_MS, service_control_tick, session, NULL, NULL)) {
            out->senkusha_version_ack = 1;
            g_version_rtt_ms = (int)(rc_time_ms() - asked_ms);
        }
    }

    /* The keyless SESSION_REQUEST: client version 9, empty session key and launch spec, four zero
     * encryptedKey bytes, and no ECDH fields. Its entire purpose is to have happened. */
    {
        takion_session_request request;
        static const uint8_t kZeroKey[4] = { 0, 0, 0, 0 };

        memset(&request, 0, sizeof(request));
        request.client_version = 9;
        request.session_key = "";
        request.session_key_length = 0;
        request.launch_spec_json = "";
        request.launch_spec_json_length = 0;
        request.encrypted_key = kZeroKey;
        request.encrypted_key_length = sizeof(kZeroKey);

        payload_len = takion_control_build_session_request(&request, payload, sizeof(payload));
        if (payload_len == 0u)
            return 0;
        if (!takion_channel_send(&g_senkusha_channel, TAKION_CHANNEL_SESSION, payload, payload_len))
            return 0;
        if (!takion_channel_await_control(&g_senkusha_channel, TAKION_CONTROL_SESSION_REPLY,
                                          RC_TAKION_REPLY_MS, service_control_tick, session, NULL, NULL))
            return 0;
    }

    out->senkusha_complete = 1;

    /* The measurement legs, before the launch spec is built. The declared RTT is an input the console's
     * rate controller uses. Best-effort: a failed probe leaves the declared defaults in place. */
    senkusha_echo_probe(session, out);
    senkusha_mtu_probe(session, out);
    return 1;
}

/*
 * SESSION_REQUEST -> SESSION_REPLY -> the four per-direction stream keys.
 *
 * The launch spec travels encrypted under the control session's field cipher at counter 0 and base64'd.
 * The 16-byte handshake key embedded in its plaintext is the key the console signs its ECDH public
 * point under. takion_session_negotiator_accept_reply checks that signature and refuses the reply if
 * it fails.
 */
static int stream_session_exchange(const halyard_pairing_record *rec,
                                   halyard_control_session *session, rc_connect_result *out)
{
    /* The versions this client is willing to speak. 12 is absent. */
    static const uint32_t kSupportedVersions[] = { 9u, 10u, 11u, 13u, 14u, 15u, 16u, 17u };

    uint8_t handshake_key[16];
    halyard_launch_spec_params params;
    uint8_t version_msg[64];
    size_t spec_len, b64_len, request_len, version_len;
    const uint8_t *reply = NULL;
    size_t reply_len = 0u;
    uint32_t version = TAKION_CLIENT_VERSION;
    int ok = 0;

    /*
     * Negotiate the version on this channel first, and use what the console picks: the ECDH curve is
     * chosen from the negotiated version. The senkusha channel's version exchange does not count for
     * this.
     */
    version_len = takion_control_build_protocol_version_request(
        kSupportedVersions, sizeof(kSupportedVersions) / sizeof(kSupportedVersions[0]),
        version_msg, sizeof(version_msg));
    if (version_len > 0u
        && takion_channel_send(&g_stream_channel, TAKION_CHANNEL_PROTOCOL_VERSION,
                               version_msg, version_len)) {
        const uint8_t *ack = NULL;
        size_t ack_len = 0u;

        if (takion_channel_await_control(&g_stream_channel, TAKION_CONTROL_PROTOCOL_VERSION_ACK,
                                         RC_TAKION_REPLY_MS, service_control_tick, session,
                                         &ack, &ack_len)) {
            uint32_t agreed = 0u;

            out->stream_version_acked = 1;
            /* A missing version field is not an error: fall back to what we asked for. */
            if (takion_control_parse_protocol_version_ack(ack, ack_len, &agreed) && agreed != 0u)
                version = agreed;
        }
    }
    out->stream_version = (unsigned)version;

    if (!rc_random_bytes(handshake_key, sizeof(handshake_key)))
        return 0;
    out->stream_build_step = RC_STREAM_STEP_RANDOM;

    memset(&params, 0, sizeof(params));
    params.width = (rec->stream_width > 0) ? rec->stream_width : 640;
    params.height = (rec->stream_height > 0) ? rec->stream_height : 360;

    /*
     * Never ask for more than 720p. The limit is the reference buffer, not the pixel rate.
     *
     * cellVdec opens at H.264 level 4.2 and no higher (vdecQueryAttr accepts exactly 10..42). The
     * console encodes with nine reference frames, and 4.2 allows 34,816 macroblocks of decoded picture
     * buffer: nine 720p frames need 32,400 and fit, nine 1080p frames need 73,440 and do not. Given
     * such a stream the decoder accepts every access unit, reports no error and produces black
     * pictures.
     *
     * Frame rate is not capped: 720p60 is 216,000 macroblocks a second against 4.2's ceiling of
     * 522,240.
     */
    if (params.height > 720 || params.width > 1280) {
        out->resolution_capped_from_width = params.width;
        out->resolution_capped_from_height = params.height;
        params.width = 1280;
        params.height = 720;
    }
    params.fps = (rec->fps == 60) ? 60 : 30;
    params.bitrate_kbps = (rec->stream_bitrate_kbps > 0) ? rec->stream_bitrate_kbps : 2000;
    out->declared_bitrate_kbps = params.bitrate_kbps;
    params.mtu = (g_measured_mtu > 0) ? g_measured_mtu : RC_DECLARED_MTU;
    params.rtt_ms = g_measured_rtt_ms;   /* 0 if the echo probe did not get a majority */
    params.is_hevc = 0;  /* H.264 only                                            */
    params.is_hdr = 0;
    params.single_resolution = !rec->is_ps5;

    out->asked_width = params.width;
    out->asked_height = params.height;
    out->asked_fps = params.fps;

    spec_len = halyard_launch_spec_build(&params, handshake_key, g_launch_spec, sizeof(g_launch_spec));
    if (spec_len == 0u)
        goto done;
    out->launch_spec_bytes = (unsigned)spec_len;
    out->stream_build_step = RC_STREAM_STEP_SPEC;

    /* AES-128-OFB under the control session's field context at counter 0, in place. */
    halyard_control_streaminfo_crypt(&session->ctrl, 0,
                                     (const uint8_t *)g_launch_spec, (uint8_t *)g_launch_spec, spec_len);

    b64_len = rc_base64_encode((const uint8_t *)g_launch_spec, spec_len,
                               g_launch_spec_b64, sizeof(g_launch_spec_b64));
    if (b64_len == 0u)
        goto done;
    out->launch_spec_b64_bytes = (unsigned)b64_len;
    out->stream_build_step = RC_STREAM_STEP_B64;

    request_len = takion_session_negotiator_begin(&g_negotiator, version, handshake_key,
                                                  g_launch_spec_b64, b64_len,
                                                  rc_random_rng_callback, NULL,
                                                  g_session_request, sizeof(g_session_request));
    if (request_len == 0u)
        goto done;

    out->stream_build_step = RC_STREAM_STEP_REQUEST;
    out->session_request_bytes = (unsigned)request_len;
    out->curve_p521 = (g_negotiator.curve == RC_ECDH_CURVE_P521);

    if (!takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION, g_session_request, request_len))
        goto done;
    out->stream_build_step = RC_STREAM_STEP_SENT;

    if (!takion_channel_await_control(&g_stream_channel, TAKION_CONTROL_SESSION_REPLY,
                                      RC_TAKION_REPLY_MS, service_control_tick, session,
                                      &reply, &reply_len))
        goto done;

    out->stream_build_step = RC_STREAM_STEP_REPLY;
    out->session_reply_bytes = (unsigned)reply_len;
    /* Stack use, sampled immediately before the deepest call of the exchange. */
    rc_stack_probe(&out->stack_size, &out->stack_used, &out->stack_headroom);

    if (!takion_session_negotiator_accept_reply(&g_negotiator, reply, reply_len,
                                                rc_random_rng_callback, NULL)) {
        out->reply_reject_reason = g_negotiator.last_reject_reason;
        out->peer_key_length = (unsigned)g_negotiator.last_peer_key_length;
        out->peer_key_prefix = (unsigned)g_negotiator.last_peer_key_prefix;
        /* Taken from the negotiator's copy. The reply's own bytes are in channel storage that may have
         * moved on. */
        if (g_negotiator.last_peer_key_length > 0u
            && g_negotiator.last_peer_key_length <= sizeof(out->peer_key)) {
            memcpy(out->peer_key, g_negotiator.last_peer_key, g_negotiator.last_peer_key_length);
        }
        out->ecdh_step = g_negotiator.last_ecdh_step;
        out->ecdh_code = g_negotiator.last_ecdh_code;

        /*
         * The control: a known-good P-521 point through the identical validator, at the same call
         * depth, in the same run, to tell a fault at this call site from a fault in the console's key.
         * The point is a generic vector from ports/libripcord/tests/vectors/session-crypto.kat, tied
         * to no console and no account.
         */
        {
            static const unsigned char kControlPoint[133] = {
                0x04,0x01,0x0d,0x81,0xe0,0x7f,0xf3,0x60,0xff,0xb5,0x90,0x14,0xfc,0xed,0x66,0x84,
                0x93,0xaf,0x0f,0xbd,0x78,0xc2,0xb9,0xc1,0xb4,0xe4,0x7e,0xc6,0xc9,0x39,0x47,0xb1,
                0x09,0x34,0xaf,0xf3,0x12,0xc0,0xdf,0xb8,0x3c,0xbf,0xb1,0xf3,0xa5,0xa7,0x79,0xa7,
                0x68,0x09,0x89,0x44,0x4c,0x01,0x86,0x91,0xdf,0xfe,0x5b,0xd9,0x73,0xb9,0x22,0x68,
                0x1b,0x51,0x59,0x01,0xcd,0x23,0x66,0x79,0x46,0x86,0xd2,0x48,0x70,0x7b,0x65,0x6d,
                0xd8,0xc9,0x83,0xa3,0xc4,0xfc,0xff,0xf3,0xdd,0x83,0x72,0x93,0x4a,0x8a,0x95,0x3c,
                0xc1,0x87,0x59,0xb2,0x35,0x36,0x2b,0x2c,0x69,0x32,0x01,0x35,0xc3,0x91,0xf5,0x07,
                0xd3,0xde,0xba,0xf0,0x96,0xb7,0xe4,0x90,0x29,0xf9,0xc5,0xd7,0x3f,0xe9,0xbf,0x02,
                0x8f,0x26,0x80,0xfa,0xca
            };

            out->control_point_ok = rc_ecdh_check_peer_point(RC_ECDH_CURVE_P521, kControlPoint,
                                                             sizeof(kControlPoint));
            out->control_step = rc_ecdh_last_error_step();
            out->control_code = rc_ecdh_last_error_code();

            /* And the console's own point through the same entry point. */
            out->peer_point_ok = rc_ecdh_check_peer_point(RC_ECDH_CURVE_P521, out->peer_key,
                                                          (size_t)out->peer_key_length);

            out->precheck_ok = g_negotiator.last_precheck_ok;
            out->precheck_step = g_negotiator.last_precheck_step;
            out->precheck_code = g_negotiator.last_precheck_code;
            out->derive_fingerprint = g_negotiator.last_derive_fingerprint;
            out->copy_fingerprint = rc_ecdh_fingerprint(out->peer_key, (size_t)out->peer_key_length);
            out->derive_private_length = (unsigned)g_negotiator.last_derive_private_length;
            out->derive_curve = g_negotiator.last_derive_curve;
        }
        goto done;
    }

    out->stream_keys_derived = 1;

    /*
     * Sealing on, before anything else goes out. From here the console authenticates every control
     * packet it receives, SACKs included; the channel routes every outgoing control packet through this
     * one callback.
     *
     * The send key seals here. The receive key verifies what the console sends, armed just below.
     */
    takion_control_sealer_init(&g_sealer, g_negotiator.send_aes_key, g_negotiator.send_base_iv);
    /* Input becomes sendable only once the sealer is armed. */
    halyard_input_writer_init(&g_input);
    g_next_input_poll = 0u;
    g_last_input_state_ms = 0u;
    g_last_input_history_ms = 0u;
    g_stream_channel_ready = 1;
    takion_channel_enable_sealing(&g_stream_channel, takion_control_sealer_seal, &g_sealer);
    out->sealing_on = 1;

    /* The receive half, which verifies and drops. */
    takion_control_verifier_init(&g_verifier, g_negotiator.receive_aes_key,
                                 g_negotiator.receive_base_iv);
    /* Enforcing, not counting. */
    takion_channel_enable_verification(&g_stream_channel, takion_control_verifier_check, &g_verifier,
                                       1 /* drop what does not authenticate */);

    /* STREAM_INFO carries the resolution the console chose and the SPS/PPS, which are not in the video
     * stream. It arrives unprompted once sealing is live, and it wants an ack. */
    {
        const uint8_t *info_msg = NULL;
        size_t info_len = 0u;

        if (takion_channel_await_control(&g_stream_channel, TAKION_CONTROL_STREAM_INFO,
                                         RC_STREAM_INFO_WAIT_MS, service_control_tick, session,
                                         &info_msg, &info_len)) {
            takion_stream_info info;

            out->stream_info_bytes = (unsigned)info_len;
            memset(&info, 0, sizeof(info));
            if (takion_control_parse_stream_info(info_msg, info_len, &info) && info.has_resolution) {
                /* The demuxer is built here because it needs the video header from STREAM_INFO. */
                {
                    stream_demux_sink sink;

                    memset(&sink, 0, sizeof(sink));
                    sink.userdata = NULL;
                    sink.video_frame_ready = on_video_frame;
                    sink.audio_frame_ready = on_audio_frame;
                    sink.video_loss_detected = on_video_loss;

                    memset(&g_tally, 0, sizeof(g_tally));
                    memset(&g_live_stats, 0, sizeof(g_live_stats));
                    g_blit_us_total = 0u;
                    g_blit_worst_us = 0u;
                    g_blits = 0u;
                    g_pictures_dropped = 0u;
                    g_blit_worst_wait_ms = 0u;
                    g_rgb_scale_failed = 0u;
                    g_idr_requests = 0u;
                    g_last_idr_request_ms = 0u;
                    /* Armed at the start: there is no reference chain yet, and the console sends an
                     * IDR when asked, not on a timer. */
                    g_awaiting_keyframe = 1;
                    /* Starts at what the launch spec declared, which is what the console sizes the
                     * stream against. */
                    g_connquality_enabled = (rec->connection_quality != 0);
                    g_connquality_target = (unsigned)((rec->stream_bitrate_kbps > 0)
                                                      ? rec->stream_bitrate_kbps : 10000);
                    g_next_connquality = rc_time_ms() + RC_CONNQUALITY_INTERVAL_MS;
                    out->connquality_enabled = g_connquality_enabled;
                    g_frame_head = 0;
                    g_frame_count = 0;
                    g_frames_queued = 0u;
                    g_frames_overrun = 0u;
                    g_frames_skipped = 0u;
                    g_frames_oversized = 0u;
                    g_queue_worst = 0u;
                    g_last_drain_ms = 0u;
                    g_worst_read_gap_ms = 0u;
                    g_worst_drain_ms = 0u;
                    g_worst_decode_ms = 0u;
                    g_worst_other_ms = 0u;
                    g_ingest_ticks = 0u;
                    g_ingest_calls = 0u;
                    g_crypto_ticks = 0u;
                    g_crypto_calls = 0u;
                    /* Audio is optional: the stream continues without it. */
                    out->audio_ready = rc_audio_init();
                    /* Not fatal if it refuses. The report says which happened. */
                    (void)rc_pad_open();
                    /* The stream's size, which the decoder's open checks against its picture buffer. */
                    rc_decode_live_hint((int)info.width, (int)info.height);
                    /*
                     * Before the open, where the picture slots are fixed; set after it, this silently
                     * falls back to main memory. Only with RGB output: the YUV path has the SPEs read
                     * the picture, and reading RSX memory is far slower than writing it.
                     */
                    rc_decode_vdec_want_vram(rec->hardware_scale && rec->decoder_rgb);
                    g_live_open = rc_decode_live_open();
                    /* Recorded at open: rc_decode_live_close() resets it before the report runs. */
                    g_decode_backend = rc_decode_live_backend_name();
                    g_decode_backend_id = rc_decode_live_backend();
                    if (g_live_open) {
                        rc_decode_live_set_sink(on_picture, NULL);
                        /* Asking the decoder for RGB removes the SPE's colour pass. Opt-in, from the
                         * pairing record. */
                        g_decoder_rgb = rec->decoder_rgb;
                        /* Whoever scales owns the filter: with the RSX scaling, the SPE pass is a 1:1
                         * copy and must not interpolate. */
                        rc_spu_yuv_set_bilinear(rec->hardware_scale ? 0 : rec->bilinear_upscale);
                        out->bilinear_upscale = rec->bilinear_upscale;
                        /* On the RSX any non-zero `bilinear` means the same thing: its interpolator
                         * has two settings, not three. */
                        rc_video_set_rsx_scale(rec->hardware_scale, rec->bilinear_upscale != 0);
                        out->hardware_scale = rec->hardware_scale;

                        rc_overlay_set_system_font(rec->system_font);
                        /* The atlas and the panel are prepared at start-up (main.c), never on the
                         * decode thread. Only visibility is decided here. */
                        rc_overlay_show(rec->diagnostics);
                        out->diagnostics = rec->diagnostics;
                        out->overlay_system_font = rc_overlay_using_system_font();
                        snprintf(out->overlay_font_status, sizeof(out->overlay_font_status), "%s",
                                 rc_sysfont_status());
                        g_overlay_t0 = rc_time_ms();
                        g_overlay_asked_w = out->asked_width;
                        g_overlay_asked_h = out->asked_height;
                        g_overlay_asked_fps = out->asked_fps;
                        g_overlay_asked_kbps = out->declared_bitrate_kbps;
                        g_overlay_hw_scale = rec->hardware_scale;
                        if (g_decoder_rgb)
                            rc_decode_live_set_rgb_sink(on_picture_rgb, NULL);
                        /* Started only after the decoder is open and its sink is set: the thread calls
                         * straight into both. */
                        if (!decode_thread_start())
                            out->decode_thread_failed = 1;
                        /* Black in every buffer before the first picture lands. */
                        rc_video_clear_all(0x00000000u);
                    }
                    {
                        stream_demux_crypto timed;

                        timed.open_packet = timed_open_packet;
                        timed.ctx = &g_verifier.crypto;
                        stream_demux_init(&g_demux, timed, sink);
                    }
                    if (info.video_header_length > 0u)
                        stream_demux_set_video_header(&g_demux, info.video_header,
                                                      info.video_header_length);
                    out->demux_ready = 1;

                    /*
                     * HEVC is refused, not decoded. The launch spec asks for "avc" and both console
                     * families honour it, so this is a guard: cellVdec decodes H.264 only and can
                     * accept access units it cannot decode without reporting an error.
                     *
                     * The stream is not torn down: audio decodes independently.
                     */
                    out->stream_is_hevc = stream_demux_video_is_hevc(&g_demux);
                    g_stream_is_hevc = out->stream_is_hevc;
                }

                out->given_width = (int)info.width;
                out->given_height = (int)info.height;
                out->video_header_bytes = (unsigned)info.video_header_length;
                out->audio_header_bytes = (unsigned)info.audio_header_length;
                out->stream_info_parsed = 1;
            }

            /* Acked whether or not the payload parsed: the ack says "received". */
            {
                uint8_t ack[8];
                size_t ack_len = takion_control_build_bare(TAKION_CONTROL_STREAM_INFO_ACK,
                                                           ack, sizeof(ack));
                if (ack_len > 0u
                    && takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION, ack, ack_len))
                    out->stream_info_acked = 1;
            }
        }
    }

    /* The hold loop: the streaming loop. Keeps both channels serviced and tallies what turns up, until
     * something ends the session. */
    {
        uint64_t deadline;
        uint64_t next_loss_report;
        uint64_t hold_ms;
        uint64_t hold_started;
        uint64_t next_sysutil;

        /* Both thermal samples are taken outside the hold: a reading costs about 28 ms and stalls the
         * drain. The one before is the baseline and the one after is the peak. */
        rc_thermal_sample(&out->thermal);

        /*
         * No timer. The session runs until Disconnect in the in-session menu, Quit from the PS menu,
         * the console ceasing to send pictures, or a channel fault. All four leave by `break`, and the
         * teardown after the loop runs as usual.
         *
         * holdseconds in the pairing record is an opt-in cap for measurement runs, clamped to an hour
         * and logged when it applies.
         */
        hold_ms = (rec->hold_seconds > 0)
                      ? (uint64_t)(rec->hold_seconds > 3600 ? 3600 : rec->hold_seconds) * 1000ULL
                      : 0ULL;
        if (hold_ms > 0ULL)
            rc_log("conn:  holdseconds=%d - this session stops itself after %u seconds\n",
                   rec->hold_seconds, (unsigned)(hold_ms / 1000ULL));

        deadline = (hold_ms > 0ULL) ? (rc_time_ms() + hold_ms) : 0ULL;
        hold_started = rc_time_ms();
        /* When to next ask the system whether it wants us gone: ten times a second, not every pass. */
        next_sysutil = rc_time_ms();
        next_loss_report = rc_time_ms() + RC_LOSS_REPORT_INTERVAL_MS;
        g_last_picture_ms = rc_time_ms();

        say(RC_PHASE_CONNECTING, "Connecting", "Waiting for the console to send video", NULL);

        while (deadline == 0ULL || rc_time_ms() < deadline) {
            /* The console starts every stream HEARTBEAT exchange and the client answers it. */
            unsigned channel_id = 0u;
            const uint8_t *message = NULL;
            size_t message_length = 0u;
            int result;
            int drained;
            uint64_t other_started;

            /*
             * The XMB can ask this program to quit mid-stream. Quit from the PS menu raises
             * SYSUTIL_EXIT_GAME through the registered callback, which only sysUtilCheckCallback
             * delivers, and lv2 force-terminates a program that does not leave. Leaving by `break`
             * runs the teardown in its usual order.
             */
            if (rc_time_ms() >= next_sysutil) {
                next_sysutil = rc_time_ms() + 100u;
                sysUtilCheckCallback();
                if (rc_ps3_exit_requested()) {
                    rc_log("conn:  the XMB asked this program to quit - ending the stream\n"
                           "       cleanly rather than being force-terminated\n");
                    out->xmb_quit = 1;
                    break;
                }
            }

            /* Disconnect from the in-session menu. The input path only records the request; this
             * loop owns the teardown. */
            if (g_menu_quit) {
                rc_log("conn:  Disconnect was chosen in the in-session menu - ending the stream\n");
                out->menu_disconnect = 1;
                break;
            }

            send_periodic(session, out, &next_loss_report);

            /* A stream that stops does not close the socket: the association stays up and heartbeats
             * keep being answered. Counted from the last picture, not the last packet, because audio
             * and control keep arriving. */
            if (g_session.phase == RC_PHASE_STREAMING
                && rc_time_ms() - g_last_picture_ms > RC_STREAM_STALL_MS) {
                say(RC_PHASE_FAILED, "The stream stopped",
                    "The console stopped sending video",
                    "Check the console is awake and Remote Play is still running");
                out->stream_stalled = 1;
                break;
            }
            service_control_tick(session);

            /*
             * Peek before reading. One UDP socket carries both the control association and the A/V
             * stream, and takion_channel_poll consumes and discards every packet it does not
             * recognise. MSG_PEEK reads the base type without taking the datagram.
             *
             * The base type is the low nibble of the first byte. 0 is the control association; 2 and 3
             * are video and audio.
             *
             * A burst is drained without sleeping between packets. The drain is bounded so a flood
             * cannot starve the control channel, which this outer loop services.
             */
            drained = drain_av(session, out, &next_loss_report);
            /* A negative peek is treated as "nothing waiting", not as an error: socket errors here
             * surface through net_errno, a mapping nobody has verified. takion_channel_poll below
             * reports a genuine socket failure through its own return. */

            /* No decode here: it runs on its own thread. See decode_thread_entry. */

            other_started = rc_time_ms();
            result = takion_channel_poll(&g_stream_channel, &channel_id, &message, &message_length);
            if (result == 1) {
                uint32_t type = 0xffffffffu;

                out->held_messages++;
                if (takion_control_peek_type(message, message_length, &type)) {
                    out->held_last_type = (unsigned)type;
                    /* The console re-sends STREAM_INFO if it did not hear our ack, so ack again. */
                    if (type == TAKION_CONTROL_STREAM_INFO) {
                        uint8_t ack[8];
                        size_t ack_len = takion_control_build_bare(TAKION_CONTROL_STREAM_INFO_ACK,
                                                                   ack, sizeof(ack));
                        if (ack_len > 0u)
                            (void)takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION,
                                                      ack, ack_len);
                        out->held_stream_info_repeats++;
                    } else if (type == TAKION_CONTROL_HEARTBEAT) {
                        uint8_t beat[8];
                        size_t beat_len = takion_control_build_bare(TAKION_CONTROL_HEARTBEAT,
                                                                    beat, sizeof(beat));
                        if (beat_len > 0u
                            && takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION, beat, beat_len))
                            out->heartbeats_answered++;
                    }
                }
            } else if (result == -1) {
                out->held_channel_error = 1;
                break;
            }
            {
                unsigned spent = (unsigned)(rc_time_ms() - other_started);

                if (spent > g_worst_other_ms)
                    g_worst_other_ms = spent;
            }

            /* The hardware's block ring holds 42 ms and this loop comes round far faster. See
             * rc_audio_ps3.h. */
            rc_audio_service();

            /* Only when nothing arrived at all. Never sleep with data waiting. */
            if (drained == 0 && result == 0)
                rc_sleep_ms(2u);
        }

        /* What the hold ran for, measured. Every rate in the summary divides by this. */
        g_hold_ms = (unsigned)(rc_time_ms() - hold_started);
    }

    out->video_frames = g_tally.video_frames;
    out->keyframes = g_tally.keyframes;
    out->audio_frames = g_tally.audio_frames;
    out->video_frame_bytes = g_tally.video_bytes;
    out->audio_frame_bytes = g_tally.audio_bytes;
    out->corrupt_events = g_tally.corrupt_events;
    out->largest_frame = g_tally.largest_frame;
    {
        /* Whatever is left in the last, partial window. Added, not assigned: take_packet_stats resets
         * on read, and the loss reports have been draining it. */
        long got = 0, missed = 0;

        stream_demux_take_packet_stats(&g_demux, &got, &missed);
        out->units_received += got;
        out->units_lost += missed;
        g_overlay_units_lost = (unsigned long)out->units_lost;
    }

    if (g_live_open) {
        /* Before the decoder closes, because the thread is inside it. */
        {
            rc_audio_stats a;

            rc_audio_stats_get(&a);
            out->audio_frames_decoded = a.frames_decoded;
            out->audio_decode_errors = a.decode_errors;
            out->audio_blocks = a.blocks_written;
            out->audio_silence = a.silence_written;
            out->audio_overflows = a.ring_overflows;
            out->audio_worst_ring = a.worst_ring;
            out->audio_trims = a.trims;
            out->audio_trimmed = a.trimmed_samples;
            out->audio_last_error = a.last_error;
            out->audio_index_is_address = a.read_index_is_address;
        }
        rc_audio_shutdown();
        decode_thread_stop();
        rc_decode_live_close();
        g_live_open = 0;
    }
    out->decoded_pictures = g_live_stats.pictures_out;
    out->decoded_fed = g_live_stats.frames_in;
    out->decoded_errors = g_live_stats.errors;
    out->decoded_last_error = g_live_stats.last_error;
    out->decoded_width = g_live_stats.width;
    out->decoded_height = g_live_stats.height;
    out->decode_ticks = g_live_stats.decode_ticks;
    out->blits = g_blits;
    out->blit_avg_us = (g_blits > 0u) ? (g_blit_us_total / g_blits) : 0u;
    out->blit_worst_us = g_blit_worst_us;
    out->frames_queued = g_frames_queued;
    out->frames_overrun = g_frames_overrun;
    out->frames_skipped = g_frames_skipped;
    out->frames_oversized = g_frames_oversized;
    out->queue_worst = g_queue_worst;
    out->worst_read_gap_ms = g_worst_read_gap_ms;
    out->worst_drain_ms = g_worst_drain_ms;
    out->worst_decode_ms = g_worst_decode_ms;
    out->worst_other_ms = g_worst_other_ms;
    {
        uint64_t hz = rc_tick_hz();

        out->ingest_avg_us = (hz > 0u && g_ingest_calls > 0u)
            ? (unsigned)((g_ingest_ticks * 1000000u) / hz / g_ingest_calls)
            : 0u;
        out->crypto_avg_us = (hz > 0u && g_crypto_calls > 0u)
            ? (unsigned)((g_crypto_ticks * 1000000u) / hz / g_crypto_calls)
            : 0u;
    }
    rc_video_scale_info(&out->scaled_width, &out->scaled_height,
                        &out->display_width, &out->display_height);
    out->pictures_dropped = g_pictures_dropped;
    out->blit_worst_wait_ms = g_blit_worst_wait_ms;
    out->rgb_scale_failed = g_rgb_scale_failed;
    out->decoder_rgb = g_decoder_rgb;
    out->frames_too_many_units = g_demux.stat_frames_too_many_units;
    out->decode_backend = g_decode_backend;
    out->decode_backend_id = g_decode_backend_id;
    out->luma_min = (int)g_live_stats.luma_min;
    out->luma_max = (int)g_live_stats.luma_max;
    out->callback_luma_max = (int)rc_decode_vdec_callback_luma_max();
    out->callback_pictures = (int)rc_decode_vdec_callback_pictures();
    out->picture_addr = rc_decode_vdec_picture_addr();
    out->decode_level = rc_decode_vdec_level();
    out->decode_spus = rc_decode_vdec_num_spus();
    out->sps_profile = rc_decode_vdec_sps_profile();
    out->sps_level = rc_decode_vdec_sps_level();
    out->sps_max_ref = rc_decode_vdec_sps_max_ref();
    out->level_clamped = rc_decode_vdec_level_clamped();
    out->clamp_safe = rc_decode_vdec_clamp_safe();
    out->au_bad_start = rc_decode_vdec_au_bad_start();
    out->au_largest = rc_decode_vdec_au_largest();
    out->au_max_nals = rc_decode_vdec_au_max_nals();
    out->au_max_slices = rc_decode_vdec_au_max_slices();
    out->au_last_slices = rc_decode_vdec_au_last_slices();
    out->drop_ring_full = rc_decode_vdec_drop_ring_full();
    out->drop_submit = rc_decode_vdec_drop_submit();
    out->drop_submit_error = rc_decode_vdec_drop_submit_error();
    out->submit_waits = rc_decode_vdec_submit_waits();
    out->drop_collect = rc_decode_vdec_drop_collect();
    out->pictures_overwritten = rc_decode_vdec_pictures_overwritten();
    out->first_nal_types = rc_decode_vdec_first_nal_types();
    out->sps_full_range = rc_decode_vdec_sps_full_range();
    out->sps_matrix = rc_decode_vdec_sps_matrix();
    out->decode_mem_size = rc_decode_vdec_mem_size();
    out->first_au_len = rc_decode_vdec_first_au(out->first_au);
    out->decode_thread_priority = g_decode_priority;
    out->decode_receive_priority = g_decode_receive_priority;
    out->hold_ms = g_hold_ms;
    rc_video_rsx_scale_stats(&out->rsx_scale_available, &out->rsx_blits, &out->rsx_refused);
    {
        rc_video_info vi;

        if (rc_video_info_get(&vi)) {
            out->display_aspect = vi.aspect;
            out->display_scan_mode = vi.scan_mode;
            out->display_refresh = vi.refresh_rates;
        }
    }
    out->picture_in_vram = rc_decode_vdec_picture_in_vram();
    rc_pad_stats(&out->pad_connected, &out->pad_reads, &out->pad_fresh, &out->pad_changes);
    out->pad_analog_triggers = rc_pad_analog_triggers_seen();
    rc_thermal_sample(&out->thermal);   /* the closing sample - see the note where the hold opens */
    out->idr_requests = g_idr_requests;

    out->verify_checked = g_verifier.checked;
    out->verify_failed = g_verifier.failed;
    out->verify_dropped = g_stream_channel.verify_dropped;
    ok = 1;

done:
    /* The handshake key does not outlive this function. */
    memset(handshake_key, 0, sizeof(handshake_key));
    return ok;
}

/*
 * ---------------------------------------------------------------------------------------------------
 * The sign-in gate.
 *
 * A locked console asks for a passcode, and the system keyboard blocks while somebody types. The
 * console disconnects a client that stops answering heartbeats, so the control session is serviced
 * meanwhile: the keyboard is given signin_pump as its pump hook (rc_osk_set_pump_hook), and both paths
 * absorb events through the same function.
 * ---------------------------------------------------------------------------------------------------
 */

/* Retries exist because a person typing can mistype. */
#define RC_SIGNIN_ATTEMPTS 5

/* How long to wait on the console after a passcode goes out. Session-ready comes about 2.3 s after a
 * LAN submit and about five on the rendezvous route. */
#define RC_SIGNIN_WAIT_MS 8000u

static struct {
    halyard_control_session *session;
    rc_connect_result *out;
    int ready;        /* SESSION_ID seen - the console is willing to stream */
    int dead;         /* the session faulted or closed; nothing more will come */
    int verdict_new;  /* a verdict arrived and is UNREAD - out->login_verdict holds it; see signin_wait */
} g_signin;

static void signin_absorb(const halyard_control_event *ev)
{
    rc_connect_result *out = g_signin.out;

    if (ev->kind == HALYARD_CONTROL_EVENT_MESSAGE) {
        /*
         * Every frame's type and decrypted length, while the gate is open. Lengths that match the
         * console's table in docs/protocol/ps5-session-transport.md (0x8004 is 4 bytes, 0x50 is 0,
         * 0x36 and 0x910 are 4) mean the receive counter, key and schedule agree with the console's.
         * The passcode itself is never logged, only how many digits went out.
         */
        rc_log("conn:  ctrl frame type 0x%04x, %u plaintext byte(s) at counter %u\n",
               (unsigned)ev->type, (unsigned)ev->plaintext_length, (unsigned)ev->counter);
        out->frames_seen++;
        if (out->first_type == 0u)
            out->first_type = ev->type;
        out->last_type = ev->type;

        if (ev->type == HALYARD_CTRL_TYPE_HEARTBEAT_REQ)
            out->heartbeats++;

        /* The console's verdict on the passcode: plaintext[0] of LOGIN. It tells a wrong passcode
         * from a silent console. See HALYARD_CTRL_LOGIN_ACCEPTED. */
        if (ev->type == HALYARD_CTRL_TYPE_LOGIN && ev->plaintext_length > 0u) {
            if (ev->plaintext[0] == HALYARD_CTRL_LOGIN_ACCEPTED)
                out->login_verdict = 0;
            else if (ev->plaintext[0] == HALYARD_CTRL_LOGIN_REJECTED)
                out->login_verdict = 1;
            else
                out->login_verdict = 2;  /* a third value nobody has seen - say so, don't round it */
            g_signin.verdict_new = 1;
        }

        /* The gate itself: one control frame, type 0x0004, with no heartbeats and no SESSION_ID.
         * Recorded here; the caller answers it. */
        if (ev->type == HALYARD_CTRL_TYPE_LOGIN_PROMPT)
            out->login_prompt = 1;
    } else if (ev->kind == HALYARD_CONTROL_EVENT_SESSION_READY) {
        g_signin.ready = 1;
    }
}

/* One non-blocking step, absorbed. Returns 0 once the session is no longer usable. */
static int signin_service(void)
{
    halyard_control_event ev;

    if (g_signin.dead)
        return 0;

    memset(&ev, 0, sizeof(ev));
    if (!halyard_control_session_service(g_signin.session, &ev)) {
        g_signin.out->session_error = (int)ev.kind;
        g_signin.dead = 1;
        return 0;
    }
    signin_absorb(&ev);
    return 1;
}

/* Services until the console says something that ends the wait, or `until` passes. verdict_new ends
 * it, so the caller must clear it on reading, or the next wait returns immediately. */
static void signin_wait(uint64_t until)
{
    while (rc_time_ms() < until && !g_signin.ready && !g_signin.dead && !g_signin.verdict_new) {
        sysUtilCheckCallback();
        if (rc_ps3_exit_requested())
            return;
        if (!signin_service())
            return;
        rc_sleep_ms(10u);
    }
}

/* Called once a frame while the keyboard is up. Drains, since one event a frame can fall behind. */
static void signin_pump(void)
{
    int steps;

    for (steps = 0; steps < 32 && !g_signin.dead; steps++)
        (void)signin_service();
}

/* Drawn behind the keyboard, once a frame, so the dialog composites over the card that says why it is
 * being asked. See rc_osk_set_present_hook. */
static void signin_present(void)
{
    rc_status_screen_draw(&g_session);
}

static void signin_open(halyard_control_session *session, rc_connect_result *out)
{
    memset(&g_signin, 0, sizeof(g_signin));
    g_signin.session = session;
    g_signin.out = out;
}

static void signin_close(void)
{
    memset(&g_signin, 0, sizeof(g_signin));
}

/* Asks for the console's passcode. `retry` is true when the console has already rejected one. Returns
 * 0 if the person backed out or the keyboard could not be raised. Cancelling gets no error card. */
static int ask_login_pin(int retry, char *out, size_t out_size)
{
    rc_osk_status status;

    say(RC_PHASE_CONNECTING,
        retry ? "That passcode was not right" : "This console is locked",
        retry ? "Try the console's passcode again" : "Enter the console's passcode",
        "The same digits you use to sign in on the console itself");

    rc_osk_set_present_hook(signin_present);
    rc_osk_set_pump_hook(signin_pump);
    status = rc_osk_ask(RC_OSK_NUMBERS, "Console passcode", NULL, out, out_size);
    rc_osk_set_pump_hook(NULL);
    rc_osk_set_present_hook(NULL);

    if (status == RC_OSK_OK && out[0] != '\0')
        return 1;

    if (status == RC_OSK_CANCELLED)
        say(RC_PHASE_ENDED, "Sign-in cancelled", "The console needs its passcode to stream", NULL);
    else if (status == RC_OSK_OK)
        say(RC_PHASE_FAILED, "Nothing was entered", "The console needs its passcode to stream", NULL);
    else
        say(RC_PHASE_FAILED, "Could not ask for the passcode", rc_osk_status_text(status), NULL);
    return 0;
}

rc_connect_stage rc_connect(unsigned wake_timeout_ms, rc_connect_log_fn log,
                            const char *const *dirs, int dir_count, rc_connect_result *out)
{
    halyard_pairing_record rec;
    halyard_control_session session;
    int awake = 0;
    uint64_t started;

    memset(out, 0, sizeof(*out));
    memset(&rec, 0, sizeof(rec));
    out->login_verdict = -1;  /* "never arrived" is the honest default, and 0 already means accepted */
    out->login_counter = -1;  /* nothing has accepted anything yet */

    /* The in-session menu's state, cleared, because this function is entered once per session. A stale
     * g_menu_quit would end the next session the moment it started. */
    g_menu_open = 0;
    g_menu_page = 0;
    g_menu_row = 0;
    g_menu_drawn = -1;
    g_menu_prev_buttons = 0u;
    g_menu_quit = 0;
    g_menu_rest = 0;
    /* The two standing preferences, defaulted here and overwritten once the record loads. */
    g_rest_pref = 0;
    g_skip_until_keyframe = 0;
    g_ps_until = 0u;
    g_ps_sent = 0u;

    SAY("loading the pairing record");

    /* Try the same directories the log tries, in the same order. The caller passes the list; NULL
     * falls back to the compile-time constant. */
    {
        int loaded = 0;
        int i;

        if (dirs == NULL || dir_count <= 0) {
            loaded = halyard_pairing_file_load(RC_CONNECT_PAIRING_DIR, &rec);
        } else {
            for (i = 0; i < dir_count && !loaded; i++) {
                /* The loader appends "pairing.txt" to the directory part of what it is given. */
                loaded = halyard_pairing_file_load(dirs[i], &rec);
                if (loaded)
                    out->record_dir = dirs[i];
            }
        }

        if (!loaded) {
            out->stage = RC_CONNECT_NO_RECORD;
            return out->stage;
        }
    }
    out->had_record = 1;

    /* The two standing preferences, from the record as soon as it loads: the rest preference must be
     * right even for a session that never reaches a picture. */
    g_rest_pref = rec.rest_on_disconnect;
    g_skip_until_keyframe = (rec.skip_until_keyframe != 0);
    out->skip_until_keyframe = g_skip_until_keyframe;

    if (rec.registkey_length == 0u) {
        out->stage = RC_CONNECT_BAD_RECORD;
        return out->stage;
    }

    /* Compare inet_aton (the core's parser) with inet_pton (this port's) before the session open
     * depends on the answer. See rc_connect.h. */
    {
        struct in_addr by_pton, by_aton;

        memset(&by_pton, 0, sizeof(by_pton));
        memset(&by_aton, 0, sizeof(by_aton));

        out->pton_ok = (inet_pton(AF_INET, rec.host, &by_pton) == 1);
        out->aton_ok = (inet_aton(rec.host, &by_aton) != 0);
        out->aton_matches_pton =
            (out->pton_ok && out->aton_ok &&
             memcmp(&by_pton, &by_aton, sizeof(by_pton)) == 0);

        out->host_parsed = out->pton_ok;
    }

    /* Whether fcntl can make a socket non-blocking, tested with calls that cannot block: set
     * O_NONBLOCK, then read the flags back. See rc_connect.h. */
    {
        int probe = socket(PF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (probe >= 0) {
            int set_rc = fcntl(probe, F_SETFL, O_NONBLOCK);
            int flags = fcntl(probe, F_GETFL, 0);
            int on = 1;
            int nbio_rc = setsockopt(probe, SOL_SOCKET, SO_NBIO, &on, (socklen_t)sizeof(on));

            out->fcntl_set_rc = set_rc;
            out->fcntl_readback_nonblock = (flags != -1) && ((flags & O_NONBLOCK) != 0);
            out->so_nbio_ok = (nbio_rc == 0);
            (void)close(probe);
        }
    }

    SAY(out->aton_matches_pton
        ? "inet_aton agrees with inet_pton"
        : "inet_aton DISAGREES with inet_pton - the core parses addresses with inet_aton");

    /* SAY writes to the log callback, say() to the screen. Every stage from here names itself on
     * screen, in plain words. */
    say(RC_PHASE_DISCOVERING, "Connecting",
        rec.name[0] != '\0' ? rec.name : "Looking for the console", NULL);
    SAY("unicast SRCH to the recorded address");

    if (probe_once(rec.is_ps5, rec.host, profile_for(rec.is_ps5)->wake_search_source_port,
                   &awake, 1500u)) {
        out->unicast_replied = 1;
    } else {
        /* The recorded address said nothing. Broadcast before concluding the console is absent: an
         * answer from a different address means the record is stale. */
        char seen[HALYARD_DISCOVERY_ADDRESS_MAX];
        char seen_id[HALYARD_DISCOVERY_HOST_ID_MAX];

        if (broadcast_find(rec.is_ps5, seen, sizeof(seen), seen_id, sizeof(seen_id),
                           rec.console_id, 2500u)) {
            out->broadcast_found = 1;
            out->broadcast_matches = (strcmp(seen, rec.host) == 0);

            /* It moved, and the reply's id is the one in the record, so only the address is wrong
             * and the keys still stand. Point the record at where it answered and re-probe there. */
            if (!out->broadcast_matches && rec.console_id[0] != '\0' &&
                strcmp(seen_id, rec.console_id) == 0) {
                SAY("the recorded address is stale - the console answered from another one");
                out->readdressed =
                    halyard_pairing_file_readdress(out->record_dir != NULL
                                                       ? out->record_dir : RC_CONNECT_PAIRING_DIR,
                                                   rec.console_id, seen);
                snprintf(rec.host, sizeof(rec.host), "%s", seen);
                if (probe_once(rec.is_ps5, rec.host,
                               profile_for(rec.is_ps5)->wake_search_source_port, &awake, 1500u)) {
                    out->unicast_replied = 1;
                    goto answered;
                }
            }
        }
        out->stage = RC_CONNECT_NO_CONSOLE;
        return out->stage;
    }

answered:

    /* Only meaningful once something actually answered. */
    out->was_asleep = !awake;

    if (!awake) {
        started = rc_time_ms();

        /* No estimate on screen: a console can take over twelve seconds just to answer a SRCH after
         * waking. The count below says how long it has been. */
        say(RC_PHASE_WAKING, "Waking the console",
            rec.name[0] != '\0' ? rec.name : NULL, NULL);
        SAY("sending WAKEUP");

        if (send_wakeup(&rec, out))
            out->wakeups_sent++;

        out->stage = RC_CONNECT_WAKE_SENT;

        /* Poll SRCH until is_awake flips. Readiness is observed, never acknowledged. */
        while (rc_time_ms() - started < (uint64_t)wake_timeout_ms) {
            char waited[48];

            rc_sleep_ms(500u);
            /* A count, so the screen visibly changes through the longest wait in the flow. */
            snprintf(waited, sizeof(waited), "%u seconds so far",
                     (unsigned)((rc_time_ms() - started) / 1000u));
            say(RC_PHASE_WAKING, "Waking the console", waited, NULL);
            /* Long enough to be asked to quit inside. See the hold loop. */
            sysUtilCheckCallback();
            if (rc_ps3_exit_requested()) {
                out->stage = RC_CONNECT_WAKE_SENT;
                return out->stage;
            }
            out->polls++;
            if (probe_once(rec.is_ps5, rec.host,
                           profile_for(rec.is_ps5)->wake_search_source_port, &awake, 800u) && awake) {
                out->woke_after_ms = (unsigned)(rc_time_ms() - started);
                break;
            }
        }

        if (!awake)
            return out->stage;
    }

    out->stage = RC_CONNECT_AWAKE;

    /* Pre-flight before the session open. See tcp_port_accepts. */
    say(RC_PHASE_CONNECTING, "Connecting", "Reaching the console", NULL);
    SAY("pre-flighting the control port with a bounded TCP connect");

    if (!tcp_port_accepts(rec.host, HALYARD_CONTROL_ARM_PORT, 4000u)) {
        SAY("the control port did not accept - not entering the session open, which cannot time out");
        return out->stage;
    }
    out->tcp_preflight_ok = 1;

    /* Refuse to enter open() if the core would parse the address differently: it would connect to an
     * address the probe and the pre-flight never tested. */
    if (!out->aton_matches_pton) {
        SAY("refusing to open the session: inet_aton would hand the core a different address,");
        SAY("and its connect() is blocking with no timeout. This is the hang, not a symptom of it.");
        return out->stage;
    }

    /* The control plane: ARM, /sess/init, /sess/ctrl, then the persistent binary channel. All of it is
     * libripcord's. */
    say(RC_PHASE_CONNECTING, "Connecting", "Asking for a session", NULL);
    SAY("opening the control session (ARM, /sess/init, /sess/ctrl)");

    memset(&session, 0, sizeof(session));
    if (!halyard_control_session_open(&rec, &session))
        return out->stage;

    out->stage = RC_CONNECT_SESSION_OPEN;
    SAY("session open - waiting for SESSION_ID");

    {
        /*
         * The sign-in gate. A console whose user is locked will not stream until it is answered, and
         * it does not refuse: it silently drops every Takion INIT, which looks like a network fault.
         *
         * Twenty seconds, because a console still waking can take over twelve to answer. An unlocked
         * console sends no prompt and this window ends at SESSION_ID.
         */
        uint64_t deadline = rc_time_ms() + 20000u;

        signin_open(&session, out);

        while (rc_time_ms() < deadline && !g_signin.ready && !g_signin.dead
               && !out->login_prompt) {
            /* Twenty seconds is long enough to be asked to quit inside. */
            sysUtilCheckCallback();
            if (rc_ps3_exit_requested())
                break;
            if (!signin_service())
                break;
            if (!g_signin.ready && !out->login_prompt)
                rc_sleep_ms(10u);
        }

        /* The passcode. The stored one stands in for the first attempt when the record has one;
         * otherwise it is asked for on the television, and re-asked on each rejection up to five
         * times. */
        if (out->login_prompt && !g_signin.ready && !g_signin.dead) {
            char typed[HALYARD_SESS_LOGIN_PIN_MAX];
            const char *pin = NULL;
            int attempt = 0;

            SAY("the console says its user is locked and wants a passcode");

            /* The stored passcode stands in when the record carries one. */
            if (rec.login_pin[0] != '\0') {
                pin = rec.login_pin;
                SAY("using the passcode from the pairing record");
            } else if (ask_login_pin(0, typed, sizeof(typed))) {
                pin = typed;
            }

            for (attempt = 1; pin != NULL && attempt <= RC_SIGNIN_ATTEMPTS; attempt++) {
                /* The session can die while somebody is typing. Checked before the submit, whose only
                 * failure signal is a bool, so a dead connection is not reported as a bad passcode. */
                if (g_signin.dead) {
                    SAY("the control session ended while the passcode was being entered");
                    say(RC_PHASE_FAILED, "The console closed the connection",
                        "It ended while the passcode was being entered", "Try connecting again");
                    break;
                }

                /*
                 * The passcode goes at whatever the control session left next_counter at: 5 for a PS5,
                 * 4 for a PS4, whose /sess/ctrl carries four headers where PS5's carries five (see
                 * halyard_control_session.c). Both are capture facts, so a rejection means the digits
                 * were wrong.
                 */
                say(RC_PHASE_CONNECTING, "Signing in", "Sending the passcode", NULL);

                out->login_verdict = -1;
                g_signin.verdict_new = 0;
                if (!halyard_control_session_submit_login(&session, pin, strlen(pin))) {
                    SAY("the passcode could not be encoded - not sent");
                    say(RC_PHASE_FAILED, "That passcode could not be sent",
                        "It has to be digits only", "Try again with the digits alone");
                    break;
                }
                out->login_submitted = 1;
                out->login_counter = (int)(session.next_counter - 1u);
                rc_log("conn:  %u digit(s) submitted at counter %d\n",
                       (unsigned)strlen(pin), out->login_counter);

                /* Whichever the console says first. Session-ready is success. The verdict byte lets a
                 * wrong passcode be re-asked at once, and stops a right one being reported as wrong
                 * when the session does not immediately follow. */
                signin_wait(rc_time_ms() + RC_SIGNIN_WAIT_MS);
                if (g_signin.ready || g_signin.dead)
                    break;

                /* Read the verdict and clear the latch, or the next signin_wait returns instantly. */
                if (g_signin.verdict_new) {
                    int verdict = out->login_verdict;

                    g_signin.verdict_new = 0;

                    if (verdict == 1) {
                        SAY("the console rejected that passcode");
                        if (attempt < RC_SIGNIN_ATTEMPTS && ask_login_pin(1, typed, sizeof(typed)))
                            pin = typed;    /* ask again; attempt > 1 makes the screen say so */
                        else
                            pin = NULL;     /* out of tries, or the person backed out */
                        continue;
                    }
                    if (verdict == 0) {
                        /* Accepted. The session can follow about five seconds later on the rendezvous
                         * route, so wait for it. */
                        SAY("the console accepted the passcode - waiting for SESSION_ID");
                        say(RC_PHASE_CONNECTING, "Signed in", "Waiting for the console", NULL);
                        signin_wait(rc_time_ms() + RC_SIGNIN_WAIT_MS);
                        break;
                    }
                    SAY("the console answered with a verdict byte nobody has seen - not retrying");
                    break;
                }
                /* It said nothing at all. Ask again: the same passcode may not have landed. */
                SAY("the console did not answer the passcode - asking again");
            }

            /* Every other way out of the loop above has already said why on screen. Running out of
             * attempts is said here, and login_blocked records that the gate has spoken. */
            if (!g_signin.ready) {
                out->login_blocked = 1;
                if (attempt > RC_SIGNIN_ATTEMPTS)
                    say(RC_PHASE_FAILED, "The console would not accept the passcode",
                        "Every attempt was refused",
                        "Use the passcode you sign in with on the console itself");
            }
        }

        if (g_signin.ready)
            out->stage = RC_CONNECT_SESSION_READY;
        signin_close();
    }

    /*
     * Takion, only if the console said it is willing to stream: one that has not answered the sign-in
     * gate silently drops every Takion INIT.
     *
     * The control session stays open throughout and is serviced by service_control_tick.
     */
    if (out->stage == RC_CONNECT_SESSION_READY) {
        int senkusha_sock = -1;
        int stream_sock = -1;

        SAY("senkusha bring-up on its own UDP port");
        if (takion_bring_up(&g_senkusha_channel, rec.host, RC_SENKUSHA_PORT,
                            RC_SENKUSHA_ATTEMPTS, RC_SENKUSHA_ATTEMPT_MS, &session, &senkusha_sock)) {
            out->senkusha_up = 1;
            out->senkusha_local_tag = (unsigned)g_senkusha_channel.local_tag;
            out->senkusha_peer_tag = (unsigned)g_senkusha_channel.peer_tag;
            out->stage = RC_CONNECT_SENKUSHA_UP;

            say(RC_PHASE_CONNECTING, "Connecting", "Measuring the link", NULL);
            SAY("senkusha's gating legs (protocol version, keyless session)");
            (void)senkusha_legs(&session, out);

            say(RC_PHASE_CONNECTING, "Connecting", "Setting up the stream", NULL);
            SAY("Takion handshake for the stream channel");
            if (takion_bring_up(&g_stream_channel, rec.host, RC_STREAM_PORT,
                                RC_STREAM_ATTEMPTS, RC_STREAM_ATTEMPT_MS, &session, &stream_sock)) {
                out->takion_up = 1;
                out->takion_local_tag = (unsigned)g_stream_channel.local_tag;
                out->takion_peer_tag = (unsigned)g_stream_channel.peer_tag;
                out->stage = RC_CONNECT_TAKION_UP;
                g_stream_rcvbuf = rc_udp_rcvbuf_actual(stream_sock);
                out->stream_rcvbuf = g_stream_rcvbuf;
                out->stream_rcvbuf_asked = RC_UDP_RCVBUF;

                if (stream_session_exchange(&rec, &session, out)) {
                    out->stage = RC_CONNECT_STREAM_KEYS;
                    if (out->stream_info_acked)
                        out->stage = RC_CONNECT_STREAM_READY;
                }
            }
        }

        /*
         * Say goodbye before closing anything, so the console does not have to time the session out:
         * a Takion DISCONNECT on the stream channel while the connections are still up. Best-effort,
         * so nothing is checked and nothing waits.
         *
         * Rest first, if it was asked for. An empty frame on the binary control channel, sent before
         * the DISCONNECT, is what rests the console. Only ever on request.
         */
        if (g_menu_rest) {
            if (halyard_control_session_send(&session, HALYARD_CTRL_TYPE_REST_MODE, NULL, 0)) {
                out->rest_requested = 1;
                SAY("asked the console to go to rest");
            } else {
                SAY("the rest request could not be sent - the console will stay awake");
            }
        }

        if (out->takion_up) {
            uint8_t bye[16];
            size_t bye_len = takion_control_build_disconnect(NULL, bye, sizeof(bye));

            if (bye_len > 0u
                && takion_channel_send(&g_stream_channel, TAKION_CHANNEL_SESSION, bye, bye_len)) {
                out->disconnect_sent = 1;
                SAY("said goodbye to the console (Takion DISCONNECT)");
            } else {
                SAY("the goodbye could not be sent - closing anyway, which the console handles");
            }
        }

        /* Both sockets close here. */
        /* The negotiator holds four live stream keys, so they are wiped. */
        takion_session_negotiator_reset(&g_negotiator);
        takion_control_sealer_reset(&g_sealer);
        takion_control_verifier_reset(&g_verifier);

        if (stream_sock >= 0)
            (void)close(stream_sock);
        if (senkusha_sock >= 0)
            (void)close(senkusha_sock);
    }

    halyard_control_session_close(&session);
    return out->stage;
}
