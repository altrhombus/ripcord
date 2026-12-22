/*
 * ripcord-ps3 - wake a console and open the control session.
 *
 * Needs a pairing record (a registration key and a companion key), written by rc_pair_ps3.c or copied
 * over from `ProtocolLab -- register`. Wake is local and needs no internet. Nothing acknowledges the
 * WAKEUP, so readiness is observed by polling SRCH until is_awake flips (halyard_wake.h).
 *
 * Never log the record's contents: not the keys, the derived wake credential or the host address. The
 * report says whether a field was present and what happened, never its value.
 */
#ifndef RC_CONNECT_H
#define RC_CONNECT_H

#include <stdint.h>

#include "rc_thermal.h"
#include "rc_session_state.h"
#ifdef __cplusplus
extern "C" {
#endif

/* How far stream_session_exchange got. Each value means the named step returned a usable result. */
#define RC_STREAM_STEP_NOTHING      0
#define RC_STREAM_STEP_RANDOM       1  /* the 16-byte handshake key was drawn      */
#define RC_STREAM_STEP_SPEC         2  /* the launch spec JSON was built           */
#define RC_STREAM_STEP_B64          3  /* it encrypted and base64-encoded          */
#define RC_STREAM_STEP_REQUEST      4  /* SESSION_REQUEST was built (ECDH ran)     */
#define RC_STREAM_STEP_SENT         5  /* ...and went out on the stream channel    */
#define RC_STREAM_STEP_REPLY        6  /* a SESSION_REPLY came back                */

typedef enum {
    RC_CONNECT_NO_RECORD = 0,   /* no pairing record on the console - skip, not a failure */
    RC_CONNECT_BAD_RECORD,      /* the file was there and unusable                        */
    RC_CONNECT_NO_CONSOLE,      /* nothing answered SRCH at the recorded address          */
    RC_CONNECT_WAKE_SENT,       /* asleep, WAKEUP sent, never woke within the deadline    */
    RC_CONNECT_AWAKE,           /* the console is awake - as far as this probe goes       */
    RC_CONNECT_SESSION_OPEN,    /* the control session opened                             */
    RC_CONNECT_SESSION_READY,   /* SESSION_ID seen - the console is willing to stream      */
    RC_CONNECT_SENKUSHA_UP,     /* the senkusha Takion channel completed its handshake     */
    RC_CONNECT_TAKION_UP,       /* the stream's own Takion channel is established          */
    RC_CONNECT_STREAM_KEYS,     /* SESSION_REPLY verified and the stream keys are derived  */
    RC_CONNECT_STREAM_READY     /* sealing on, STREAM_INFO received and acked              */
} rc_connect_stage;

/* The most datagrams one drain of the A/V socket takes. Sized for a keyframe burst. */
#define RC_AV_DRAIN_BURST 256

typedef struct {
    rc_connect_stage stage;
    int  had_record;
    const char *record_dir;  /* which of the candidate directories it came from (a literal, not owned) */
    int  host_parsed;        /* the recorded address is a dotted quad we can send to               */
    int  unicast_replied;    /* the recorded address answered SRCH                                 */
    int  broadcast_found;    /* some console answered a broadcast, when the recorded one did not    */
    int  broadcast_matches;  /* ...and it is the address in the record. 0 here means a stale record */
    /* The stale record was fixed: the console that answered carried the record's id, so the record now
     * holds its new address. */
    int  readdressed;
    int  credential_ok;      /* the wake credential derived from the registration key      */
    int  wake_source_bound;  /* the WAKEUP went out from the source port the spec names    */
    int  wakeups_sent;
    int  polls;              /* SRCH polls while waiting for is_awake to flip              */
    int  was_asleep;         /* it answered 620 Server Standby before any wake was sent    */
    unsigned woke_after_ms;  /* how long the flip took                                     */
    int  session_error;      /* whatever the control session reported, if it failed        */
    int  tcp_preflight_ok;   /* the control port accepted a bounded TCP connect            */

    /*
     * Whether inet_aton (which libripcord uses) and inet_pton (which this file uses) parse the recorded
     * address to the same value. rc_connect refuses to open the session when they disagree. Neither
     * address is logged.
     */
    int  aton_ok;            /* inet_aton reported success                                  */
    int  pton_ok;            /* inet_pton reported success                                  */
    int  aton_matches_pton;  /* ...and they produced the same address                       */

    /*
     * Whether fcntl can make a socket non-blocking. If the readback lacks O_NONBLOCK, libripcord's poll
     * loops run against a blocking socket and their deadlines cannot fire.
     */
    int  fcntl_set_rc;             /* what F_SETFL returned                                   */
    int  fcntl_readback_nonblock;  /* F_GETFL shows O_NONBLOCK afterwards                     */
    int  so_nbio_ok;               /* setsockopt(SO_NBIO) was accepted                        */

    /* What the console sent while we waited for SESSION_ID. A console just woken from standby may ask
     * for a sign-in PIN instead. */
    int  frames_seen;        /* control frames received while waiting                       */
    unsigned first_type;     /* the first frame's type, 0 if none                           */
    unsigned last_type;      /* and the last                                                */
    int  login_prompt;       /* the console asked for a sign-in PIN                          */
    int  login_submitted;    /* ...and a passcode from the pairing record went back to it   */

    /* The console's verdict on that passcode, from LOGIN (0x0005). */
    int  login_verdict;      /* -1 none arrived, 0 accepted, 1 rejected, 2 something else    */

    /*
     * The two Takion channels. Senkusha (9297) comes up first because the console gates the stream
     * channel's (9296) SESSION exchange on it. A peer tag is the console's choice, so it
     * shows the handshake completed.
     */
    int  senkusha_up;
    int  takion_up;
    unsigned senkusha_local_tag;
    unsigned senkusha_peer_tag;
    unsigned takion_local_tag;
    unsigned takion_peer_tag;

    /* The senkusha legs the console gates the stream's SESSION exchange on. */
    int  senkusha_version_ack;   /* PROTOCOL_VERSION_ACK came back                             */
    int  senkusha_complete;      /* ...and the keyless SESSION exchange completed too          */

    /* The measurement legs. They decide what the launch spec declares, which the console's rate
     * controller plans against. */
    unsigned echo_samples;       /* echoes received of SENKUSHA_PING_COUNT pings                */
    int  measured_rtt_ms;        /* what the launch spec will declare; 0 if nothing was measured */
    int  rtt_from_echo;          /* 1 = the echo probe; 0 = the handshake fallback               */
    int  handshake_rtt_ms;       /* the PROTOCOL_VERSION round trip                              */
    int  mtu_downstream;
    int  mtu_upstream;
    int  measured_mtu;           /* 0 unless both directions confirmed                          */

    /*
     * The stream SESSION exchange. `stream_keys_derived` means the console's SESSION_REPLY arrived, its
     * ECDH point verified under the handshake key, and all four per-direction key/IV values exist.
     */
    int  stream_build_step;      /* RC_STREAM_STEP_*: the last step that succeeded            */
    unsigned launch_spec_bytes;  /* plaintext JSON length, before encryption and base64       */
    unsigned launch_spec_b64_bytes;

    unsigned session_request_bytes;
    unsigned session_reply_bytes;
    int  curve_p521;
    int  stream_version_acked;  /* the stream channel answered PROTOCOL_VERSION_ACK        */
    unsigned stream_version;    /* the version used: the console's choice if it named one,
                                 * otherwise the highest we offered. It picks the ECDH curve. */
    int  reply_reject_reason;  /* TAKION_SESSION_REJECT_* - why accept_reply said no */
    unsigned peer_key_length;  /* the console's ECDH point as it arrived: 65 = P-256, */
    unsigned peer_key_prefix;  /* 133 = P-521; prefix 0x04 = uncompressed             */
    /*
     * The console's ECDH point: an ephemeral public key for one session, not a secret. It is logged for
     * diagnosis, and that log is captures-folder material that must not be committed.
     */
    unsigned char peer_key[133];

    int  ecdh_step;            /* RC_ECDH_STEP_* when the derivation itself failed    */
    int  ecdh_code;            /* ...and the backend's own return value               */

    /* The control experiment (rc_connect.c): a known-good P-521 point and the console's own, put
     * through one validator in one run. */
    int  control_point_ok;
    int  control_step;
    int  control_code;
    int  peer_point_ok;
    /* Stack at the deepest point of the session exchange. See rc_stack_ps3.h. */
    unsigned long stack_size;
    unsigned long stack_used;
    unsigned long stack_headroom;

    int  precheck_ok;          /* the same check run inside accept_reply, just before derive */
    int  precheck_step;
    int  precheck_code;
    unsigned long derive_fingerprint;  /* of the bytes derive_shared actually read   */
    unsigned long copy_fingerprint;    /* of the copy that passes the isolated check */
    unsigned derive_private_length;
    unsigned derive_curve;
    int  stream_keys_derived;

    /*
     * `sealing_on` means every outgoing control packet is GMAC-authenticated, SACKs included.
     * STREAM_INFO carries the resolution the console chose, which need not be the one asked for, and the
     * SPS/PPS, which are not in the video stream.
     */
    int  sealing_on;

    /* Incoming authentication, enforced: a packet that does not authenticate is dropped. Every check
     * failing means the receive key schedule is wrong; a few among many does not. */
    unsigned long verify_checked;
    unsigned long verify_failed;
    unsigned long verify_dropped;

    /* What arrived while the session was held open; see hold_ms. */
    unsigned held_messages;
    unsigned held_last_type;
    unsigned held_stream_info_repeats;
    unsigned heartbeats_answered; /* the console's, on the stream channel                     */
    unsigned loss_reports_sent;   /* input packets - what the rate controller adapts to       */

    /* A/V, which shares the stream channel's UDP socket with the control association. */
    unsigned av_packets;
    unsigned av_video;
    unsigned av_audio;
    unsigned av_other;
    unsigned av_ingested;       /* handed to the demuxer, which does the authentication now */
    int  stream_rcvbuf;         /* what the platform says the receive buffer is */
    int  stream_rcvbuf_asked;   /* ...against what was requested                 */
    unsigned av_worst_burst;    /* most datagrams taken in one drain - headroom against the bound */
    unsigned long av_bytes;

    /* Out of the demuxer: whole frames, reassembled from units and FEC-recovered where needed. No
     * decoder can start on a stream with no keyframe. */
    int  demux_ready;
    int  decode_thread_failed;   /* decoder open, but its thread would not start */
    const char *decode_backend;  /* which decoder answered - never inferred from the frame rate */
    int  decode_backend_id;      /* rc_decode_backend, captured at open not after close */
    int  luma_min, luma_max;     /* what the delivered pictures actually contained */
    int  callback_luma_max;      /* and what the decoder's own thread saw right after writing */
    int  callback_pictures;
    unsigned picture_addr;       /* where pictures were written - alignment is visible in it */
    int      decode_level;       /* the H.264 level the decoder was opened at */
    int      decode_spus;        /* and how many SPEs it was given */
    unsigned decode_mem_size;    /* and what that reserved */
    int      sps_profile;        /* what the stream says about itself */
    int      sps_level;          /* as declared, before any clamp */
    int      sps_max_ref;        /* level 4.2 allows 4 reference frames at 1080p */
    unsigned level_clamped;      /* SPS units whose declared level was lowered to 4.2 */
    int      clamp_safe;         /* whether the stream's reference frames fit 4.2's DPB at all */
    unsigned au_bad_start;       /* access units submitted without an Annex-B start code */
    unsigned au_largest;         /* the largest one submitted */
    unsigned au_max_nals;
    unsigned au_max_slices;      /* how many slices a picture is split into, at its worst */
    unsigned au_last_slices;     /* and most recently */
    unsigned drop_ring_full;     /* frames the decoder never saw, by reason */
    unsigned drop_submit;
    int      drop_submit_error;
    unsigned submit_waits;
    unsigned drop_collect;
    unsigned pictures_overwritten;
    unsigned blit_worst_wait_ms;  /* longest wait for the display to free a buffer */
    unsigned rgb_scale_failed;    /* packed-RGB pictures the SPEs could not scale */
    int      decoder_rgb;         /* the decoder was asked for RGB rather than planes */
    int      bilinear_upscale;    /* the viewer asked for a smoothed upscale */

    /* CONNECTION_QUALITY reports. Off unless the pairing record asks; see halyard_pairing_file.h. */
    int      connquality_enabled;
    unsigned connquality_sent;
    int      connquality_target;  /* the last bitrate asked for, in kbps */

    /* Non-zero when the pairing record asked for more than this decoder's reference buffer can hold. */
    int      resolution_capped_from_width;
    int      resolution_capped_from_height;
    unsigned first_nal_types;

    /* Audio. See rc_audio_ps3.h. */
    int      audio_ready;
    unsigned audio_frames_decoded;
    unsigned audio_decode_errors;
    unsigned audio_blocks;
    unsigned audio_silence;
    unsigned audio_overflows;
    unsigned audio_worst_ring;
    unsigned audio_trims;
    unsigned audio_trimmed;
    int      audio_last_error;
    int      audio_index_is_address;
    unsigned first_au_len;
    uint8_t  first_au[8];        /* what was submitted: Annex-B starts 00 00 00 01 or 00 00 01 */
    int  decode_thread_priority; /* what it actually got, receive thread's + 1 */
    int  decode_receive_priority;
    unsigned video_frames;
    unsigned keyframes;
    unsigned audio_frames;
    unsigned long video_frame_bytes;
    unsigned long audio_frame_bytes;
    unsigned corrupt_events;
    unsigned largest_frame;
    long units_received;
    long units_lost;

    /* The decoder, fed live from the sink. `decoded_pictures` below `decoded_fed` is normal at the
     * start of a stream: the decoder needs its first keyframe. */
    int  decoded_fed;
    int  decoded_pictures;
    int  decoded_errors;
    int  decoded_last_error;
    int  decoded_width;
    int  decoded_height;
    uint64_t decode_ticks;

    /* Pictures actually put on the screen, and what the conversion cost. */
    unsigned blits;
    unsigned blit_avg_us;
    unsigned blit_worst_us;
    int  scaled_width;
    int  scaled_height;
    int  display_width;
    int  display_height;
    unsigned frames_queued;     /* handed from the receive loop to the decoder            */
    unsigned frames_overrun;    /* dropped because the queue was full                     */
    unsigned frames_skipped;     /* arrived, and deliberately not shown - see skip_until_keyframe */
    unsigned frames_oversized;  /* too large for a queue slot, dropped                     */
    long     frames_too_many_units; /* refused by the demuxer for wanting too many unit slots  */
    int      declared_bitrate_kbps; /* bwKbpsSent - what the console sizes the stream against  */
    unsigned worst_drain_ms;    /* longest single drain                                    */
    unsigned worst_decode_ms;   /* longest run of decodes in one pass                      */
    unsigned worst_other_ms;    /* longest everything-else: poll, blit, the loop's own work */
    unsigned crypto_avg_us;     /* of which: the GMAC verify plus the CTR decrypt           */
    unsigned ingest_avg_us;     /* average cost of one stream_demux_ingest                  */
    unsigned worst_read_gap_ms; /* longest interval between two reads of the A/V socket     */
    unsigned queue_worst;       /* deepest the queue got, against its 8 slots             */
    unsigned pictures_dropped;  /* decoded, but the display was still busy - see on_picture */
    unsigned hold_ms;           /* how long the session was held, so a rate can be computed */
    unsigned idr_requests;      /* keyframes asked for after loss - see on_video_loss */
    int      held_channel_error;
    unsigned stream_info_bytes;
    int  stream_info_parsed;
    int  stream_info_acked;
    int  given_width;
    int  given_height;
    unsigned video_header_bytes;
    unsigned audio_header_bytes;
    int  asked_width;
    int  asked_height;
    int  asked_fps;
    int  heartbeats;         /* HEARTBEAT_REQ answered - proof the channel is live           */

    /* Cell and RSX temperature, sampled once before the hold and once after it. See rc_thermal.h. */
    rc_thermal_record thermal;

    int      hardware_scale;     /* what was asked for */
    int      rsx_scale_available;/* whether the staging buffer existed to do it with */
    unsigned rsx_blits;
    unsigned rsx_refused;        /* asked for, could not run, fell back to the SPE scaler */
    unsigned input_state_packets;   /* analog snapshots sent          */
    unsigned input_history_packets; /* button transitions sent        */
    int      pad_connected;
    unsigned pad_reads;
    unsigned pad_fresh;          /* of those, polls that carried new pad data */
    int      pad_analog_triggers;/* a shoulder reported a level that was neither off nor full on */
    unsigned pad_changes;        /* times a pad connected or went away */

    int      diagnostics;        /* the overlay was asked for at start */
    unsigned overlay_toggles;    /* times the chord opened the in-session menu */
    /* Times the PS button was synthesised from that menu. The system consumes the real press, so this
     * is the only way one reaches the console. */
    unsigned ps_presses_sent;
    /* Disconnect was chosen in that menu: the person ended the session. */
    int      menu_disconnect;
    /* A Takion DISCONNECT went to the console before the sockets closed. */
    int      disconnect_sent;
    /* Quit was chosen from the PS menu while the stream was up. */
    int      xmb_quit;
    /* The console was asked to rest on the way out, chosen from the disconnect question. */
    int      rest_requested;
    /* The skip-until-keyframe setting as it applied to this run. frames_skipped is what it cost. */
    int      skip_until_keyframe;
    /* What the console's own SPS says about colour. -1 means it did not say. See rc_decode_vdec.h. */
    int      sps_full_range;
    int      sps_matrix;
    /* The sign-in gate ended the attempt (cancelled at the keyboard, or every passcode refused) and
     * has already said so on the television. rc_connect_report_outcome then adds nothing. */
    int      login_blocked;
    /* The cipher counter the passcode was submitted at, or -1 if none was. 5 for a PS5, 4 for a PS4. */
    int      login_counter;
    int      overlay_system_font;/* the console's own face opened, rather than the drawn fallback */
    char     overlay_font_status[96];
    int      stream_stalled;     /* the console stopped sending video while the session was up */
    int      stream_is_hevc;     /* the console sent HEVC; cellVdec decodes H.264 only */
    int      display_aspect;
    int      display_scan_mode;
    int      display_refresh;
    int      picture_in_vram;    /* the decoder wrote where the RSX could read it - no copy at all */
} rc_connect_result;

/*
 * Progress, reported as it happens. Called before each step that can block, so the last line logged
 * names a call that did not return.
 */
typedef void (*rc_connect_log_fn)(const char *stage_text);

/*
 * Runs as far as it can and stops. `wake_timeout_ms` bounds the poll for is_awake. `log` may be NULL.
 * Returns the stage reached; `out` is filled either way.
 *
 * `dirs` is an ordered list of directories to look for "pairing.txt" in; pass the same list the log
 * probes. NULL uses the compile-time RC_CONNECT_PAIRING_DIR instead.
 */
rc_connect_stage rc_connect(unsigned wake_timeout_ms, rc_connect_log_fn log,
                            const char *const *dirs, int dir_count, rc_connect_result *out);

/* For the caller's report. Never includes anything from the pairing record. */
const char *rc_connect_stage_name(rc_connect_stage stage);

/* What the session is doing and, when it stops, why - for a front end to put on the screen. */
const rc_session_state *rc_connect_session_state(void);

/*
 * Puts a readable account of how the session ended on the television. Takes the whole result because
 * several endings share a stage. Anything already reported more specifically (a stream that stalled, a
 * blocked sign-in) is left alone.
 */
void rc_connect_report_outcome(rc_connect_stage stage, const rc_connect_result *result);

#ifdef __cplusplus
}
#endif

#endif /* RC_CONNECT_H */
