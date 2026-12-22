/*
 * ripcord - normalising a PSN account id as typed.
 *
 * The id is a 64-bit number that tools print as decimal, hex, or the base64 of its eight bytes.
 * halyard_regist_message.c sends an all-decimal id as a little-endian uint64 and anything else as its
 * UTF-8 bytes, so a hex id sent as typed is refused by the console. Input is normalised to decimal
 * here, or refused with a reason.
 *
 * Base64 is recognised but not accepted: the byte order tools print is unconfirmed, so the user is asked
 * for the decimal form.
 */
#ifndef HALYARD_ACCOUNT_ID_H
#define HALYARD_ACCOUNT_ID_H

#include <stddef.h>

/* Decimal, 20 digits and a terminator. */
#define HALYARD_ACCOUNT_ID_TEXT_MAX 21

typedef enum {
    HALYARD_ACCOUNT_ID_OK = 0,
    HALYARD_ACCOUNT_ID_EMPTY,
    HALYARD_ACCOUNT_ID_BASE64,      /* recognised; its byte order is not ours to guess */
    HALYARD_ACCOUNT_ID_UNREADABLE
} halyard_account_id_status;

/*
 * Reads `in` as a 64-bit account id and writes it back as decimal. `out` needs
 * HALYARD_ACCOUNT_ID_TEXT_MAX bytes. Surrounding whitespace is ignored.
 *
 * Accepted: decimal digits, hex with an 0x prefix, and sixteen bare hex characters. [X] A bare hex id
 * is read as a number, most significant digit first. A tool that prints the eight bytes in wire order
 * would produce the reverse, and none has been checked.
 */
halyard_account_id_status halyard_account_id_normalise(const char *in, char *out, size_t size);

/* Why it was refused, as user-facing text. Never NULL. */
const char *halyard_account_id_status_text(halyard_account_id_status status);

#endif /* HALYARD_ACCOUNT_ID_H */
