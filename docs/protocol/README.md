# `docs/protocol/` — Remote Play protocol specifications (independent implementation)

This directory holds Ripcord's independent specifications of the Remote Play wire protocols it targets, written
to build interoperable clients for hardware the user owns. Two consoles, treated equally: **PlayStation**
(backend Halyard, the `ps5-*` files) and **Xbox** (backend Lanyard, the `xbox-*` files). The PlayStation spec is
the more complete so far, by history, not by priority. It is engineering documentation, not a copy of any vendor
product.

## What's here

- [`IMPLEMENTATION.md`](IMPLEMENTATION.md): **start here to build.** The inputs, the build order by engine
  module, and the "make the vectors pass first" discipline.
- [`ps5-remoteplay-v1-spec.md`](ps5-remoteplay-v1-spec.md): the full v1 traffic spec: registration, session
  control, streaminfo, control-plane messages, stream key agreement and per-packet crypto, transport, A/V,
  input and FEC. Confidence-tagged; test-vector index at the top.
- [`stream_control.proto`](stream_control.proto), [`bandwidth_probe.proto`](bandwidth_probe.proto): the
  control-plane message schema, with the vendor's coined names replaced (see "What is reproduced here" for
  which names are kept).
- [`ps5-local-discovery.md`](ps5-local-discovery.md): LAN discovery, wake, the arm probe, the TCP control
  channel, and the PS4 console-family deltas.
- [`ps5-av-stream.md`](ps5-av-stream.md): the first capture's plaintext reading of the A/V packets. The v1
  spec's §6.1 and §6.3 govern where they overlap; its elementary-stream measurements are current.
- [`dualsense-hid-report.md`](dualsense-hid-report.md): the controller's own HID report, as implemented.
- [`ps5-v2-control-plane.md`](ps5-v2-control-plane.md): the v2 control plane (the GCM envelope, the rolling
  session key, RPCS) and how its stream plane differs from v1. Implemented in the Rust engine, opt-in; it
  has not streamed from Ripcord.
- [`ps5-session-transport.md`](ps5-session-transport.md): the control channel's framing and the UDP 9303
  association the account route runs it over.
- [`failure-signatures.md`](failure-signatures.md): what a client sees when it gets one protocol detail
  wrong, as symptom / cause / fix tables by protocol stage.
- [`ps5-cloud-session-api.md`](ps5-cloud-session-api.md), [`ps5-network-architecture.md`](ps5-network-architecture.md):
  the PSN cloud/account tier and WAN path. Partly current
  (the cloud API shape is accurate), partly superseded speculation, flagged in place.
- [`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md), [`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md),
  [`xbox-remoteplay-input.md`](xbox-remoteplay-input.md), [`xbox-remoteplay-control.md`](xbox-remoteplay-control.md),
  [`xbox-smartglass-lan.md`](xbox-smartglass-lan.md), [`xbox-smartglass-session.md`](xbox-smartglass-session.md),
  [`xbox-smartglass-360.md`](xbox-smartglass-360.md)
  — **the Xbox backend (Lanyard).** The landscape doc is orientation: scope, which sources may and may not be used,
  the open-question agenda, and the derivation plan. The transport doc is the first findings from our own LAN
  captures: the two-plane architecture, the cloud-mediated wake, the WebRTC REST signaling (SDP/ICE) and the
  SRTP media. The input doc is the session data channel's gamepad message, derived from our own static analysis
  (`[C]`). The three SmartGlass docs are the legacy LAN companion path, derived from our own installed copies: the
  LAN doc is discovery (cloud-free, confirmed `[W]`) and wake (derived, not honored); the session doc is the
  Xbox Live-authenticated connect phase (framing, handshake and crypto, architecture `[C]`, layouts partly `[X]`); the
  360 doc is the previous generation's companion protocol, a lineage reference derived from our own copy (all `[C]`).
  All Xbox findings are `[W]`/`[C]`/`[X]` only; nothing Xbox is `[V]` yet. The `ps5-*` files above are the
  PlayStation backend (Halyard).

## The control-plane schemes, and what "v1" means

`v1` and `v2` are our labels for the two control-plane schemes a console speaks. They name the scheme, not
a vendor application version, and they are not the `RP-Version` header:

- **`RP-Version` is a console-family value, not a scheme.** It is `1.0` on PS5 and `10.0` on PS4, and `1.0`
  appears under both schemes (it also rides the cloud `commands` payload as `protocolVer`). `RP-Version: 1.0`
  and our label `v1` are unrelated; the collision is why this section exists.
- **`v1`** — `RP-Registkey` + the console's `RP-Nonce` → a table-driven KDF → AES-128-CFB over a handful of
  small headers. There is no public-key exchange in the HTTP handshake. ECDH exists only later, inside the
  Takion stream handshake (`ecdhPublicKey`/`ecdhSignature`). Every PS4 and every PS5 speaks it; it is
  Ripcord's default.
- **`v2`** — PS5 only: an ECDH exchange in the `RP-Pubkey`/`RP-Hmac` headers, an AES-GCM envelope over the rest
  of the exchange, and a session key that rolls each session. Specified in
  [`ps5-v2-control-plane.md`](ps5-v2-control-plane.md) and implemented in the Rust engine, opt-in (the dotnet
  client asks for it under `RIPCORD_V2_HANDSHAKE`, LAN and PS5 only); it reaches the console's session reply
  but has not streamed.

Neither label covers the cloud:

- **Cloud/PSN authentication is not a `v2` feature.** It is the account path, orthogonal to which control
  plane the console speaks.
- **Cloud *play*** (streaming from a datacentre, not from your own console) is not implemented, captured or
  specified here. **[X]**

## Provenance & method

- **Where the substance came from** is stated once, in [`NOTICE`](../../NOTICE): our own copies of the vendor's
  client, analysed statically and dynamically, and our own captures of our own console and account. Each
  capture, analysis and reference is listed, dated, in
  [`../protocol-research-log.md`](../protocol-research-log.md); a spec section's `*Evidence:*` line names
  the ones it rests on. Neither is restated here.
- **Confidence tags:** **[V]** verified on a live capture, **[C]** confirmed from our binary analysis,
  **[W]** observed on the wire, **[I]** inferred, **[X]** assumed.
- **An assumption is tagged `[X]` in place**, next to the value it qualifies, and there is no central list.
  An `[X]` value is provisional: it has not been confirmed against the console. Grep the specs for `[X]`
  before relying on any specific value.
- **A claim that something works on hardware** names the capture that shows it.
- **A section with a `[C]`, `[V]` or `[W]` marker ends with an `*Evidence:*` line** naming the captures and
  analyses behind it, or sits under a section that does. Each name has a row in the research log; a claim
  whose evidence differs from the rest of its section names its own inline. Code cites the section, never a
  capture. `tools/evidence-lint/check.py` checks this in CI, and against the captures folder where it exists.
- The captures-folder research materials (the analysed binary, raw captures, decrypted samples, the working
  RE log, the reimplementation scripts, which embed extracted constants and captured secrets, and the
  vendor↔ours name mapping) live under `captures/` and are **gitignored / not distributed**.

## What is reproduced here, and what is not

- **Intended to not be reproduced:** the vendor's coined names, internal symbol names, log strings, or any
  of its code. Vendor code is cited by relative virtual address (`FUN_<rva>`) only: an address is a fact
  about a binary.
  - **Coined names are renamed.** The `.proto` files rename the vendor's *coined or arbitrary* message and
    enum names — `BIG`/`BANG` → `SESSION_REQUEST`/`SESSION_REPLY`, `SENKUSHA` → `BANDWIDTH_PROBE`,
    `XMBCOMMAND` → `SYSTEM_MENU_COMMAND`, `GKTRACE` → `TRACE`, `TAKIONPROTOCOLREQUEST` →
    `PROTOCOL_VERSION_REQUEST`, while preserving all field numbers and enum values, which are
    interoperability facts.
  - **Purely descriptive names are retained as interface labels.** Where the vendor's name for a message or
    enum constant is simply the plain-English description of its content (`CursorPayload`,
    `PacketLossPayload`, `StreamInfoPayload`, `DebugOption`, and the trace/metric constants such as
    `VIDEO_DECODE` or `AUDIO_FRAMENALUSCOMPLETE`), it is kept.
  - **Two further documented exceptions, both deliberate.** (1) `Takion` and `Senkusha` are the **vendor's own
    codenames**, retained throughout the code and this spec as protocol terminology (the naming table in
    `docs/architecture.md`, "Naming"). `Halyard`, `HalyardLegacy` and `Lanyard` are our inventions. (2) Some
    protobuf **field** names (`mtuReq`, `naluCount`, `sendDelay`, …) are most likely the vendor's own, read
    from the binary's reflection metadata. Field names never appear on the wire, so they are not interop
    facts; they have not been renamed.
  - **Three packet-level terms are our own.** The vendor has words of its own for the client's controller
    packets, its periodic receive report and the per-packet cipher position; Ripcord uses these instead, in
    the code, the specs and the `.proto` field names:

    | Ours | What it names |
    |---|---|
    | **input** packets (input state, input events) | base types 6 and 1, the client's controller packets (§6.3) |
    | **loss report** | base type 5, the client's periodic received/lost counts (§3, §8) |
    | **keystream offset** | the per-packet position that selects the GMAC window and the CTR nonce (§5.4) |
  - **No vendor *symbol* name is used anywhere**: no C++ class, function, or log string recovered from the
    binary appears in the code or this spec; those are cited by RVA only. (The control-plane cipher is named
    for what it does, not after the vendor's own class.)
- **Reproduced, deliberately: on-the-wire interoperability facts only.** These are values the console
  parses by content and that therefore cannot be changed without breaking interoperability:
  protobuf **field numbers / enum values / wire types**; JSON config **keys** (`handshakeKey`, `sessionId`,
  `streamResolutions`, `disableRPEncryption`, …); and HTTP **header names** (`RP-Auth`, `RP-Did`,
  `RP-Nonce`, `RP-OSType`, …).

## What the repository holds

An interoperability specification reproduces the values a client needs to interoperate, not vendor code. Key
material tied to a console, an account or a session is derived at runtime from the user's own registration and
is never committed. Two generic values recovered from the vendor client are committed on purpose, the v1
interoperability constants and the application's OAuth client credential; [`NOTICE`](../../NOTICE) is where
each is described and where the build switches that omit them are listed.

Nothing here is legal advice, and Ripcord makes no claim about how any law applies to it.
