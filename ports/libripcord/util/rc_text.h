/*
 * libripcord - small text helpers for the hand-parsed, HTTP-shaped wire formats (SRCH discovery, the
 * /sess/init and /sess/ctrl exchanges): trimming and case-insensitive header-name matching. No protocol
 * knowledge.
 */
#ifndef RC_TEXT_H
#define RC_TEXT_H

#include <stddef.h>

/* Case-insensitive, fixed-length compare. Stands in for strncasecmp, which C99 does not guarantee. */
int rc_text_equals_ci(const char *a, const char *b, size_t length);

/* Narrows [*start, *end) by advancing/retreating past leading/trailing ASCII whitespace. */
void rc_text_trim(const char **start, const char **end);

/* Copies the trimmed range [start, end) into dst, truncating to fit and always NUL-terminating. */
void rc_text_copy_trimmed(const char *start, const char *end, char *dst, size_t dst_size);

/* True if the trimmed range [start, end) is exactly `name`, case-insensitively. */
int rc_text_field_is(const char *start, const char *end, const char *name);

#endif /* RC_TEXT_H */
