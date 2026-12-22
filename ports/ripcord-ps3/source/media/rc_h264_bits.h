/*
 * ripcord-ps3 - H.264 RBSP bit reader (Exp-Golomb, emulation-prevention aware).
 *
 * The base of this port's H.264 syntax parsers (parameter sets, slice headers, access units).
 *
 * Emulation-prevention bytes (the 0x03 after 00 00) are skipped in place as the bytes are read. No
 * scratch buffer is needed.
 *
 * Errors are sticky. Every read returns 1 on success and 0 on running off the end of the buffer, and
 * once a read has failed every later one fails too, so a caller may parse a whole structure and check
 * once at the end. On failure the out-parameter is set to zero.
 *
 * Bits are read most significant first within each byte (ITU-T H.264 sec 7.2).
 */

#ifndef RC_H264_BITS_H
#define RC_H264_BITS_H

#include <stddef.h>
#include <stdint.h>

typedef struct {
    const uint8_t *data;   /* NAL payload, start code and one-byte NAL header already removed */
    size_t size;
    size_t byte;           /* index of the byte bits are currently being drawn from */
    unsigned bit;          /* 0..7, bits already consumed of data[byte], MSB first */
    unsigned zeros;        /* consecutive 0x00 bytes ending at the previous byte - EPB detection */
    size_t consumed;       /* payload bits read, excluding any emulation-prevention byte skipped */
    int failed;            /* sticky */
} rc_h264_bits;

/*
 * `payload` is the NAL unit with its start code and its one-byte header (forbidden_zero/nal_ref_idc/
 * nal_unit_type) already stripped.
 */
void rc_h264_bits_init(rc_h264_bits *br, const uint8_t *payload, size_t size);

/* u(n), 1 <= n <= 32. */
int rc_h264_bits_u(rc_h264_bits *br, unsigned n, uint32_t *out);

/* u(1), as an int. */
int rc_h264_bits_flag(rc_h264_bits *br, int *out);

/* ue(v) - unsigned Exp-Golomb. The leading-zero run is capped at 32. */
int rc_h264_bits_ue(rc_h264_bits *br, uint32_t *out);

/* se(v) - signed Exp-Golomb, the usual zig-zag mapping of ue(v). */
int rc_h264_bits_se(rc_h264_bits *br, int32_t *out);

/* 1 while no read has run off the end. */
int rc_h264_bits_ok(const rc_h264_bits *br);

/* Payload bits consumed so far, not counting skipped emulation-prevention bytes. Used by the tests. */
size_t rc_h264_bits_consumed(const rc_h264_bits *br);

#endif /* RC_H264_BITS_H */
