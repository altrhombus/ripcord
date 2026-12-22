/*
 * libripcord - the pairing-record file: the paired consoles and the stream settings.
 *
 * "pairing.txt" beside the running program (rc_program_dir of argv0), as key=value text. Shared settings
 * come first; each console is a `[console]` line followed by its own keys. Console keys before any
 * `[console]` line open an implicit first console. Values are stored without range checks: the port
 * that reads a field validates it.
 *
 * Per console:
 *
 *   host=192.168.1.42          required - the console's LAN address
 *   registkey=1a2b3c4d5e6f0011 required - hex, at most 8 bytes
 *   companion=...32 hex chars  required - hex, exactly 16 bytes
 *   platform=ps5               "ps5" or "ps4"
 *   deviceid=...hex            up to 16 bytes; all-zero if absent
 *   name=...                   display name from discovery
 *   consoleid=...              the console's own id, used to re-address it
 *   pin=...                    the sign-in passcode
 *
 * Shared, with defaults:
 *
 *   selected=0                 index of the console a session uses
 *   osmajor=10, osminor=0, streamingtype=0
 *   bitrate=10000              the /sess/ctrl RP-StartBitrate header
 *   streambitrate=10000        the launch spec's bwKbpsSent, in kbps
 *   streamwidth=960            resolution asked of the console; ladder values only:
 *   streamheight=540           640x360, 960x540, 1280x720, 1920x1080
 *   fps=30                     30 or 60
 *   skipuntilkeyframe=0        1 drops every frame after a loss until the next IDR
 *   holdseconds=0              how long to hold the stream; 0 keeps the port default
 *   hardwarescale=0            1 scales on the GPU where the port can
 *   bilinear=0                 0 nearest, 1 along the row, 2 both directions
 *   decoderrgb=1               1 asks the decoder for packed RGB where it can
 *   connquality=0              1 sends CONNECTION_QUALITY reports
 *   restondisconnect=0         0 ask, 1 rest the console, 2 leave it awake
 *   diagnostics=0              1 draws the diagnostics overlay
 *   systemfont=0               1 tries the platform's font for the overlay
 *   accountid=...              the PSN account id, kept from pairing
 *   proberesolutions=0         1 reports which resolutions the console accepts, instead of streaming
 *
 * Read by the 3DS port only (ports/ripcord-3ds/SETUP.md):
 *
 *   videoformat=bgr565         "bgr565" or "rgb565"; change it if reds and blues look swapped
 *   widescreen=1               1 = 800x240 top screen, 0 = 400x240
 *   smoothing=1                1 averages the two source rows the vertical squeeze straddles
 *   scalethread=0              leave at 0: [X] scaling on a second core is unconfirmed on hardware
 *   dumpvideo=0                1 writes the H.264 stream to video.264 (2 MB cap); diagnostic only
 *
 * [X] Whether `streambitrate` moves the console's encoder is unconfirmed.
 *
 * An over-long registkey or companion is reported as an incomplete console, because rc_hex_decode
 * does not distinguish over-long from malformed.
 */
#ifndef HALYARD_PAIRING_FILE_H
#define HALYARD_PAIRING_FILE_H

#include <stddef.h>
#include <stdint.h>

#include "halyard_sess_fields.h"

#define HALYARD_PAIRING_HOST_MAX 64
#define HALYARD_PAIRING_NAME_MAX 32
#define HALYARD_PAIRING_CONSOLE_ID_MAX 32
#define HALYARD_PAIRING_REGISTKEY_MAX 8
#define HALYARD_PAIRING_COMPANION_LENGTH 16
#define HALYARD_PAIRING_DEVICE_ID_MAX 16

typedef struct {
    char host[HALYARD_PAIRING_HOST_MAX];

    /* Display name from discovery. Never sent, and not identity. */
    char name[HALYARD_PAIRING_NAME_MAX];

    /* The console's own id from discovery; stable when `host` changes. Empty if never learned. */
    char console_id[HALYARD_PAIRING_CONSOLE_ID_MAX];
    int is_ps5;
    uint8_t registkey[HALYARD_PAIRING_REGISTKEY_MAX];
    size_t registkey_length;
    uint8_t companion[HALYARD_PAIRING_COMPANION_LENGTH];
    uint8_t device_id[HALYARD_PAIRING_DEVICE_ID_MAX];
    size_t device_id_length;
    int os_major;
    int os_minor;
    int start_bitrate;
    int stream_bitrate_kbps;
    int probe_resolutions;   /* 1 = sweep resolutions and exit, instead of streaming */
    int fps;                 /* 30 or 60 */
    /* How long to hold the stream open, in seconds. 0 keeps the port's default. */
    int hold_seconds;

    /* When the user ends a session: 0 ask, 1 rest the console, 2 leave it awake. */
    int rest_on_disconnect;

    /* 1 = use the platform's GPU scaler where there is one; the port falls back to its CPU scaler. */
    int hardware_scale;

    /* 1 = draw the diagnostics overlay over the stream. */
    int diagnostics;

    /* 1 = try the platform's font for the overlay instead of the port's drawn one. */
    int system_font;

    /* The PSN account id. Read by registration only; kept so a re-pairing need not ask for it. */
    char account_id[64];
    int video_rgb565;        /* 1 = ask MVD for RGB565 instead of BGR565 */
    int skip_until_keyframe; /* 1 = drop every frame after a loss until the next IDR */
    int widescreen;          /* 1 = 800x240 top screen (default); 0 = 400x240 */
    int smoothing;           /* 1 = vertical pair-average in the scale (default on) */
    int scale_thread;        /* 1 = scale on a spare core; races the decoder on the 3DS, leave at 0 */
    int dump_video;          /* 1 = write the Annex-B stream to video.264 for host-side decoding */
    /*
     * 1 = send CONNECTION_QUALITY (type 16) reports. Off by default: the units of targetBitrate are
     * unconfirmed [X] (takion_control_build_connection_quality).
     */
    int connection_quality;

    /* 1 = ask the decoder for packed RGB instead of YUV planes, where it can. */
    int decoder_rgb;

    /* Upscale filter: 0 nearest, 1 along the row, 2 both directions. */
    int bilinear_upscale;

    int stream_width;        /* resolution asked of the console - must be on the standard ladder */
    int stream_height;
    int streaming_type;

    /*
     * The sign-in passcode, submitted when the console answers the control session with LOGIN_PROMPT.
     * Empty means none supplied: the probe then reports the prompt instead of answering it.
     */
    char login_pin[HALYARD_SESS_LOGIN_PIN_MAX];
} halyard_pairing_record;

/*
 * The consoles in the file. Each entry is a complete record: the per-console fields are its own, and
 * the shared settings are identical in every entry (the loader copies them in, the writer takes them
 * from the selected one).
 */
#define HALYARD_PAIRING_MAX_CONSOLES 8

typedef struct {
    halyard_pairing_record console[HALYARD_PAIRING_MAX_CONSOLES];
    int count;

    /* The console a session uses, or -1 when nothing is paired. */
    int selected;
} halyard_pairing_set;

/*
 * Loads every console from "pairing.txt" beside `argv0`. Returns the number of usable entries, 0 for a
 * missing or unusable file. `out` is filled with defaults either way.
 */
int halyard_pairing_file_load_set(const char *argv0, halyard_pairing_set *out);

/* Writes the whole set back. Returns 1 on success. */
int halyard_pairing_file_save_set(const char *argv0, const halyard_pairing_set *set);

/* The index of the console at `host`, or -1. */
int halyard_pairing_set_find(const halyard_pairing_set *set, const char *host);

/* The index of the console with this id, or -1. */
int halyard_pairing_set_find_id(const halyard_pairing_set *set, const char *console_id);

/*
 * Points the stored console with this id at `new_host` and writes the file. Returns 1 if a record
 * changed.
 */
int halyard_pairing_file_readdress(const char *argv0, const char *console_id, const char *new_host);

/*
 * Adds `rec`, or replaces the entry with the same host, and selects it. Returns its index, or -1 when
 * the set is full. The record's shared settings become the set's.
 */
int halyard_pairing_set_upsert(halyard_pairing_set *set, const halyard_pairing_record *rec);

/* Removes one console. Returns 1 if it was there. The selection moves to a neighbour, or to -1. */
int halyard_pairing_set_remove(halyard_pairing_set *set, int index);

/* Copies the shared settings from `from` into every console in the set. */
void halyard_pairing_set_apply_settings(halyard_pairing_set *set, const halyard_pairing_record *from);

/* Selects by index. Out of range selects nothing. */
void halyard_pairing_set_select(halyard_pairing_set *set, int index);

/* The selected record, or NULL. */
const halyard_pairing_record *halyard_pairing_set_selected(const halyard_pairing_set *set);

/*
 * Loads the selected console's record. Returns 1 if host, registkey and companion were all present and
 * well-formed; 0 otherwise, having logged why. Optional fields are defaulted either way.
 */
int halyard_pairing_file_load(const char *argv0, halyard_pairing_record *out_record);

/*
 * Adds or replaces this record's console in "pairing.txt" (matched by host), selects it, and writes
 * the file. Returns 1 on success. Other consoles are kept.
 *
 * Load before saving: a record that was never loaded writes default settings over the stored ones.
 *
 * This is the only function in the core that writes registkey and companion. They are personal to one
 * console and account: never log, print or send them.
 */
int halyard_pairing_file_save(const char *argv0, const halyard_pairing_record *record);

#endif /* HALYARD_PAIRING_FILE_H */
