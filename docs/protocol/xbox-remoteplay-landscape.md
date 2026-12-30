# Xbox Remote Play (Lanyard) — landscape and derivation plan

The starting point for Ripcord's Xbox backend, codename **Lanyard** (ours, provisional; see the naming table
in `docs/architecture.md`). This is **research-stage orientation, not a specification.** The first LAN captures
were taken 2026-12-29; what they show is written up in
[`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md) (observed, `[W]`/`[X]`). This document stays the
plan and the open-question agenda; every statement in it about the Remote Play wire protocol is still `[X]`
(assumed) until our own evidence establishes it. The PlayStation specification
(`ps5-remoteplay-v1-spec.md` and siblings) shows what a finished Lanyard spec will look like.

Nothing here is legal advice, and Ripcord makes no claim about how any law applies to it.

## Scope

- **In scope: consumer Xbox Remote Play.** A user's own Xbox console streams to a client the user controls
  (the Xbox app on Windows/mobile, or a browser), on the LAN and over the internet. This is the direct analog
  of PlayStation Remote Play and the only Lanyard target.
- **Out of scope: Xbox Cloud Gaming (xCloud) / Xbox Game Streaming.** The game runs on a Microsoft Azure
  datacenter instance, not on hardware the user owns. This mirrors the roadmap's existing exclusion of PS Plus
  cloud streaming ("a hosted instance and not your own console"), and it is likely a different protocol.
- **Adjacent, not the target: the GDK dev-kit path.** The published developer docs mostly describe streaming
  from an Xbox *development kit* (IP Connect / Remote Connect via the Content Test Application). It is a useful
  public reference for shape and vocabulary, but a dev kit is not a retail console and its protocol may differ;
  anything learned there is corroboration, never a substitute for a capture of the consumer path.

## What we may use, and what we may not

The independent-implementation discipline in `CONTRIBUTING.md` and `CLAUDE.md` applies in full. Lanyard is a
**from-scratch, independent** implementation, derived first and confirmed second, from only these sources:

1. **Our own captures** of our own console and account on our own network.
2. **Static and dynamic analysis of our own installed copy** of the vendor's Xbox app / client.
3. **Public references.** For Xbox these are richer than for PlayStation, because Microsoft publishes part of
   the relevant substrate itself:
   - **Microsoft Open Specifications** (the same category as an RFC): `MS-RDPEUDP` and `MS-RDPEUDP2` (UDP
     transport), `MS-RDPEMT` (multitransport), `MS-SRTP`, `MS-CDP` (Connected Devices Platform). These are
     Microsoft's own published documents and may be read and cited freely.
   - **GDK game-streaming documentation** on Microsoft Learn: the Remote Play vs. Game Streaming split, the
     dev-kit setup, and the stream-configuration surface.

**Off-limits, the same way another console vendor's implementations are:** every third-party reimplementation
or reverse-engineering of these protocols. This explicitly includes the OpenXbox projects
(`xbox-smartglass-*`, the Nano libraries) and their protocol write-ups, Greenlight, and xbox-xcloud-player. We
do not open, quote, port, or derive constants, byte layouts or naming from any of them. An audit that reads one
to compare against ours is allowed and produces a findings report in the captures folder only; it never supplies
a fact we lack.

### The laundered-provenance risk is sharper here than for PlayStation

A model's training data contains the off-limits community work above, often in detail. "Fluent, confident
specificity about the Xbox wire format" (a transport name, a port, a packet layout, a handshake step) is what
recall of that work looks like, and it must be treated as recall, not fact. Two consequences, binding on anyone
(human or model) writing Lanyard material:

- **Do not write a wire-level claim about Remote Play from general knowledge.** If a value cannot be traced to
  one of our own captures, our own analysis, or a Microsoft Open Specification, it is `[X]` and must be derived,
  not asserted.
- **Reading a Microsoft Open Specification is allowed; mapping it onto Remote Play is not, until our capture
  shows the mapping.** That Remote Play rides on `MS-RDPEUDP`, uses a particular port, or negotiates a
  particular way are all community findings. We may confirm such a thing from our own capture and *then* cross-
  check the published spec; we never start from the claim.

## What the public record already establishes

These are citable facts from Microsoft's own documentation. None of them pins a consumer wire format; they set
scope and vocabulary.

- **Two distinct features.** With Xbox Remote Play the game runs on the user's own console and the client
  connects to it; with Xbox Game Streaming (xCloud) the game runs in an Azure datacenter. (GDK: "Introduction
  to game streaming"; "Xbox Game Streaming vs. Xbox Remote Play".)
- **An account-mediated, not-necessarily-local path exists.** The developer "Remote Connect" flow finds the
  target through the signed-in account with no IP address entered, and does not require both devices on the same
  network. The consumer feature is likewise usable away from home. So Lanyard will have a LAN path *and* an
  account/relay path, as Halyard does. The exact consumer discovery, wake and rendezvous mechanisms are `[X]`.
- **The dev-kit direct path uses TCP and UDP 9002** and exposes stream-configuration keys
  (`maxBitrate`, `minBitrate`, `maxResolution`, `minResolution`, `allowDirectCapture`). (GDK: "Setting up your
  Xbox Development Kit for streaming".) This is a **dev-kit** datum; whether any of it carries to a retail
  console, including the port, is `[X]`.
- **Protocol-version negotiation exists.** The dev-kit service selects a streaming protocol version
  automatically from the client's connection request unless one is forced. (GDK: dev-kit troubleshooting.) A
  version axis therefore exists; its values and meaning for consumer Remote Play are `[X]`.

## Open questions (the research agenda)

Every item is `[X]` and is to be answered by our own capture of the consumer path first, then cross-checked
against a Microsoft Open Specification where one plausibly applies. Ordered roughly by protocol stage, mirroring
how the PlayStation spec was built.

1. **Discovery and presence.** How a client finds a console on the LAN (broadcast/mDNS/other), what it
   advertises, and how account-side discovery enumerates a user's consoles. `[X]`
2. **Wake.** Whether and how a resting console is woken on the LAN and through the account path. `[X]`
3. **Pairing / authorization.** How a client is authorized to a console and a user: credentials, any PIN or
   code, what persists, and whether it is account-issued (as Halyard's account route turned out to be) or
   locally negotiated. `[X]`
4. **Transport.** The session transport: UDP or TCP, reliability, framing, ports. Whether it corresponds to a
   published Microsoft Open Specification (`MS-RDPEUDP`/`MS-RDPEUDP2`/`MS-RDPEMT`) is to be read off our capture
   and only then matched to the document. `[X]`
5. **Session setup and control channel.** The handshake that brings a session up, the control-message
   vocabulary, and how configuration (resolution, bitrate, codec) is requested. `[X]`
6. **Crypto.** Key agreement and per-packet authentication/encryption. `MS-SRTP` is a candidate public
   reference for the media leg only if our capture shows SRTP; not assumed. `[X]`
7. **Media.** Video and audio codecs, packetization, and any forward error correction. The dev-kit
   stream-config keys suggest H.26x video with a resolution/bitrate ladder, but the consumer codecs and
   container are `[X]`.
8. **Input.** The controller-input and feedback channel. `[X]`

## Derivation plan

Capture-first, one stage at a time, each confirmed before the next, as Halyard was built. Hardware work is
batched: these are checklist items for the owner to run, not steps to run unattended.

**Progress (2026-12-29).** Phase 0 is done for capture (three LAN captures plus an in-process signaling capture;
the vendor client is not yet obtained for static analysis). The signaling plane is now read, so the wake
(question 2), session setup (question 5), media codecs and keying shape (questions 6–7) and the transport split
(question 4) are written up in [`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md): Xbox Remote Play is
WebRTC (SDP offer/answer over an HTTPS REST signaling service, H.264/Opus, DTLS-SRTP, ICE). Reading it needed
in-process capture rather than a proxy, because the XSTS token is channel-bound; the method is in the research log.
LAN discovery (question 1) is also characterized: there is none for Remote Play, a console is enumerated via the
account and reached by ICE candidates from the cloud SDP (see the transport doc). Still open:
pairing/authorization (question 3) and the input / data-channel payload (question 8).

- **Phase 0 — evidence base.** Stand up capture of our own console and the vendor app on our own network
  (Wireshark/tshark for the wire; the leak guard and redaction placeholders apply from the first capture, per
  `docs/README.md`). Record each capture, analysis and reference in `docs/protocol-research-log.md` as it is
  taken. Obtain and checksum our own copy of the vendor client for static/dynamic analysis, kept in the
  captures folder.
- **Phase 1 — discovery and wake.** Settle questions 1 and 2 from LAN captures.
- **Phase 2 — pairing/authorization.** Settle question 3; decide the seam shape (interface + stub) for it.
- **Phase 3 — transport and control.** Settle questions 4 and 5; this is where a Microsoft Open Specification
  is most likely to match and shorten the work, if our capture confirms it applies.
- **Phase 4 — crypto, media, input.** Settle questions 6 to 8, the stream itself.

Each derivation that produces a finding gets a confidence marker (`[X]`/`[C]`/`[V]`/`[W]`) and an `*Evidence:*`
line, and graduates from this landscape doc into a proper `xbox-*` spec file alongside the PlayStation ones.
New derivations and sequencing are written in the Rust engine (`engine/`), the reference implementation, exactly
as for Halyard.

## Naming

- **Lanyard** is ours, for the Xbox backend as a whole; `ConsolePlatform.Lanyard` already reserves it.
- The PlayStation `v1`/`v2` control-plane labels are **PlayStation-specific** and do not carry over. Xbox
  control-plane schemes, when we find them, get their own neutral labels.
- Name vendor internals for what they do; cite a vendor binary by relative virtual address (`FUN_<rva>`), never
  by a recovered symbol, class, or log string.
- Required on-wire values (any header names, tags, JSON keys the console parses by content) stay verbatim once a
  capture establishes them, and are the only vendor-coined strings that may appear.

*Evidence:* the public-reference rows dated 2026-12-24 in `docs/protocol-research-log.md` (the GDK
game-streaming documentation; the Microsoft Open Specifications). No capture or binary analysis has fed this
document yet; it carries no `[C]`/`[V]/[W]` claim.
