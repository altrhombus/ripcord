# PS5 Remote Play — controller input packet (tentative)

**Superseded by `ps5-remoteplay-v1-spec.md` §6.3.** The controller-input format is specified there
`[V]`, re-derived by decrypting our own capture with our own stream keys: two packet types (6, input
state; 1, input events) on a shared 12-byte header. §6.3 also found the "channel `0x0e`, 66-byte"
labelling below unreliable. Implement from §6.3; this file is kept as the record of the first
plaintext reading.

Status: draft. The header shape below is from 5 packets of the first capture. A ~660-packet sample from a
full WAN session (`ps5-wan-relay.md`) confirmed the channel and shape and corrected offset 1; offsets 3
onward are unverified against it. An implementation cannot rely on the field meanings below; the decrypted
layout is in §6.3.

Source: our own packet capture. Client→console UDP traffic on port 9297 forms a size class of 66-byte UDP
payloads (108 bytes on the wire after the 42-byte Ethernet/IPv4/UDP prefix). It is channel `0x0e` of the
multiplexed stream framing in `ps5-av-stream.md`: the header below is the common stream header
(channel/counter/tag/sequence) plus input-specific fields.

**Large-sample correction.** Offset 1 is not constant: over a ~200 s session it rose from `0x00` to `0x0a`,
about once every 16-18 seconds, and never wrapped. Read as a coarse session-relative counter. Offset 2 is a
separate, faster field: in the WAN sample it advanced by roughly 4 per packet, packets arriving about every
270 ms.

**Redaction note**: the encrypted-payload region is reproduced only as byte counts and entropy
observations, never verbatim.

## Observed header (UDP payload, before the encrypted region)

Across 5 consecutive packets in the capture:

| Offset (in UDP payload) | Size | Observed values across 5 packets | Read as |
|---|---|---|---|
| 0 | 2 bytes | `0E 00` in all 5 | Byte 0 = channel `0x0e` (controller input), constant. Byte 1 is a slow session-relative counter (the large-sample correction above). |
| 2 | 1 byte | `05, 05, 06, 07, 07` | Slowly-incrementing counter, unclear cadence relative to the field below |
| 3 | 2 bytes | Different every packet, no visible pattern | Possibly a partial checksum/MAC fragment, or the start of the encrypted region - not resolved |
| 5 | 4 bytes | `00000001, 00000002, 00000003, 00000004, 00000006` (big-endian) | Sequence number - monotonic, one gap observed (5 missing = one packet not captured or not sent) |
| 9 | 4 bytes | Different every packet, no visible pattern | Likely a MAC/IV fragment covering the payload |
| 13 | 4 bytes | `000000D0, 00000120, 00000170, 000001C0, 00000240` (big-endian) | Increments by a roughly-constant ~80 (0x50) per sequence step for consecutive sequence numbers, but the one observed 2-sequence-number gap only produced a ~128 (0x80) jump rather than ~160 - reads more like an independent, real-time-following counter (e.g. a timestamp at a fixed tick rate) than a value strictly derived from the sequence number. Tentative. |
| 17 | 4 bytes | `01 00 00 01` in all 5 | Constant flags/sub-type field for this packet class |
| 21 | 45 bytes | High entropy, changes completely every packet | Consistent with an encrypted+authenticated controller-state payload (buttons/sticks/triggers, encrypted using the session key established during the control handshake (`ps5-v2-control-plane.md`), likely with the sequence number and/or timestamp field above contributing to the AEAD nonce) |

## What's still needed

- A capture with ~30 documented button, stick and system-button actions showed the input channel at a
  constant rate and a constant 66-byte payload, active or idle: no timing or size signal correlates to a
  press (`ps5-wan-relay.md`). The button-to-byte mapping is in `ps5-remoteplay-v1-spec.md` §6.3.
- Resolve the offset-2 fast counter and the offset-3 unpredictable 2 bytes.
- Re-derive this table's offsets 2 onward against the large sample.
