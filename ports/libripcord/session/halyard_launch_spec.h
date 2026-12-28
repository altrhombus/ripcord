/*
 * libripcord - the launch spec (spec sec4.3), the JSON that configures the stream.
 *
 * A single-line UTF-8 JSON document with its keys in a fixed order. Most of its contents are constants
 * the console accepts verbatim: `"ps3AccessToken"`, `"bravia_tv"`, `"psnId"` and the like are not
 * placeholders left unfilled.
 *
 * It carries handshakeKey: the 16 random bytes that authenticate the ECDH exchange travel as the base64
 * `"handshakeKey"` member, encrypted under the control plane's key. A console that cannot decrypt this
 * document never answers SESSION_REQUEST (takion_session_negotiator.h).
 *
 * The document is encrypted with halyard_control_streaminfo_crypt (AES-128-OFB under out1) at counter
 * 0, the counter `RP-Auth` already used with the CFB field cipher. Counter 0 is confirmed on hardware.
 *
 * The vendor's own launch spec carries `"adaptiveStreamMode":"resize"` as the last key of
 * `requestGameSpecification`, and this core omits it. Omitting it is harmless (spec sec4.3).
 */
#ifndef HALYARD_LAUNCH_SPEC_H
#define HALYARD_LAUNCH_SPEC_H

#include <stddef.h>
#include <stdint.h>

/* The document runs to roughly 1.1 KB before encryption. */
#define HALYARD_LAUNCH_SPEC_MAX 2048
/* base64 grows by 4/3, plus padding and a NUL. */
#define HALYARD_LAUNCH_SPEC_B64_MAX ((HALYARD_LAUNCH_SPEC_MAX * 4 / 3) + 8)

typedef struct {
    int width;          /* requested video width */
    int height;         /* requested video height */
    int fps;            /* 30 or 60 */
    int bitrate_kbps;   /* network.bwKbpsSent */
    int mtu;            /* network.mtu - declared form, not the interface MTU (see the .c) */
    int rtt_ms;         /* network.rtt - 0 when senkusha produced no sample */
    int is_hevc;        /* 0 = "avc" (the only option on the 3DS, which decodes H.264 only) */
    int is_hdr;         /* 0 = "SDR". "HDR" is an inference, never observed */
    /* Offer the requested resolution alone, scored 10, as the vendor does to a PS4 [W]. Set it for a PS4:
     * one offered the ladder can accept the session and never describe the stream. */
    int single_resolution;
} halyard_launch_spec_params;

/*
 * Builds the plaintext JSON into `out`. Returns the length written (excluding the NUL), or 0 if the
 * buffer is too small. `handshake_key` is the 16 random bytes, embedded base64.
 *
 * `out` should be HALYARD_LAUNCH_SPEC_MAX bytes. Do not put one on the stack in a 3DS build: the frame
 * limit is 8 KB.
 */
size_t halyard_launch_spec_build(const halyard_launch_spec_params *params,
                                 const uint8_t handshake_key[16],
                                 char *out, size_t out_size);

/*
 * The stream-resolution ladder, exposed for testing: every standard rung strictly shorter than
 * `height`, then the requested size appended last so it always scores highest. Returns bytes written.
 */
size_t halyard_launch_spec_resolutions(int width, int height, int fps, char *out, size_t out_size);

#endif /* HALYARD_LAUNCH_SPEC_H */
