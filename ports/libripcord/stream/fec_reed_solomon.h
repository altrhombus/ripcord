/*
 * libripcord - systematic Cauchy Reed-Solomon erasure coding over GF(2^8) (spec sec6.2): k source units
 * followed by m parity units, parity unit i being sum_j C[i][j] * source_j with
 * C[i][j] = 1 / (i XOR (m+j)) - [C] confirmed from the console's coding-matrix builder, over the field
 * fec_galois.h implements ([V] confirmed separately).
 *
 * Units sit in one contiguous buffer, unit u at u * coded_length, every unit exactly coded_length bytes.
 * Coding is per byte position.
 *
 * Recovery rebuilds the missing source units only, and succeeds whenever at least as many parity units
 * arrived as source units are missing.
 *
 * FEC_MAX_TOTAL_UNITS bounds k+m for this module's fixed working buffers. The wire header's 11-bit
 * unit_index (spec sec6.1) permits more; a frame over the cap is refused.
 */
#ifndef FEC_REED_SOLOMON_H
#define FEC_REED_SOLOMON_H

#include <stdint.h>
#include <stddef.h>

#define FEC_MAX_TOTAL_UNITS 64

/* Builds the m*k coding matrix into out (row-major, out[i*k+j] = 1/(i XOR (m+j))). Returns 0 if k+m
 * exceeds FEC_MAX_TOTAL_UNITS or either is 0; out must hold at least (size_t)m * (size_t)k bytes. */
int fec_reed_solomon_build_matrix(int k, int m, uint8_t *out);

/* Computes the m parity units (indices k..k+m-1) from the k source units already in units, in place.
 * m == 0 succeeds without writing. Used to build test fixtures. */
int fec_reed_solomon_encode(uint8_t *units, size_t coded_length, int k, int m);

/* Rebuilds the source units that did not arrive (index < k with arrived[index] == 0) in place. arrived
 * is an array of k+m flags (nonzero == arrived); arrived units are never written. Returns 0 when fewer
 * parity units arrived than source units are missing, or k+m exceeds FEC_MAX_TOTAL_UNITS. A frame with
 * nothing missing succeeds, whatever m is.
 *
 * Not reentrant: its working matrices are static, so only one call may run at a time in the process. */
int fec_reed_solomon_recover_source(uint8_t *units, size_t coded_length, int k, int m,
    const uint8_t *arrived);

#endif /* FEC_REED_SOLOMON_H */
