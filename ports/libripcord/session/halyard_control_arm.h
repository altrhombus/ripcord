/*
 * libripcord - the control-listener arming probe.
 *
 * A 4-byte UDP probe to the control port (9295), sent before the TCP connect as the vendor does: "SRC3"
 * for PS5, "SRC2" for PS4, answered with "RES3"/"RES2". One probe serves both /sess/init and the
 * /sess/ctrl reconnect that follows it, so send it once per connection attempt.
 *
 * [X] Whether the console needs it. An awake console accepted TCP 9295 with no probe at all; whether a
 * resting or long-idle one refuses a cold connect is unconfirmed, and so is what earns a reply
 * (docs/protocol/ps5-local-discovery.md, "The arm probe's source port and timing"). A caller that sees
 * no reply still proceeds to the TCP connect after a short settle.
 */
#ifndef HALYARD_CONTROL_ARM_H
#define HALYARD_CONTROL_ARM_H

#include <stddef.h>
#include <stdint.h>

#define HALYARD_CONTROL_ARM_PORT 9295
#define HALYARD_CONTROL_ARM_PROBE_SIZE 4

/* How long to listen for the reply, and how long to let the console settle before speaking to it. */
#define HALYARD_CONTROL_ARM_REPLY_WINDOW_MS 2000u
#define HALYARD_CONTROL_ARM_SETTLE_MS       200u

/* Writes the 4-byte ASCII probe ("SRC3" or "SRC2") into out, which is not NUL-terminated. */
void halyard_control_arm_build_probe(int is_ps5, char out[HALYARD_CONTROL_ARM_PROBE_SIZE]);

/* True if `data` (at least 4 bytes) starts with the reply magic for `is_ps5`, "RES3"/"RES2". Trailing
 * bytes are not interpreted. */
int halyard_control_arm_is_reply(int is_ps5, const uint8_t *data, size_t length);

/*
 * Sends the probe, waits briefly for the reply, then settles. Returns 1 if a reply was seen, 0 if not;
 * callers proceed either way.
 *
 * Registration sends it too. [X] Whether a registration POST without it is refused, with 80108bff, has
 * not been isolated on hardware.
 */
int halyard_control_arm_probe(const char *host, int is_ps5);

#endif /* HALYARD_CONTROL_ARM_H */
