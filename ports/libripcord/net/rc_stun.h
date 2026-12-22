/*
 * libripcord - a minimal STUN client: send a Binding Request, read back this host's reflexive address.
 *
 * Public RFC material (RFC 3489, RFC 5389, with RFC 5769's sample vectors), nothing console-specific.
 * It produces the public ip:port a NAT assigns to a local socket, which a distant console must be told
 * to send to. The LAN path needs none of this.
 *
 * Two layers, in separate translation units so the parser links without a CSPRNG:
 *
 *   rc_stun.c         the message layer. Builds a request into a caller buffer, parses a response. No
 *                     sockets, no clock, no randomness.
 *   rc_stun_client.c  the socket layer. Sends on a caller's socket and waits for the matching answer.
 *
 * Scope: no attributes are sent and none are authenticated, so this targets ordinary public servers.
 * Unknown or integrity-bearing attributes in an answer are skipped, never rejected. IPv4 transport
 * only, although an IPv6 address inside a response is decoded (see rc_stun_address).
 */
#ifndef RC_STUN_H
#define RC_STUN_H

#include <stddef.h>
#include <stdint.h>

/* Declared, not included: only rc_stun_gather takes one, by pointer. */
struct sockaddr_in;

#define RC_STUN_HEADER_SIZE 20
#define RC_STUN_MAGIC_COOKIE 0x2112A442u

/*
 * The transaction id comes in two sizes, two framings of the same 16 header bytes. RFC 5389 splits
 * bytes 4..20 into the fixed magic cookie and a 12-byte id. RFC 3489 calls all 16 bytes the transaction
 * id and has no cookie. Given 12 bytes, the builder writes the cookie and then the id; given 16, it
 * writes them verbatim. Pass 16 only for a server that predates the cookie.
 */
#define RC_STUN_TRANSACTION_ID_SIZE 12
#define RC_STUN_CLASSIC_TRANSACTION_ID_SIZE 16

#define RC_STUN_BINDING_REQUEST 0x0001u
#define RC_STUN_BINDING_SUCCESS 0x0101u
#define RC_STUN_BINDING_ERROR 0x0111u

#define RC_STUN_FAMILY_IPV4 0x01u
#define RC_STUN_FAMILY_IPV6 0x02u

/*
 * A reflexive endpoint. `address` is in network byte order (the first 4 bytes for IPv4, all 16 for
 * IPv6), so it copies straight into a sockaddr's address field. `port` is in host order.
 */
typedef struct {
    uint8_t family; /* RC_STUN_FAMILY_IPV4 or RC_STUN_FAMILY_IPV6 */
    uint16_t port;
    uint8_t address[16];
} rc_stun_address;

/* A parsed message. */
typedef struct {
    uint16_t type;
    uint8_t transaction_id[RC_STUN_TRANSACTION_ID_SIZE];
    int has_mapped_address;
    rc_stun_address mapped_address;
} rc_stun_message;

/* ---- the message layer (rc_stun.c) ---- */

/*
 * Writes a 20-byte Binding Request, with no attributes, into `out`. `transaction_id` must be 12 or 16
 * bytes (see above). Returns the length written, always RC_STUN_HEADER_SIZE, or 0 for a NULL argument,
 * any other id length, or a buffer too small.
 *
 * The id must be unpredictable: it is the only thing tying a datagram to this request. rc_stun_gather
 * draws it from the CSPRNG.
 */
size_t rc_stun_build_binding_request(const uint8_t *transaction_id, size_t transaction_id_len,
                                     uint8_t *out, size_t out_size);

/*
 * Reads any RFC 5389 message. Returns 1 and fills `out`, or 0 when `data` is not a STUN message: too
 * short, a type with either top bit set, the wrong cookie, or attributes declared past the end of the
 * datagram.
 *
 * Lenient: bytes after the declared attribute region are ignored, an attribute running past that region
 * ends the walk (keeping any address already found), and an attribute that cannot be read as an address
 * is skipped. An XOR-MAPPED-ADDRESS (0x0020, or the pre-standard 0x8020) wins over a MAPPED-ADDRESS
 * wherever each appears.
 */
int rc_stun_parse(const uint8_t *data, size_t length, rc_stun_message *out);

typedef enum {
    RC_STUN_RESPONSE_OK = 0,        /* our Binding Success, and *out holds the reflexive address */
    RC_STUN_RESPONSE_NO_ADDRESS,    /* our Binding Success, carrying no address we can read */
    RC_STUN_RESPONSE_NOT_STUN,      /* not a STUN message at all */
    RC_STUN_RESPONSE_NOT_SUCCESS,   /* STUN, but not a Binding Success (an error response, a request) */
    RC_STUN_RESPONSE_MISMATCH,      /* a Binding Success for some other transaction */
    RC_STUN_RESPONSE_BAD_ARGUMENT   /* NULL pointer, or a transaction id that is not 12 or 16 bytes */
} rc_stun_response_status;

/*
 * Is this datagram the answer to my request, and what did it say? `transaction_id` is the one the
 * request was built with, 12 or 16 bytes.
 *
 * With 12 bytes: rc_stun_parse, then type == Binding Success, then the id. With 16 the cookie check is
 * replaced by comparing all 16 header bytes (RFC 3489's test).
 *
 * `*out` is written only on RC_STUN_RESPONSE_OK.
 */
rc_stun_response_status rc_stun_parse_binding_response(const uint8_t *data, size_t length,
                                                       const uint8_t *transaction_id,
                                                       size_t transaction_id_len, rc_stun_address *out);

/* ---- the socket layer (rc_stun_client.c) ---- */

/* Defaults: 500 ms per attempt and three attempts per server. */
#define RC_STUN_DEFAULT_TIMEOUT_MS 500u
#define RC_STUN_DEFAULT_ATTEMPTS 3u

typedef enum {
    RC_STUN_GATHER_OK = 0,       /* *out_reflexive and *out_server_index are set */
    RC_STUN_GATHER_NO_ANSWER,    /* every attempt on every server ran out; a normal outcome */
    RC_STUN_GATHER_BAD_ARGUMENT,
    RC_STUN_GATHER_NO_ENTROPY,   /* rc_random_bytes failed; no request was sent with a guessable id */
    RC_STUN_GATHER_SOCKET_ERROR  /* the socket could not be made non-blocking, or a send failed */
} rc_stun_gather_status;

/*
 * Asks each server in turn, each up to `attempts_per_server` times (0 is taken as 1), with a fresh
 * transaction id per attempt, and returns the first answer.
 *
 * The socket is the caller's, and must be the one that will carry the traffic: a NAT maps per source
 * port, so a reflexive address is meaningful only for the socket it was gathered on. The control
 * association and the A/V connection are separate sockets and each needs its own call.
 *
 * The socket must already be bound, is not connect()ed (requests go out with sendto), and is left open.
 * It is put into non-blocking mode if it is not already.
 *
 * Anything else arriving while an attempt waits is read and discarded, so gather before the session
 * starts talking.
 *
 * `servers` are IPv4 addresses in network order, as rc_udp_open fills them. Name resolution is the
 * caller's.
 *
 * Blocks for at most server_count * attempts * per_attempt_timeout_ms (plus a poll interval per
 * attempt). There is no cancellation.
 */
rc_stun_gather_status rc_stun_gather(int sock, const struct sockaddr_in *servers, size_t server_count,
                                     unsigned attempts_per_server, uint32_t per_attempt_timeout_ms,
                                     rc_stun_address *out_reflexive, size_t *out_server_index);

/* ---- NAT classification (rc_stun_mapping.c) ---- */

/*
 * A reflexive address, and whether the NAT was measured to map it the same way for two different
 * destinations.
 *
 *   endpoint_independent   1  two servers saw the same address and port: usable by anyone, a console included
 *                          0  they differed: a per-destination (symmetric) NAT, where no advertised
 *                             candidate can work
 *                         -1  only one server answered, so there was nothing to compare
 */
typedef struct {
    rc_stun_address reflexive;
    int endpoint_independent;
} rc_stun_mapping;

/* Same family, port and address bytes (4 for IPv4, 16 for IPv6). Pure; 0 for NULL. */
int rc_stun_address_equal(const rc_stun_address *a, const rc_stun_address *b);

/*
 * Asks `servers` in order, one at a time through rc_stun_gather, until two have answered, and
 * classifies the NAT from the pair. RC_STUN_GATHER_OK with *out set when at least one answered;
 * RC_STUN_GATHER_NO_ANSWER when none did (a normal outcome).
 *
 * The servers should be on different operators: two names of one provider can resolve to one host, and
 * a symmetric NAT would then look endpoint-independent.
 *
 * Asks on `sock` itself, which must be the socket that will carry the traffic (see rc_stun_gather).
 */
rc_stun_gather_status rc_stun_discover_mapping(int sock, const struct sockaddr_in *servers, size_t server_count,
                                               unsigned attempts_per_server, uint32_t per_attempt_timeout_ms,
                                               rc_stun_mapping *out);

#endif /* RC_STUN_H */
