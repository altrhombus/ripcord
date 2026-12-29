# PS5 Remote Play — WAN/relay session behavior

Status: draft, from one capture session: a connection from a network distinct from the console's home LAN
to a console that was already awake, followed by ~30 documented controller inputs and a disconnect that put
the console to sleep.

Source: own packet capture, 2026-07-10. The sources are set out in [`NOTICE`](../../NOTICE); each source is
recorded in `docs/protocol-research-log.md`.

**Redaction note**: this capture involves real public IP addresses (both the client's and the peer's). None
are reproduced here, only their roles, and no cryptographic material is reproduced.

**The relay reading is `[X]`.** This document calls the session's WAN peer a relay. The capture shows one WAN
address serving the direct session's ports and framing; that it was a PSN relay and not the console's own
public address was assumed. A relay path is otherwise unseen (`ps5-v2-control-plane.md` §15, and the
2026-09-05 update below), and Ripcord implements none.

## The relay carries real media, transparently

The whole session's UDP traffic went to a single WAN address, the one `ps5-network-architecture.md` saw as a
WAN peer in LAN captures.

The traffic uses the same ports as a direct LAN session (9303 for control, 9297 for the A/V+input stream)
and the same `RPCS` control-frame format and multiplexed stream framing documented in
`ps5-session-transport.md` and `ps5-av-stream.md`. Only the destination IP differs from a direct session.

In the `/sess/init` and `/sess/ctrl` requests (see `ps5-v2-control-plane.md`), the `Host:` header carried
this WAN address, not a LAN address.

The registration key presented was the same value as in every other capture of this console+account pair:
it is scoped to the account+console relationship, not to network path or transport.

## Multiple connection attempts before success

The session begins at a single point in the capture and runs uninterrupted; no retries are visible in its
own traffic. The cloud host cluster (config, auth, account info, presence, push) was hit twice, and only the
second was followed by session traffic. Read as: the earlier attempts failed at the cloud/signaling stage,
which encrypted traffic alone cannot prove.

During both cloud clusters the client also sent a few SRCH-style probes (`ps5-local-discovery.md`) to a
specific device on its own network (not a broadcast, and not the console).

## A correction: the RUDP "connection ID" is not per-session

The 4-byte value `24 4F 24 4F` after the bootstrap phase is not a per-session connection ID: the identical
value sits at the identical offset in four independently established sessions. The header as this capture
read it:

| Offset | Size | Field |
|---|---|---|
| 0 | 1 byte | Flags (constant `0xC0` in every packet checked) |
| 1 | 1 byte | Payload length (of the *rest* of this UDP payload) |
| 2 | 4 bytes | Fixed magic constant (not a connection ID - see above) |
| 6 | 4 bytes | Varies per packet - sequence/ack-like field, still not fully decoded |
| 10+ | rest | HTTP request/response, or `RPCS` frame, or a short ACK-only frame |

**Superseded.** This table is the capture-only reading; `ps5-session-transport.md`, "Phase 2 — the chunk
layer", has the layout, in which these four bytes are a pair of 16-bit port words and not a magic.

## Up-direction channels scale up significantly on WAN

The multiplexed stream's up-direction channel mix, against `ps5-av-stream.md`'s LAN-derived channel map:

- The controller-input channel (`0x0e`) ran at a constant ~3.7 packets/second for the whole ~200-second
  session, pressed or idle, with the same fixed 66-byte payload as on the LAN. Its second header byte is a
  slowly incrementing counter (`0x00` at session start, `0x0a` about 180 seconds later), not a rotating
  sub-flag; see `ps5-controller-input-packet.md`.
- A feedback/report channel (`0x00`, sub-flags `0x2d`) ran at a constant ~9.5 packets/second.
- A channel family (`0x06`, sub-flag values `0x00`-`0x0a`) ran at a combined ~54 packets/second, the largest
  up-direction family in any capture. The LAN captures showed `0x06` only as rare control.

Read as: the client sends more network-quality telemetry over a real WAN path, most of it on `0x06` `[X]`.

## Button-press correlation: a negative result

The input channel's packet rate, size and timing are constant whether or not any of the ~30 documented
actions was occurring. The input protocol is a fixed-rate full-state stream, not an event-driven one, so
traffic analysis cannot recover the button-to-byte mapping. Decryption did: `ps5-remoteplay-v1-spec.md` §6.3.

## Session end: no separate "sleep" command found on the wire

Observed at the end of the session, in order:

1. A burst of full-MTU video fragments (keyframe-sized, `ps5-av-stream.md`) at the point the input channel
   stops.
2. The input channel (`0x0e`) stops entirely.
3. A short run of small `RPCS` frames, sized differently from the steady keepalive, then all traffic stops.

The rest-mode instruction is a frame on the binary control channel (below). There is no cloud call for it
(`ps5-cloud-session-api.md`).

## Update (2026-09-05) — how the relay address would reach a client

How a client would learn a relay's address is **`[X]`**.

A rendezvous session's candidates come from the console's `OFFER`, and the only candidate types our
signalling captures hold are `LOCAL`, `STATIC` and `STUN`: no relay type. A relay reconciles with that only
if it is handed over as the console's ordinary candidate; a client that connects to whatever the `OFFER`
names would then use it without knowing.

**Untested either way.** Our own off-network session (2026-09-05) was direct: the console's `STATIC`
candidate was its home network's public address, and the client hole-punched straight to it. The vendor
client's own WAN session (`cap73`, 2026-08-20) reached the console at a public address on UDP 9303 and 9297.
Nothing has exercised a path where a direct one was impossible.

## What's still needed

- Characterize the `0x06` channel family's framing, including whether its sub-flag byte behaves like the
  input channel's slow counter.
- The rest-mode instruction is an empty `0x0050` frame on the binary control channel, acked `0x8050` **[V]**,
  and not the Takion `DISCONNECT` (`ps5-local-discovery.md`, "LAN wake").

*Evidence:* `remote-connect-search-internet-pair`, `cap52`, `cap73`.
