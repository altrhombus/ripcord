/* See rc_discover.h. */
#include "rc_discover.h"

#include "platform/rc_platform.h"

#include <errno.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

#include <net/net.h>
#include <net/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>

/* sin_len is set on every sockaddr here: the PS3's sockaddr_in carries a leading BSD-style length byte. */
static void fill_addr(struct sockaddr_in *a, const char *ip, unsigned short port)
{
    memset(a, 0, sizeof(*a));
    a->sin_len = (uint8_t)sizeof(*a);
    a->sin_family = AF_INET;
    a->sin_port = htons(port);
    if (ip == NULL)
        a->sin_addr.s_addr = INADDR_ANY;
    else
        (void)inet_pton(AF_INET, ip, &a->sin_addr);
}

/*
 * Both families. They differ in the port they listen on and the protocol version they expect echoed
 * back: 9302 and 00030010 for a PS5, 987 and 00020020 for a PS4.
 *
 * One socket serves both: replies come back to the probe's source address and port, and each reply
 * carries its own host type.
 */
static const halyard_discovery_profile *const kProfiles[] = {
    &halyard_discovery_profile_ps5,
    &halyard_discovery_profile_ps4,
};
#define RC_DISCOVER_PROFILES ((int)(sizeof(kProfiles) / sizeof(kProfiles[0])))

/* Open, pump, close: the non-blocking form. rc_discover is these three in a loop. */
int rc_discover_open(rc_discover_result *out)
{
    const halyard_discovery_profile *profile = &halyard_discovery_profile_ps5;
    char probe[128];
    size_t probe_len;
    struct sockaddr_in local, bcast;
    int sock = -1;
    int on = 1;
    int p;


    memset(out, 0, sizeof(*out));

    probe_len = halyard_discovery_build_probe(profile, probe, sizeof(probe));
    if (probe_len == 0u)
        return -1;

    sock = socket(PF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (sock < 0)
        return -1;

    if (setsockopt(sock, SOL_SOCKET, SO_BROADCAST, &on, (socklen_t)sizeof(on)) < 0) {
        (void)close(sock);
        return -1;
    }
    out->socket_ok = 1;

    /*
     * Asks whether bind() to port 0 is accepted, and records the answer. A refusal is not fatal:
     * discovery falls back to a fixed port.
     */
    fill_addr(&local, NULL, 0);
    if (bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local)) < 0) {
        out->bind_port0_ok = 0;
        out->bind_errno = errno;

        /* Fall back to the discovery port itself, which a console is willing to talk to. */
        fill_addr(&local, NULL, profile->port);
        if (bind(sock, (struct sockaddr *)&local, (socklen_t)sizeof(local)) < 0) {
            (void)close(sock);
            return 0;
        }
    } else {
        out->bind_port0_ok = 1;
    }

    fill_addr(&bcast, "255.255.255.255", profile->port);

    /*
     * The sin_len question (see rc_discover.h): the same probe goes out once with the field zeroed,
     * then once with it set. Reply handling is the same either way.
     */
    {
        struct sockaddr_in zeroed = bcast;
        zeroed.sin_len = 0;
        out->sinlen_zero_send_ok =
            (sendto(sock, probe, probe_len, 0, (struct sockaddr *)&zeroed,
                    (socklen_t)sizeof(zeroed)) >= 0) ? 1 : 0;
    }

    if (sendto(sock, probe, probe_len, 0, (struct sockaddr *)&bcast, (socklen_t)sizeof(bcast)) < 0) {
        (void)close(sock);
        return -1;
    }
    out->sinlen_set_send_ok = 1;
    out->probes_sent = out->sinlen_zero_send_ok ? 2 : 1;

    /* The remaining families. The first profile is already out. A failed send here is not fatal. */
    for (p = 1; p < RC_DISCOVER_PROFILES; p++) {
        char other[128];
        size_t other_len = halyard_discovery_build_probe(kProfiles[p], other, sizeof(other));

        if (other_len == 0u)
            continue;
        fill_addr(&bcast, "255.255.255.255", kProfiles[p]->port);
        if (sendto(sock, other, other_len, 0, (struct sockaddr *)&bcast,
                   (socklen_t)sizeof(bcast)) >= 0)
            out->probes_sent++;
    }

    return sock;
}

int rc_discover_pump(int sock, rc_discover_result *out, int found)
{
    if (sock < 0 || out == NULL)
        return found;

    /* One pass of whatever has arrived, and no waiting. The caller decides how long to keep asking. */
    while (found < RC_DISCOVER_MAX) {
        char buf[1024];
        struct sockaddr_in from;
        socklen_t from_len = (socklen_t)sizeof(from);
        ssize_t n;

        memset(&from, 0, sizeof(from));
        n = recvfrom(sock, buf, sizeof(buf) - 1u, MSG_DONTWAIT,
                     (struct sockaddr *)&from, &from_len);
        if (n <= 0)
            break;

        out->datagrams_rx++;
        buf[n] = '\0';

        {
            char ip[HALYARD_DISCOVERY_ADDRESS_MAX];
            const char *src = inet_ntop(AF_INET, &from.sin_addr, ip, (socklen_t)sizeof(ip));

            if (halyard_discovery_parse_response(buf, (size_t)n, src, &out->console[found])) {
                int dup = 0;
                int j;

                out->parsed++;

                /* Dedupe by host-id: two probes go out, and a console can answer one more than once. */
                for (j = 0; j < found; j++)
                    if (strcmp(out->console[j].host_id, out->console[found].host_id) == 0) {
                        dup = 1;
                        break;
                    }

                if (!dup)
                    found++;
            }
        }
    }

    return found;
}

void rc_discover_close(int sock)
{
    if (sock >= 0)
        (void)close(sock);
}

/* The blocking form, built from the three above. */
int rc_discover(unsigned timeout_ms, rc_discover_result *out)
{
    uint64_t deadline;
    int sock, found = 0;

    sock = rc_discover_open(out);
    if (sock < 0)
        return 0;

    deadline = rc_time_ms() + (uint64_t)timeout_ms;
    while (rc_time_ms() < deadline && found < RC_DISCOVER_MAX) {
        int before = found;

        found = rc_discover_pump(sock, out, found);
        if (found == before)
            rc_sleep_ms(20u);
    }

    rc_discover_close(sock);
    return found;
}
