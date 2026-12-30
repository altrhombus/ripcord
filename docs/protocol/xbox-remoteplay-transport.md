# Xbox Remote Play — session architecture and media transport (observed)

What first-party LAN captures of consumer Xbox Remote Play show about how a session is set up, authorized and
woken, and how its media is carried. This is the first `xbox-*` spec document; the orientation, scope and source
rules are in [`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md).

**Status.** Findings are **`[W]`** (read off our own capture) or **`[X]`** (inferred). **Nothing is `[V]`:** no
finding has been reproduced by our own client, which does not exist yet. The signaling was read this session by
in-process plaintext capture of our own installed client (method in the research log), so the SDP, ICE, REST
choreography and wake are now `[W]`; what the console *selects* from each offer, and the data-channel payload,
remain `[X]`.

Derived only from our own captures and public standards, per the independent-implementation rules. Nothing here is
legal advice, and Ripcord makes no claim about how any law applies to it.

## Two planes

A session splits into two planes that do not overlap on the wire:

- **A control / signaling plane over TLS to Microsoft `[W]`.** The client drives the whole session through a
  WebRTC REST signaling service at Microsoft (`<region>.core.gssv-play-prodxhome.xboxlive.com` — the Remote Play
  "xhome" service, reached via a regional traffic-manager CNAME), reachable off-LAN as well (these captures are
  LAN-only). It is a standard WebRTC offer/answer carried over HTTPS; its contents are below under "The signaling
  plane". This is the account path.
- **A media plane, direct peer-to-peer, not relayed `[W]`.** Once set up, media flows straight between the client
  and the console as a WebRTC media stack. In all captures both media endpoints are **local (ULA, `fd00::/8`)
  IPv6 addresses on the same `/64`**, and the stream bytes go to the peer, not to any Microsoft address: on the
  LAN the media is a direct IPv6 link, not a relay. (This is why there is no large IPv4 LAN flow; a capture
  filtered to IPv4 would miss the stream entirely.)

The heavy TCP/TLS/HTTP traffic to Microsoft and Akamai seen in a session is the Xbox app's own store, CDN and
telemetry activity (box-art images and the like), unrelated to the stream `[W]`.

*Evidence:* the three 2026-12-29 capture rows (`xbox-cap01-lan-session`, `xbox-cap02-lan-wake`,
`xbox-cap03-game-stream`) and the `xbox-frida` row in
[`../protocol-research-log.md`](../protocol-research-log.md).

## Discovery and addressing

There is no LAN discovery protocol: a console is found through the account and reached on the LAN by ICE `[W]`.

- **No client LAN probe.** The client sends no Xbox-specific broadcast or multicast to find a console. Its only
  LAN multicast is generic OS traffic (mDNS for unrelated services, NetBIOS, LLMNR, Windows' own UPnP), and it
  never mDNS-queries for the console. With the cloud unreachable the app shows no consoles; there is no LAN
  fallback.
- **Enumeration is cloud-side** (`xccs.xboxlive.com`, the console list), not LAN-side.
- **The console's LAN address comes from the cloud SDP.** Its LAN IPv4 and IPv6-ULA addresses arrive as ICE
  `host` candidates in its SDP answer; the client gathers a server-reflexive candidate from a Microsoft STUN
  server, then ICE connectivity checks validate the direct LAN path. So even the LAN path is bootstrapped by
  cloud-provided addresses.
- **The console self-advertises over mDNS** `_xboxda._tcp.local` (Xbox Device Association), and nothing else: one
  SRV to `<console>.local:5000` (TCP) plus a TXT record of `fn` (friendly name), `md` (model, e.g. `XboxSeriesX`),
  `vs` (OS build) and `id` (an 8-byte device id). It probes then announces when it comes online. The TXT alone is
  enough to list and identify a console on the LAN without the cloud. But **nothing connected to port 5000 in any
  capture**, so what that service speaks was not on our wire. That `_xboxda`
  service is the Xbox companion (SmartGlass) path, derivable from our own installed copy with no third-party
  description: [`xbox-smartglass-lan.md`](xbox-smartglass-lan.md) derives its discovery and wake (UDP 5050) from the
  companion app's own core, and its connect phase is the next target `[X]`.

*Evidence:* the `xbox-cap01-lan-session`, `xbox-cap02-lan-wake` and `xbox-frida` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

## Wake

A resting console is woken without any packet to it on the LAN:

- **No Wake-on-LAN magic packet and no Xbox-specific LAN broadcast precede the wake `[W]`.** (The only early
  broadcasts are unrelated background apps.)
- **The wake is a cloud REST call `[W]`.** Creating the session — `POST /v5/sessions/home/play` to the signaling
  service — is itself what wakes a resting console; there is no separate wake message. The call carries an XSTS
  authorization bearer token, an `MS-CV` correlation vector, and an `X-MS-Device-Info` header / JSON body
  describing the client (app id `Microsoft.GamingApp`, an SDK version, and the client machine's make / model /
  OS). The console then boots from rest (~20 s) and the session proceeds as a normal connect.

*Evidence:* the `xbox-cap02-lan-wake` and `xbox-frida` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

## The signaling plane

Standard WebRTC offer/answer, carried over an HTTPS REST API, with the client as the offerer `[W]`.

- **REST shape `[W]`.** All on `<region>.core.gssv-play-prodxhome.xboxlive.com`, under `/v5/sessions/home/`:
  - `POST …/play` — create the session (wakes the console; see "Wake"). Returns a session id.
  - `GET …/{id}/state`, `GET …/{id}/configuration` — poll the session up.
  - `POST …/{id}/sdp`, `GET …/{id}/sdp` — the SDP offer/answer, exchanged by polling: the client POSTs its
    offer, then GETs the console's answer.
  - `POST …/{id}/ice`, `GET …/{id}/ice` — trickle ICE, each candidate a JSON object
    (`{"candidate":"a=candidate:…","messageType":"iceCandidate","sdpMLineIndex":…,"sdpMid":…}`), ending with an
    `a=end-of-candidates` entry.
  - `DELETE …/{id}` — tear the session down.
- **Roles `[W]`.** The client offers `a=setup:actpass` and is `recvonly` on media; the console answers
  `a=setup:passive` (so the console is the DTLS server) and is `sendonly`. The client is the WebRTC offerer.
- **One BUNDLE, four m-lines `[W]`,** all `rtcp-mux` + `rtcp-rsize`, grouped `a=group:BUNDLE 0 1 2 3`:
  - `mid:0` audio, `recvonly` — console → client program audio.
  - `mid:1` video, `recvonly` — console → client video.
  - `mid:2` `application UDP/DTLS/SCTP webrtc-datachannel`, `a=sctp-port:5000` — the control / input channel. It
    carries several labelled data channels: the binary input channel ([`xbox-remoteplay-input.md`](xbox-remoteplay-input.md))
    and a JSON message channel ([`xbox-remoteplay-control.md`](xbox-remoteplay-control.md)).
  - `mid:3` audio, `sendonly` — client → console audio (microphone / chat).
- **ICE and keying `[W]`.** `renomination`; both media sections carry `ice-ufrag` / `ice-pwd` and a `sha-256`
  DTLS `fingerprint`. Candidates are `host` (LAN IPv4 and IPv6), `srflx` (STUN server-reflexive) and `tcp`
  (`tcptype passive`).

*Evidence:* the `xbox-frida` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).

## The media plane

A standard WebRTC media stack, observed end to end on the wire:

- **ICE / STUN `[W]`.** Connectivity is set up with STUN: a binding to a Microsoft STUN server (a server-reflexive
  candidate) plus direct STUN connectivity checks between the two LAN ULA addresses.
- **DTLS, then SRTP/SRTCP `[W]`.** A DTLS handshake precedes the media, and the SRTP keys come from it
  (DTLS-SRTP): the SDP media sections are `UDP/TLS/RTP/SAVPF` with a `sha-256` fingerprint, which is exactly
  DTLS-SRTP keying. The exact SRTP crypto profile is not yet confirmed against our own media `[X]`.
- **Transport `[W]`.** UDP over local ULA IPv6. All of the media (RTP and RTCP, and every stream) multiplexes onto
  **one dynamically-chosen UDP port** — i.e. `rtcp-mux` plus BUNDLE.
- **RTP stream structure `[W]`.** The RTP header is in the clear under SRTP, so the stream layout is readable
  without keys. A game session carries these RTP streams, each its own SSRC:

  | Stream | Payload type | Shape |
  |---|---|---|
  | Video | 96 (H.264) | the bulk: near-MTU packets (≥1200 B), ~134k packets in a 133 s session |
  | Audio | 111 (Opus) | Opus 48 kHz stereo |
  | Video RTX | 97 | retransmission of the video stream (`rtx/90000`, `apt=96`) |

- **Bitrate `[W]`.** ~9.4 Mbps sustained for a game; far lower for a static dashboard/home screen.
- **Codecs `[W]` (from the SDP offer).** Video is **H.264** only — the client offers Main and (Constrained)
  Baseline at level 4.2 (`profile-level-id` `4d002a` / `42e02a` / `42002a`), each in packetization modes 0 and 1,
  each paired with an RTX payload type, plus `red` / `ulpfec` / `flexfec-03` forward error correction. No HEVC or
  AV1 is offered by this client version. Audio is **Opus** (stereo, in-band FEC) with `red` and `telephone-event`.
  Feedback is `transport-cc`, `goog-remb`, `ccm fir`, `nack` / `nack pli`. Negotiated picture size reaches
  2560×1440 at 60 fps (`imageattr`).

*Evidence:* the `xbox-cap01-lan-session`, `xbox-cap03-game-stream` and `xbox-frida` rows (2026-12-29)
in [`../protocol-research-log.md`](../protocol-research-log.md).

## What this means for Lanyard

- **It is open standards.** ICE/STUN, DTLS-SRTP, SRTP/SRTCP and the WebRTC offer/answer are IETF RFCs, `MS-SRTP`
  is a Microsoft Open Specification, and H.264/Opus are standard. A Lanyard backend is in effect a **WebRTC
  receiver** speaking this REST signaling — buildable from public references plus these captures, no third-party
  implementation consulted.
- **A session is authorized by Xbox Live, not a protocol secret.** It is created with a channel-bound XSTS bearer
  token the client already holds; a MITM cannot stand in (so the signaling was read in-process, not by proxy). A
  Lanyard client needs the Xbox Live sign-in / XSTS flow to reach the service at all.
- **No LAN discovery to build:** a console is enumerated via the account and reached by ICE, so Lanyard needs the
  cloud path even for a same-LAN session.
- **The remaining unknowns are narrow:** the data-channel (`mid:2`) payload, what the console selects from each
  offer, and confirming DTLS-SRTP keying from our own media.

## Still open

Each `[X]`, and tracked against the open-question list in [`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md):

- The `mid:2` SCTP data channel's payload: the gamepad input message
  ([`xbox-remoteplay-input.md`](xbox-remoteplay-input.md) `[C]`) and the message channel's `(route, JSON)` control
  model ([`xbox-remoteplay-control.md`](xbox-remoteplay-control.md) `[C]`) are derived; the input channel's
  batched/queued framing and message-type tag, and the control messages' on-wire serialization and per-route
  payloads, are still open.
- What the console selects from the offer (its answer SDP), and whether later client versions offer HEVC/AV1.
- Cloud-independent LAN presence exists via the SmartGlass UDP 5050 probe (`xbox-smartglass-lan.md`); whether the
  console's `_xboxda` mDNS advertisement is a second, passive route to the same is still open.
- Confirming DTLS-SRTP keying against our own media, and the exact SRTP crypto profile.
- How the ULA addresses are assigned (router-advertised prefix, or a Microsoft IPv6 transition mechanism — a
  single Teredo frame appears in each capture, unexplained).
