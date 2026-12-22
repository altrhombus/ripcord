/* See rc_netlog.h. */
#include "rc_netlog.h"

#include <string.h>

#include <unistd.h>

#include <net/net.h>
#include <net/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>

static int s_sock = -1;
static int s_net_up;
static struct sockaddr_in s_dest;

/*
 * The result of the first sendto only. It tells "the console refused to send" from "the datagram did
 * not arrive" when the channel is open and nothing shows up. Later sends are fire-and-forget.
 */
static long s_first_send_result = RC_NETLOG_SEND_UNTRIED;

int rc_netlog_open(const char *ip, uint16_t port)
{
    if (s_sock >= 0)
        return 1;

    /* [X] netInitialize() before any socket call: assumed required for the POSIX names to work. */
    if (netInitialize() < 0)
        return 0;

    s_net_up = 1;

    /* PF_INET/IPPROTO_UDP spelled out, matching PSL1GHT's networktest sample. */
    s_sock = socket(PF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (s_sock < 0) {
        netDeinitialize();
        s_net_up = 0;
        return 0;
    }

    /* No bind(): a send-only datagram socket does not need one. */
    memset(&s_dest, 0, sizeof(s_dest));

    /*
     * sin_len is set to match PSL1GHT's networktest sample, not because sendto requires it: the console
     * accepted and answered a probe with the field zeroed (source/discovery/rc_discover.c). libripcord
     * leaves it unset.
     */
    s_dest.sin_len = (uint8_t)sizeof(s_dest);
    s_dest.sin_family = AF_INET;
    s_dest.sin_port = htons(port);

    /* inet_pton, not inet_addr: it reports failure instead of returning a valid-looking address. */
    if (inet_pton(AF_INET, ip, &s_dest.sin_addr) != 1) {
        (void)close(s_sock);
        s_sock = -1;
        (void)netDeinitialize();
        s_net_up = 0;
        return 0;
    }

    return 1;
}

void rc_netlog_write(const char *text)
{
    size_t len;
    ssize_t sent;

    if (s_sock < 0 || text == NULL)
        return;

    len = strlen(text);
    if (len == 0u)
        return;

    sent = sendto(s_sock, text, len, 0, (const struct sockaddr *)&s_dest, (socklen_t)sizeof(s_dest));

    /* The first result is recorded, the rest ignored. See s_first_send_result. */

    if (s_first_send_result == RC_NETLOG_SEND_UNTRIED)
        s_first_send_result = (long)sent;
}

int rc_netlog_is_open(void)
{
    return s_sock >= 0;
}

long rc_netlog_first_send_result(void)
{
    return s_first_send_result;
}

void rc_netlog_close(void)
{
    if (s_sock >= 0) {
        (void)close(s_sock);
        s_sock = -1;
    }
    if (s_net_up) {
        (void)netDeinitialize();
        s_net_up = 0;
    }
}
