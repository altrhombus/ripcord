/*
 * libripcord - GF(2^8) arithmetic for the video FEC (spec sec6.2).
 *
 * Primitive polynomial 0x11d (x^8+x^4+x^3+x^2+1), confirmed [V] against the vendor binary. It is a fixed
 * constant, never negotiated. Multiplication and division go through exp/log tables.
 */
#ifndef FEC_GALOIS_H
#define FEC_GALOIS_H

#include <stdint.h>

void fec_galois_init(void); /* builds the exp/log tables; idempotent, call before any of the below */

uint8_t fec_galois_multiply(uint8_t a, uint8_t b);

/* a / b. Returns 0 and leaves *out unset if b == 0. */
int fec_galois_divide(uint8_t a, uint8_t b, uint8_t *out);

/* Multiplicative inverse: 1/a. Returns 0 and leaves *out unset if a == 0. */
int fec_galois_inverse(uint8_t a, uint8_t *out);

#endif /* FEC_GALOIS_H */
