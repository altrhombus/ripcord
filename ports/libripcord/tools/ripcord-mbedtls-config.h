/*
 * libripcord - a minimal Mbed TLS configuration: elliptic curves and bignums, nothing else.
 *
 * ports/libripcord/crypto/rc_ecdh.c uses Mbed TLS for ECDH over P-256 and P-521 only, through its
 * mbedtls_ecp_* and mbedtls_mpi_* entry points. Randomness comes from the caller (rc_random_bytes,
 * platform/rc_platform.h). This file is an allow-list: what it enables is everything Ripcord asks of
 * Mbed TLS.
 */

#ifndef RIPCORD_MBEDTLS_CONFIG_H
#define RIPCORD_MBEDTLS_CONFIG_H

/* Bignum arithmetic - mbedtls_mpi_*, the layer ECP is built on. */
#define MBEDTLS_BIGNUM_C

/* Elliptic curves over a prime field - mbedtls_ecp_*. */
#define MBEDTLS_ECP_C

/*
 * The two curves the protocol selects: P-521 for negotiated protocol versions 0x0d-0x11, P-256
 * otherwise.
 */
#define MBEDTLS_ECP_DP_SECP256R1_ENABLED
#define MBEDTLS_ECP_DP_SECP521R1_ENABLED

/* The fast reduction routines for the NIST primes. */
#define MBEDTLS_ECP_NIST_OPTIM

/*
 * No internal DRBG. Mbed TLS blinds its scalar multiplications with the caller's RNG when one is passed,
 * and uses its own CTR_DRBG only when f_rng is NULL. Without this define, check_config.h requires
 * MBEDTLS_CTR_DRBG_C and MBEDTLS_ENTROPY_C, an entropy source that cannot work on a console (rc_ecdh.h).
 *
 * Every call site in ports/libripcord/crypto/rc_ecdh.c must pass a real (rng, rng_ctx) pair. With this
 * define, a call that passes NULL for f_rng runs unblinded, which is a vulnerability.
 */
#define MBEDTLS_ECP_NO_INTERNAL_RNG

/*
 * Not enabled, each on purpose:
 *
 *   MBEDTLS_ENTROPY_C / MBEDTLS_CTR_DRBG_C - the RNG is the caller's (rc_ecdh.h).
 *   MBEDTLS_SELF_TEST     - known-answer checks live in ports/libripcord/tests.
 *   MBEDTLS_PLATFORM_C    - mbedtls_calloc/mbedtls_free then resolve straight to calloc/free.
 *   MBEDTLS_FS_IO, MBEDTLS_HAVE_TIME, MBEDTLS_NET_C - no filesystem, clock or sockets.
 *   MBEDTLS_SSL_*, MBEDTLS_X509_* - this is not TLS.
 */

#include "mbedtls/check_config.h"

#endif /* RIPCORD_MBEDTLS_CONFIG_H */
