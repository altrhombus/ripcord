/*
 * libripcord - the candidates of an internet (account-route) connect: which ones we offer, and which of
 * the console's we talk to.
 *
 * The signaling itself (the OFFER/ACCEPT/RESULT POSTs and the push WebSocket) belongs to the front end.
 * Here are the two decisions inside it that every client has to make identically. Either one wrong
 * fails silently: our packets still leave, and the peer was never told where to send.
 *
 * No JSON, no OS: a candidate arrives as plain data, and this host's interfaces as a list the front end
 * enumerated.
 */
#ifndef HALYARD_WAN_CANDIDATES_H
#define HALYARD_WAN_CANDIDATES_H

#include <stddef.h>
#include <stdint.h>

#define HALYARD_WAN_TYPE_MAX 16    /* "STUN", "STATIC", "LOCAL", or whatever a console sends */
#define HALYARD_WAN_ADDRESS_MAX 64 /* text: room for any IPv6 form, although only IPv4 is ever used */

/* The account route's control port, where a console advertises its candidates. A required on-wire value. */
#define HALYARD_WAN_CONTROL_PORT 9303u

/*
 * One candidate, as signaling carries it. The type stays a string so an unknown kind is ignored, not a
 * failure. The address stays text, as the OFFER carried it, and may not parse.
 */
typedef struct {
    char type[HALYARD_WAN_TYPE_MAX];
    char address[HALYARD_WAN_ADDRESS_MAX];
    uint16_t port;
} halyard_wan_candidate;

/* One of this host's up IPv4 interfaces, both fields in network order. */
typedef struct {
    uint8_t address[4];
    uint8_t netmask[4];
} halyard_wan_interface;

/*
 * Strict dotted-quad IPv4: four decimal parts of 1-3 digits, each <= 255, and nothing else. Returns 1
 * and fills `out` (network order), or 0.
 */
int halyard_wan_parse_ipv4(const char *text, uint8_t out[4]);

/* Formats `address` (network order) as a dotted quad into `out`. Returns the length, or 0 if it does not fit. */
size_t halyard_wan_format_ipv4(const uint8_t address[4], char *out, size_t out_size);

/*
 * Whether `address` sits on a network this host is attached to, tested against each interface's own
 * mask. An interface with a zero mask never matches.
 */
int halyard_wan_shares_subnet(const uint8_t address[4], const halyard_wan_interface *interfaces,
                              size_t interface_count);

#define HALYARD_WAN_OUR_CANDIDATES_MAX 3

/*
 * What we offer, in the captured client's order:
 *
 *   STUN    the reflexive mapping the NAT assigned (when one was gathered)
 *   STATIC  that public address with our port, a port-preserving guess; only when the mapped port
 *           differs from ours
 *   LOCAL   our own address and port (when known)
 *
 * Either address may be NULL for "not known". Returns the count (0..3), or -1 for a NULL `out`, a
 * capacity under HALYARD_WAN_OUR_CANDIDATES_MAX, or an address too long for a candidate.
 *
 * The ports must be those of the socket that will carry the traffic: the reflexive half has to come
 * from rc_stun_gather on that same socket. The control association and the A/V leg are two sockets, so
 * two calls here.
 */
int halyard_wan_our_candidates(const char *local_address, uint16_t local_port, const char *reflexive_address,
                               uint16_t reflexive_port, halyard_wan_candidate *out, size_t out_capacity);

/*
 * Which of the console's offered candidates to talk to, and to name back in our ACCEPT. Returns its
 * index, or -1 for an empty list.
 *
 *   1. the first whose address parses and shares a subnet with one of our interfaces;
 *   2. else the first whose address parses;
 *   3. else the first whose address equals `console_host` verbatim (NULL skips this step);
 *   4. else the first candidate.
 *
 * The transport and the ACCEPT must use this same choice. If the chosen candidate does not parse with
 * halyard_wan_parse_ipv4, reach the console at console_host on HALYARD_WAN_CONTROL_PORT.
 */
int halyard_wan_choose_candidate(const halyard_wan_candidate *candidates, size_t candidate_count,
                                 const halyard_wan_interface *interfaces, size_t interface_count,
                                 const char *console_host);

#endif /* HALYARD_WAN_CANDIDATES_H */
