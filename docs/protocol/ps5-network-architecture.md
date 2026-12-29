# PS5 Remote Play — end-to-end network architecture (overview)

Status: draft. The overview that frames the per-flow specs (`ps5-session-transport.md`,
`ps5-v2-control-plane.md`, `ps5-av-stream.md`, `ps5-local-discovery.md`, `ps5-cloud-session-api.md`). It is the first captures'
packet-level reading of the vendor client's traffic; where a later spec has settled a point, this document
says so and that spec governs.

Source: own packet captures on the author's own LAN, the first a full session lifecycle (account sign-in,
console connect, live streaming, disconnect), observed at IP/port level plus whatever each protocol layer
exposes in the clear. First written 2026-07-10. The sources are set out in [`NOTICE`](../../NOTICE); each
source is recorded in `docs/protocol-research-log.md`.

**Redaction note**: no IP addresses, hostnames tied to a specific device, account identifiers, or
captured cryptographic values are reproduced here. Only structure, port numbers, well-known public
hostnames, protocol layers, and field encodings are documented.

## The three tiers

The vendor client's "connect to my PS5" involves three network relationships, established in this order:

1. **PSN cloud services (TCP/TLS, WAN)** — account authentication, remote-play configuration and session
   coordination. All HTTPS; read through our own TLS-decrypted captures (`ps5-cloud-session-api.md`). No
   registration key is fetched from the cloud.
2. **A UDP flow to a public server (ICE + DTLS, WAN)** — established at sign-in and held open whether or not
   a console is connected. What it is for is `[X]` (Tier 2 below).
3. **The direct console link** — the Remote Play session itself: a control channel plus a separate
   high-volume A/V+input stream, both to the console. This is what the transport, stream and input specs
   describe.

A LAN session needs tier 3 only, plus discovery. An internet session adds the cloud rendezvous of tier 1,
which tells each side the other's addresses; the session then runs peer to peer.

## Tier 1 — PSN cloud (TCP/TLS)

**This tier is documented in `ps5-cloud-session-api.md`**; the summary below is the map.

The hostnames seen during sign-in (from TLS SNI) and their roles:

- Account/identity and OAuth-style token services (`*.sonyentertainmentnetwork.com`,
  `accounts.api.playstation.com`).
- A remote-play configuration/asset host (`remoteplay.dl.playstation.net`) — also the source of
  the public router/port documentation cited in the research log.
- An account-info host (hostname contains `.km.`, path `users/me/info`), contacted on every sign-in. It
  returns account identity/region/age context. It is not a key-management service, as its name suggests.
- Push/communication and community/presence hosts (`*.np.communication.playstation.net`,
  `*.np.community.playstation.net`).
- **The remote-play session manager** (`web.np.playstation.com/api/sessionManager/v1/remotePlaySessions`):
  the cloud coordination point for a session. The client `POST`s to create/join a session (adding only
  itself, with a push-context id; it does not name the console), reads it back, and `DELETE`s its own
  membership to disconnect.

Sign-in and authentication are PSN-cloud operations, not console-local. Registration is not: the
registration key comes from a `/sess/rgst` exchange with the console and is held client-side afterwards
(`ps5-remoteplay-v1-spec.md` §2.0 for both pairing routes).

## Tier 2 — PSN signaling/relay (UDP: ICE + DTLS)

A single long-lived UDP flow to one public server ran for the entire first capture, beginning at sign-in,
before any console connection:

- **ICE connectivity checks (RFC 8445)**: continuous STUN Binding request/response pairs carrying
  `USERNAME`, `MESSAGE-INTEGRITY`, `FINGERPRINT`, `PRIORITY`, `ICE-CONTROLLING`/`ICE-CONTROLLED`,
  `USE-CANDIDATE`, and `XOR-MAPPED-ADDRESS`. The presence of the `GOOG-NETWORK-INFO` attribute
  identifies the implementation as Google's libwebrtc.
- **Candidate gathering** via a public STUN server (Google's `stun.l.google.com:19302` was
  contacted) plus the local gateway.
- **DTLS** application-data records (content-type 23) exchanged over the same 5-tuple in periodic
  bursts (~every 30 s): a keepalive on the established channel, not a media flow.

**What this flow is for is `[X]`.** It was first read as the presence/rendezvous channel by which client and
console find each other. The rendezvous as since decoded needs none of it: candidates are exchanged over the
cloud session manager's `sessionMessage` channel and the push WebSocket (`ps5-cloud-session-api.md`), and
Ripcord plays over the internet with that and an ordinary STUN lookup, no ICE or DTLS.

**A media relay is `[X]`.** A WAN capture showed a whole session going to this flow's address, on the
direct session's ports (9303, 9297) and framing, with that address in the `/sess` requests' `Host:`, and was
read as that server relaying media. That it was a relay and not the console's own public address was
assumed. A relay path is otherwise unseen: the only candidate types our signalling captures hold are `LOCAL`,
`STATIC` and `STUN`, the vendor client's own WAN session reached the console at a public address, and
Ripcord's off-network sessions are direct. Nothing has exercised a path where a direct one was impossible,
and how a client would learn a relay's address is `[X]`.

In the same capture the client sent a few `SRCH`-style probes (`ps5-local-discovery.md`) to one device on
its own network that was not the console. Why is `[X]`.

*Evidence:* `remote-connect-search-internet-pair`, `cap73`.

**A probe from the session's ports.** In a second, shorter capture the client sent a single UDP packet to
the same public address at connect time, from the source ports it then used for the direct LAN session.

**Separate NAT-type detection (classic STUN)**: independently of the flow above, the app ran a short
classic STUN (RFC 3489-style Binding Request/Response) exchange against a third-party-hosted STUN service
on startup, even when no console was contacted, triggered by opening its account/status panel. It drives
the app's "NAT status" indicator.

## Tier 3 — Direct console link (LAN)

The session in the original capture ran to the console's LAN address over two UDP ports:

- **Control** (console port 9303): the reliable-UDP framing + HTTP handshake (`/sess/rgst`, `/sess/init`,
  `/sess/ctrl`) + ongoing `RPCS` binary control frames. See `ps5-session-transport.md` and
  `ps5-v2-control-plane.md`.
- **Stream** (console port 9297 in most captures): a single multiplexed flow carrying video, audio,
  controller input, and congestion/reliability feedback, distinguished by a channel byte in a common
  per-packet header. See `ps5-av-stream.md`.

The stream port is drawn from a pool (9295-9297, seen at 9296 in one capture); see
`ps5-local-discovery.md`.

**A second, TCP-based control-channel transport exists**, and it is the normal one for a directly reachable
LAN console, whatever the console's own internet state: control on plain TCP 9295
(`ps5-local-discovery.md`). A session set up through the cloud rendezvous carries control on UDP 9303
(`ps5-session-transport.md`, "The account-route control transport"), and over the internet there is no TCP
at all (`ps5-v2-control-plane.md` §15). Both transports carry the identical `RPCS` frame format.

No console-local registration was observed in the original capture: the client already knew the console's
LAN address and already held a registration key from an earlier pairing.

### Session timeline (this capture)

Times relative to capture start (~264 s total):

| ~t (s) | Event |
|---|---|
| 0 | PSN signaling/relay channel (tier 2) comes up at sign-in; runs to end |
| 4–55 | First PSN sign-in wave (tier 1); remote-play config fetched (~55) |
| ~110 | Client restart / second sign-in wave begins |
| 149–200 | Second auth wave incl. the account-info (`.km.`) host; push/presence hosts |
| 222 | Direct console control channel (9303) opens: bootstrap + handshake |
| 225–228 | Three HTTP-over-RUDP exchanges (rgst/init/ctrl) complete |
| 233 onward | Steady 5 s `RPCS` control keepalive |
| 236 | A/V stream (9297) begins |
| 236–260 | ~24 s of live streaming (video + audio + a few controller inputs) |
| 260–263 | Teardown on the control channel |

## Discovery (mDNS / LAN presence, and UDP 9302 SRCH)

There are three discovery mechanisms:

- **mDNS / DNS-SD (UDP 5353).** The console announces itself independently of Remote Play: a hostname of
  the form `PS5-<6 hex digits>.local` (the suffix is device-specific and not reproduced), a
  `_spotify-connect._tcp.local` service advertisement, the standard `_services._dns-sd._udp.local`
  enumeration, and reverse-DNS (`in-addr.arpa`) records mapping the hostname to its LAN IP. No
  Remote-Play-specific service type is advertised.
- **UDP 9302 SRCH.** A lightweight broadcast request/response (`SRCH * HTTP/1.1` / `HTTP/1.1 200 Ok`)
  returning the console's hardware identifier, host type, user-assigned name, a `host-request-port`,
  protocol version, and firmware version. Field by field in `ps5-local-discovery.md`, which also settles
  the `host-request-port` (`997`) against the publicly documented `987`: 987 is a PS4's discovery/wake
  port, a PS5 wakes on 9302, and wake goes to the advertised port on neither.
- **The cloud console list.**
  `GET web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/clients?platform=PS5` returns the
  account's consoles with their names, `duid`s, `enabledFeatures`, and per-console remote-wake capability
  (`wakeupEnabledPowerModes`). See `ps5-cloud-session-api.md`. It is the only one of the three that works
  off-LAN and reports wake capability.

## What this changes for the plan

- **Account pairing is not a pure cloud flow.** The cloud delivers a registration seed, and the
  registration itself is still a `/sess/rgst` exchange with the console (`ps5-cloud-session-api.md`, "The
  no-PIN registration seed"; `ps5-remoteplay-v1-spec.md` §2.0.1). There is no cloud key-management step.
- **There are two control-channel transports** (Tier 3 above). Both carry the identical `RPCS` frame
  format, so the difference is in the outer framing and handshake. `/sess/rgst` was skipped entirely on
  the TCP path in both early captures that used it.
- The RUDP header's "connection ID" is not a per-session identifier (`ps5-session-transport.md`).
- Traffic-pattern analysis cannot recover the controller-input byte mapping: input goes out at a constant
  rate and size whether or not anything is pressed. Decryption did (`ps5-remoteplay-v1-spec.md` §6.3).

## Still needed

- What the tier-2 ICE/DTLS flow carries, and whether a media relay exists `[X]`.
