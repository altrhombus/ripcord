# engine — the Rust protocol engine

The protocol engine the first-class clients run. Why it exists, what it covers and in what order are in
[`docs/engine-plan.md`](../docs/engine-plan.md). This file is the reference: the tree, the
build, where the engine follows .NET and where it follows C, the client ABI, and the headline
measurements. The dated measurement runs are in [`BRINGUP.md`](BRINGUP.md). What is still open is in
[`ROADMAP.md`](../ROADMAP.md).

**Status: Phase 2, through the connect sequence.** In `ripcord-proto`:
- the stream plane (framing, the stream key schedule, packet crypto, FEC, the demuxer);
- the crypto and Halyard derivations;
- key agreement behind the `Ecdh` trait, with RustCrypto and CryptoKit backends;
- Takion: framing, the control protobuf codec, the sealer, the session negotiator and a sans-IO
  connection;
- discovery (SRCH), wake and the arm probe;
- the /sess control plane: registration on both routes and the pairing record, /sess/init and /sess/ctrl
  with their encrypted fields, the launch spec, and the binary control channel as a sans-IO session;
- STUN, the candidates, the 9303 association and the rendezvous control plane over it;
- controller input;
- the connect sequence and the running session (`connect::Session`), LAN and rendezvous, from the arm
  probe to video, with scripted consoles for both routes;
- the v2 control plane, opt-in and on the LAN only, which has met a console and has never streamed (see
  [The v2 control plane](#the-v2-control-plane)).

`ripcord-net` runs that session on `std::net` sockets on the caller's thread. `ripcord-ffi` exports it as
the client ABI (`ripcord_client_*`), which Swift and .NET both drive end to end. The engine is ported from
`ports/libripcord/` and cross-checked against the .NET code, which won where the two differed unless the
reasons below say otherwise.

- It is the project's reference implementation since 2026-11-30
  ([`docs/engine-plan.md`](../docs/engine-plan.md), "The reference implementation").
- It first ran against a console on 2026-09-26, and the Mac has run on it since that day (Phase 3's relink).
- The dotnet client runs on it for discovery, wake, pairing and sessions
  (`clients/windows/src/Ripcord.Protocol.Halyard.Native`): on x64 hardware since 2026-12-16, and as the
  app's only engine since 2026-12-21.

## Layout

| Path | What it is | `unsafe` |
|---|---|---|
| `ripcord-proto/` | The protocol as sans-IO state machines. No sockets, no clock, no threads | forbidden |
| `ripcord-ffi/` | The C ABI: every export. Its `build.rs` generates `ripcord.h` (cbindgen) and `NativeMethods.g.cs` (csbindgen) into `target/include/` | the only crate that uses it |
| `ripcord-kat/` | Runs the `.kat` files `protocol-lab vectors` generates, unchanged | forbidden |
| `ripcord-protocol-lab/` | The harness, binary `protocol-lab`, on Windows, macOS and Linux. `vectors [--out <dir>]` writes the nine `.kat` files (LF) from this engine's derivations, and is their only writer (the C core reads eight; `v2-control.kat` is the engine's); the LAN commands drive a console over `ripcord-net` ([below](#the-labs-lan-commands)) | forbidden |
| `ripcord-net/` | The I/O driver: runs `connect::Session` on `std::net` sockets (plus `socket2` for the receive buffer), on the caller's thread, with the C client's threading contract | forbidden |
| `ripcord-diff/` | Differential tests: builds the C core from `ports/libripcord/` with the `cc` crate and runs it beside the Rust engine on generated inputs | in its wrappers only: test tooling, never linked into a host |
| `ripcord-lanyard/` | The Lanyard (Xbox) SmartGlass lab, binary `lanyard-lab`: LAN discovery and wake, and the connect builder (record crypto behind a seam). A separate backend, not the PlayStation engine | forbidden |
| `hosts/dotnet/` | The .NET harness: the engine through its generated C# bindings (a layout check, the demuxer and a loopback session through callbacks, the platform's key agreement against the vectors) and the per-packet benchmark | — |
| `deny.toml` | The dependency policy `cargo deny check` enforces | — |

**Test features.** `ripcord-ffi`'s `test-support` feature adds `ripcord_kat_run` (a vector file through any
`Ecdh` backend) and the scripted consoles (the 9303 one, the LAN one on loopback, and a console's discovery
port on loopback, `ripcord_loopback_discovery_console_*`), for host test suites. `ripcord-proto`'s `scripted-console` feature
exposes the console to other crates. Neither belongs in a shipping engine.

**Key agreement.** A host supplies its platform's key agreement through `RipcordEcdhBackend`. The Mac's is
`clients/apple/RipcordKit/Engine/CryptoKitEngineECDH.swift`.

**Generated bindings.** They are never committed and nobody edits them. Change `ripcord-ffi/src/lib.rs`, and
the next `cargo build` rewrites both.

**Fuzzing and Miri.** `fuzz/` holds the cargo-fuzz targets, one per surface as `ports/libripcord/tests/fuzz` has
them, plus two more. `connect` drives the whole connect machine with arbitrary host events; the C core
cannot be fuzzed that way, since it owns its sockets. `derive` feeds the crypto and Halyard derivations
arbitrary peer points, registration contexts, selectors and counters, and checks that each inverse pair
round-trips. `fuzz/` is its own workspace and needs nightly:

```sh
cargo +nightly fuzz run connect -- -max_total_time=60      # from engine/fuzz
RUSTFLAGS='--cfg sha2_backend="soft" --cfg aes_backend="soft"' cargo +nightly miri test -p ripcord-ffi --lib
```

`.github/workflows/engine-nightly.yml` runs both daily, each target for five minutes with a corpus kept
between runs. Miri runs against RustCrypto's portable backends: its aliasing model rejects the pointer use
inside their hardware intrinsics, which is theirs. The engine's own `unsafe` is all in `ripcord-ffi`, and
passes. `demux::tests::random_packets_never_panic` stays as a stable-Rust sweep in the ordinary tests.

**The interop constants are generated, never copied.** `ripcord-proto/build.rs` reads the one committed
bundle and writes a Rust module into `OUT_DIR`, with `gen_constants.py`'s checks. `ripcord-diff` builds
the C core's copy the way the C core does, with `gen_constants.py` itself. The bundle lives here, in
`data/halyard-v1-constants.json`. `Client-Type` is its `clientType`, read the same way at build time;
`BundledInteropConstantsTests.ClientType_HasNoHomeOutsideTheBundle` checks that no other committed file
carries the value, the C core's checked copy aside.

**An engine without them is one feature.** `interop-constants`, on by default in `ripcord-proto`,
`ripcord-net` and `ripcord-ffi`, is what reads the bundle. Built with `--no-default-features`:

- `build.rs` does not open the bundle and every table is `None`;
- the derivations report their family absent, as they already did for a bundle without PS4;
- a connect ends before reaching the console, with a log line saying why;
- `ripcord_interop_constants_bundled()` returns false.

This is the counterpart of .NET's `-p:BundleInteropConstants=false` (`NOTICE`), and the Mac build's
`RIPCORD_BUNDLE_INTEROP_CONSTANTS = NO` selects it. On 2026-09-27 the release library built both ways was
searched for the tables' bytes: all four were in the default build and none in the other. The test that
proves it runs by name, since every other test needs the constants:
`cargo test -p ripcord-proto --no-default-features --lib bundle_tests`.

## Building and testing

A stable Rust toolchain (`rustup`), and the .NET 10 SDK for the harness. From the repository root:

```sh
# The known-answer vectors, written by this engine (never committed)
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors

cd engine
cargo test --workspace --release      # unit tests, every vector file, and the differential runs against C
cargo clippy --workspace --all-targets -- -D warnings
cargo deny check
cargo run --release --example packet_bench -p ripcord-proto

# The engine from .NET: layout check, demux callbacks, a loopback session, bench
dotnet run -c Release --project hosts/dotnet/Ripcord.Engine.Harness
```

`ripcord-diff` needs Python 3 and a C compiler as well. Without the vectors, each vector test prints
`SKIP` and passes, like the .NET suite's capture-backed tests. `cargo run -p ripcord-kat` fails instead,
because running it without vectors is a mistake.

**Capture-backed tests.** A few `ripcord-proto` tests check a derivation against our own captured ground
truth, which is private and never committed (the v2 control keys and envelopes, the v2 stream keys, and v2
A/V packets, from `v2_control_key_vectors.json`). They look for the captures folder in `RIPCORD_CAPTURES`,
then at `docs/protocol/captures` (a junction in the main checkout; a worktree has none), and print `SKIP` and
pass without it:

```sh
RIPCORD_CAPTURES=/path/to/captures cargo test -p ripcord-proto --all-features captured -- --nocapture
```

The Mac lab (`clients/apple`) builds this engine itself: RipcordKit's "Build the Rust engine" phase
runs cargo, and `ripcord-lab bench` times the engine's per-packet crypto from Swift.

### The lab's LAN commands

`protocol-lab` drives a console on the LAN with this engine, the same on every desktop OS. It follows the
Mac's `ripcord-lab` (its commands, its discovery and wake behaviour, its pairing file) and the dotnet
`ProtocolLab`'s output rules. `protocol-lab <command> --help` has each command's options.

```sh
cd engine
cargo run --release -p ripcord-protocol-lab -- discover [host...]          # SRCH; awake or resting
cargo run --release -p ripcord-protocol-lab -- pair <host> <PIN> <account-id>
cargo run --release -p ripcord-protocol-lab -- consoles                    # and: forget <host>
cargo run --release -p ripcord-protocol-lab -- wake <host>
cargo run --release -p ripcord-protocol-lab -- connect <host> --seconds 20 # or --frames N
```

- **Redacted by default.** Names, addresses, host ids, account ids, MACs and keys print as the placeholders
  in [`docs/README.md`](../docs/README.md) ("Redaction placeholders"), by the dotnet and Mac redactor's rules
  and from the leak guard's denylist when one is found. `--show-identifiers` prints them raw. The
  registration key, the RP-Key and the passcodes are never printed at all, with or without it.
- **Pairings** are kept in `pairings.json` under `Ripcord/lab` in the platform's settings directory, in the
  Mac lab's format, so on a Mac the two labs share them. `--store <dir>` or `RIPCORD_LAB_DIR` moves it. On
  Windows the secrets are sealed with DPAPI for the current user, reached through the in-box Windows
  PowerShell since the lab forbids `unsafe`; if that fails, nothing is saved. Elsewhere the file is owner-only
  (0600). The C core's legacy `pairing.txt` is not imported (the Mac lab does that).
- **`connect`** wakes a resting console first, runs the LAN sequence to the stream, counts frames without
  decoding them, prints a stats line a second, then sends the goodbye and a summary: first-picture time,
  frames, loss and round trip. A locked console's passcode comes from `--passcode`, `RIPCORD_CONSOLE_PASSCODE`
  or the terminal.
- **Out of scope:** the account (cloud) commands, since the engine has no cloud tier yet.
- **Tested on loopback only** (`tests/lan.rs`, against `ripcord-net`'s scripted console); not yet on
  hardware.

### On Windows, for the figure the gate still needs

Phase 1 wants the per-packet cost on Windows x64 and ARM64, where the C core was never measured. On
each machine, with `rustup` and the .NET 10 SDK installed:

```sh
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors
cd engine && cargo test --workspace --release
dotnet run -c Release --project hosts/dotnet/Ripcord.Engine.Harness
```

The harness prints the Rust engine's figure (the managed engine it once ran beside is removed). One x64 run is
recorded under [Measurements](#measurements); no ARM64 run is recorded.

## Where the engine follows .NET and where it follows C

The C core is a port of the .NET code, and the two differ in places. For each difference the engine
follows .NET, unless C is strictly safer or .NET is wrong. The tables below list every choice, by area.
They date from 2026-09-26, when .NET was still the reference; the .NET they describe is the managed
engine, which the app no longer runs (2026-12-21).

### Takion

A side-by-side read found 27 differences.

| Topic | Rust follows | Why |
|---|---|---|
| Local verification tag | .NET: the host's CSPRNG | C uses a clock tick |
| INIT_ACK checks | .NET: our tag, base type 0, length at least 52 | C checks neither tag nor base type |
| DATA that proves establishment | C: processed | .NET discards it and waits for the peer to retransmit |
| Tag check and GMAC verification after the handshake | C | Defences .NET lacks. Verification starts in counting mode |
| Incoming SACK length | .NET: at least 16 | |
| SACK clearing across a TSN wrap | C: a full serial-number scan | .NET's sorted-key scan leaves pre-wrap chunks unacknowledged forever (roadmap) |
| RTT | .NET: seeded, then EWMA alpha 0.125, Karn's rule | The stats need it; C has none |
| Retransmission | C: each chunk once it is 300 ms old | .NET resends everything on every tick |
| In-flight chunks and message size | .NET: unbounded, except a 64 KB message cap | C's 32 and 2048 are console memory limits |
| Reassembly | .NET: per channel | C's single slot rests on a premise its own header contradicts |
| Curve for an unvalidated version | .NET: an error | C falls back to P-256, which .NET removed as a guess |
| SESSION_REPLY checks | C: version, required fields, signature length, curve | .NET does not check `versionAccepted` (roadmap) |
| Session key | .NET: the caller's, with the observed literal as the default | |

Sequencing that belongs to the connect sequence, such as version negotiation and its timeouts, is decided
in that layer.

### Discovery, wake and /sess

A side-by-side read found 26 differences.

| Topic | Rust follows | Why |
|---|---|---|
| Wake credential sign | C: signed 32-bit decimal | C cites a PS4 capture with a negative credential. .NET wrote it unsigned until it was fixed |
| Wake credential input | .NET's tolerance, refusing instead of throwing | |
| SRCH awake test | an exact `200` token with the CR stripped | .NET misses a bare `200\r`; C prefix-matches `2000` |
| SRCH fields | .NET: host-request-port read, no truncation | Non-ASCII host names are kept as lossy UTF-8 |
| /sess/init Host and version header | .NET's padded Host and `Rp-Version`, with C's LAN forms as options | The console accepted either form |
| A bad or missing RP-Nonce | C: a hard failure | .NET carries on unauthenticated and would send the launch spec in plaintext (roadmap) |
| /sess response parsing | C's digit rules; .NET's last-wins for repeated headers | .NET waits forever on a malformed status and throws on a negative length |
| RP-OSType and device id | the caller's | The engine runs on any OS; a non-Windows host should send 10.0 |
| Pairing record | .NET: trimmed fields, last wins, a non-hex key taken as ASCII | C had two bugs here, now fixed |
| Np-AccountId | .NET: whitespace and `+` allowed, overflow falls back to UTF-8 | An empty id is refused, as in C |
| Login passcode | C: at most 32 digits, refused rather than thrown | |
| Control-frame length | C: overflow guarded, and the resynchronisation C's hardware runs needed | .NET's int cast can stall or throw |
| Control frame types | .NET's fuller list | |

Launch-spec MTU and RTT clamping, and the RP-Nonce and launch-spec order of the connect sequence, belong to
the connect sequence.

### STUN, 9303 and the rendezvous route

The 9303 association matches rule for rule in the two references, and `dgram-transport.kat` holds both
to it byte for byte, so the association has no row here. The differences are in what surrounds it.

| Topic | Rust follows | Why |
|---|---|---|
| STUN parser | `StunMessage`, which C ports: XOR-MAPPED (both codes) before MAPPED, IPv4 and IPv6, keeping what was found before an overrun | .NET's production path, `StunReflexiveAddress`, reads XOR-mapped IPv4 only. The lenient parser is a superset of it, and an IPv6 mapping is never offered (`Address::ipv4`) |
| STUN timing | 3 attempts of 500 ms per server, a fresh id each time, as `StunClient` and C do | `StunReflexiveAddress` makes one 3 s attempt per server; a host that wants that passes it |
| STUN socket | the host's choice: the gatherer never names a socket | C asks on the socket that will carry the traffic, .NET on a throwaway socket it binds again later |
| RFC 3489 16-byte ids | not carried | C keeps them for a port; no Halyard route uses them |
| Candidate addresses | C: strict dotted-quad IPv4 | .NET's `IPAddress.TryParse` accepts IPv6, short and octal forms, and then maps the address to IPv4 |
| Candidate fallback | C: the choice is always an index, and the caller applies consoleHost:9303 when it does not parse | .NET's transport and its ACCEPT can pick different candidates when none parses (roadmap) |
| Inbound bound | C: 16 KB, and a chunk that would overflow it is left unacked so the peer resends | .NET buffers without limit |
| An oversized payload or cookie echo | C: a status or an `Unhandled` event | .NET throws out of `Send` or `OnDatagram` |
| A close arriving with data | C: latched | .NET's `ReceiveBytesAsync` loses it |
| /sess response wait | .NET: each stage's own 30 s | C waits 5 s from the start of each response. The overall deadline belongs to the connect sequence |
| Keep-alive after 30 s of silence | C: the channel keeps running | .NET's loop ends silently when a read times out (roadmap) |
| PROBE_REPORT slots | .NET: the measured MTU and RTT, RTT clamped to 0–1000 ms | C sends a fixed 1454 and the version exchange's RTT. Which slot the console reads is `[X]`: .NET found real values, all 500 and all 0 indistinguishable over three sessions |
| Opener's request word | both: 0x40, [X] | In no capture; the vendor client sends a small growing counter. The two references and the vectors change together |

Sign-in policy (re-prompting on silence, a stored passcode, what an accepted passcode without a
SESSION_ID means) and peer filtering belong to the connect sequence, not to this layer.

### The connect sequence

`connect::Session` is the C client's sequence (`halyard_client.c`) as a sans-IO machine. Where C and
.NET differ, these are the choices.

| Topic | Rust follows | Why |
|---|---|---|
| Control-plane deadline | .NET: 20 s on the LAN and 60 s on rendezvous, over the arm probe, both TCP connects and /sess | C has no overall deadline, cannot cancel the LAN open, and times each /sess response from the start |
| Stream bring-up | .NET: one 35 s box from the Takion handshake to STREAM_INFO's ack | C gives SESSION_REPLY 5 s and STREAM_INFO 10 s, and no box around the handshake |
| PROTOCOL_VERSION_ACK on the stream | C: 5 s, then fall back to the offered version | .NET fails. C's path has run on hardware, but no console has been seen to withhold the version, so the fallback itself is `[X]` |
| SESSION_ID before Takion on the LAN | C: required, inside a 20 s prompt window | The PS3 and 3DS ports found that a console without it drops every INIT; .NET's claim otherwise is [X] |
| Sign-in | C: a stored passcode first, silence re-submits the same digits, an unknown verdict byte stops, 30 s for SESSION_ID after an accepted passcode on the LAN | Each from a C port's hardware run. .NET re-asks on silence and treats an unknown byte as accepted |
| Accepted passcode, no SESSION_ID, on rendezvous | C: carry on to the A/V leg ([X], one wake-from-rest run) | |
| A late prompt during the media wait | C's handling, [X], but without insisting on SESSION_ID after it | C insists there and not after its own gate, which contradicts itself |
| Peer filtering | .NET: every socket reads only the console's endpoint | C filters on rendezvous only |
| The console hanging up | C: a Takion DISCONNECT (with its reason) or a closed control session ends the session | .NET does the same since 2026-09-26 |
| Declared MTU | .NET: the MTU the senkusha probe confirmed in both directions, else the interface MTU less 46, clamped to 530–1454, else 1454 | C always declares 1454 |
| Declared RTT | .NET: the echo probe's least round trip when a majority of its ten pings came back, else the least of senkusha's version and session round trips, rounded | C truncates, so a sub-millisecond LAN reads as a measured 0, and has no echo probe |
| RP-StartBitrate and RP-StreamingType | .NET: the configured bitrate, and 0 | C reads both from the pairing record |
| Senkusha | .NET: the two legs, the echo probe, the MTU probe down then up (the upstream test always closed), then DISCONNECT and the socket closed, all inside the 8 s box | C runs the two legs only |
| Keyless senkusha SESSION_REQUEST | .NET: the encrypted key present and empty | The vendor sends it so (`22 00` in two of our own captures, `[W]`). C sent four zero bytes until 2026-09-26, when both changed to match |
| Incoming control GMAC | C: verified and enforced | .NET never verifies |
| IDR | C: the latch armed at the start and re-asked every 200 ms until a keyframe arrives | C's b141 and b124 |
| Loss | .NET: CORRUPT_FRAME for each lost range, then the keyframe request | C sends none |
| Adaptive bitrate | .NET's ladder (bitrate cuts, 720p, 540p, half frame rate), stepped down on 2% loss and up after 12 s clean, capped by a low battery or throttling | C has none. The target reaches the console only in CONNECTION_QUALITY, opt-in because its unit is [X] |
| Control echo probe | .NET's, opt-in: after senkusha on the LAN, after sign-in on rendezvous | A diagnostic of the control crypto; C has none |
| Input | Our own capture's cadence: state every 15 ms, history on a transition and again every 200 ms unchanged, polled every 4 ms as C polls | |
| Input HISTORY window | The newest events that fit in 100 bytes, as C and .NET keep them (our own capture) | `ripcord-diff`'s `input_diff` checks both windows hold the same polls |
| Order of a poll's simultaneous events | .NET: L3 and R3 before Options, Create and PS | C puts L3 and R3 after PS. Each event stands alone on the wire, so the order should not matter to the console; `[X]` until a capture has two of those in one packet. Found by `input_diff` |
| Rest | C: only on an explicit disconnect | .NET does the same since 2026-09-26 |
| Teardown on rendezvous | C: the polite 9303 close before any socket closes | A console never sent the Close keeps the session live |
| fps, HDR | C: 30 or 60; HDR only with HEVC | A third rate's answer is [X]; HDR is an HEVC profile |

### The .NET behaviours the connect sequence gained

| What | Result |
|---|---|
| Senkusha probes | Scripted-console tests confirm the capture's order (echo on, echo off, the MTU command, the client MTU on and off), ten echoed pings and the echoed MTU packet, the confirmed MTU, and that a console ignoring every probe costs time and never the session. The loopback test through the C ABI measures both over real sockets. On the rendezvous route they run on the A/V leg |
| A bug the tests found | The first ping went out before the echo-on command it depended on, because the command waited in the association's queue; every probe datagram now follows whatever the association has queued |
| CORRUPT_FRAME | A gap in the frame index sends the lost range, and the IDR latch asks for the repair |
| Adaptive ladder | Unit tests hold the ladder, the cooldown, the clean streak, a tiny window's silence and the power caps to .NET's. CONNECTION_QUALITY goes out only when enabled: the first at once, then on changes and the 2 s refresh |
| ABI | Version 5: the two switches in the config, the ladder's target in the stats, the probes' results in the outcome, and `ripcord_client_set_power` |
| ABI | Version 6 (2026-11-30): `RIPCORD_STATUS_BUSY` for a re-entrant call, a deferred free from a callback, and `RIPCORD_CLIENT_END_RANDOM_REFUSED` |
| ABI | Version 7 (2026-12-01): `control_v2` in the config, the opt-in v2 control plane |
| ABI | Version 8 (2026-12-01): `ripcord_regist_pin` takes `v2`, and `RipcordPairingRecord` carries `supports_gcm`, for the dotnet client's seam 2 |
| ABI | Version 9 (2026-12-16): `console_target_kbps` in the stats, and `age_us` on the `video_frame` callback |

## The v2 control plane

The PS5's v2 control plane ([`docs/protocol/ps5-v2-control-plane.md`](../docs/protocol/ps5-v2-control-plane.md))
was implemented first in .NET, opt-in, and never streamed there. That path is frozen; the engine finishes
it. Since 2026-11-30 the engine has all of it on the LAN, opt-in. It met a console on 2026-12-16 and the
stream did not come up; it has never streamed ([`ROADMAP.md`](../ROADMAP.md) says where it stops).

- **Derivations** (`halyard::v2`, `halyard::rpcs`, `sess::v2`): the PIN registration `RP-Hmac` under the
  bundled `registAuthKey`, the token roll and the init choice, `RP-Hmac` over a control key, the control key
  schedule and the AES-GCM envelope, RPCS messages and frames, and the init, init2 and ctrl requests.
- **Vectors**: `v2-control.kat` covers every derivation above and the v2 packet sealing. Since 2026-12-21
  only the engine writes it, and only the engine reads it: the C core has no v2 and reads its vector files
  by name, so it never opens this one ([`docs/engine-plan.md`](../docs/engine-plan.md), "Retiring the
  managed engine", step 2).
- **Sequencing** (`connect::Session`, behind `Config::control_v2`; the ABI's `control_v2`, API version 7): a PS5 pairing
  that selects v2 (a rolled token, or `RP-SupportGcm` at registration) runs init, init2 and ctrl, then RPCS
  on the ctrl connection, then the v1 stream bring-up on version 20 with SESSION_REQUEST's field 7. A token
  the console refuses (`0x80108d6c`) is retried as v1. The minted token comes back as
  `Outcome::v2_next_token`; **persisting it is the host's job**, once the session is accepted, as in .NET.
- **The packet layout** (`stream::layout::PacketLayout`): every offset in one type, which the demuxer, the
  sealer and the input writer ask. The scripted LAN console plays a v2 console and verifies the client's loss
  reports and input where a v2 console reads them.

The engine fixes, by that design, three defects a review found in .NET's v2 packet path (frozen, so left
there):

| .NET's v2 path | The engine |
|---|---|
| A/V received at v1's offsets (tag 10, keystream offset 14), so nothing verifies | The demuxer parses and opens at the session's layout: tag 18, keystream offset 22, payload 26 plus the prefix |
| Loss reports built in the 15-byte v1 form, which its v2 sealer (23 bytes and up) leaves unsealed | A v2 session builds the 23-byte form, and the sealer seals it at 15 and 19 |
| Input written with the 12-byte v1 header, which its v2 sealer (payload at 20 or later) leaves unsealed | The writer writes the 20-byte v2 header and the longer history events, and the sealer seals at 12 and 16 |

What is not in it, and what stays `[X]`, is on the roadmap: the rendezvous route, sign-in and rest on v2,
RPCS's send schedule, the v2 input header's bytes 1 to 11 and the loss report's two counters. v2 PIN
registration is in (`ripcord_regist_pin`'s `v2`, `protocol-lab pair --v2`); the lab's `pair --v2` has not
met a console. For a hardware run, `protocol-lab` drives a v2 session through the engine, redacted like
every other command:

```sh
cargo run --release -p ripcord-protocol-lab -- connect <host> --v2 [--supports-gcm]
```

The pairing's rolled token keys it (the bundled registration key when there is none yet), and a token the
session rolls to is kept with the pairing, sealed like its other secrets and never printed. `--supports-gcm`
treats the console as taking v2 when the pairing does not record `RP-SupportGcm`; `pair --v2` records it.

## The client ABI

`ripcord_client_*` in `ripcord-ffi/src/client.rs` is `halyard_client.h`'s contract, which is what let the
Mac move engines by relinking:

- one host thread calls connect, then pump until the session ends;
- every callback runs on that thread;
- buffers are borrowed for the call;
- the pad, the passcode, the media answer and the commands are pulled.

The differences:

| `halyard_client.h` | The Rust ABI | Why |
|---|---|---|
| Storage the host sizes and places (`struct_size`, `init`) | An opaque handle from `ripcord_client_new`, freed with `ripcord_client_free` | No hot-path allocation was a console-port constraint; the first-class hosts have a heap |
| The core's own CSPRNG and ECDH | `RipcordRandom` (required) and `RipcordEcdhBackend` (null: RustCrypto) | The engine reads no entropy source of its own, and key agreement is the platform's |
| `halyard_client_fds` and a deadline out | `ripcord_client_pump(client, max_wait_ms, &alive)` waits on the sockets itself | `std` has no portable readiness API, and a host only ever slept or polled on them |
| A `halyard_pairing_record` | Its fields in `RipcordClientConfig` | The engine does not parse pairing files |
| A process-wide log sink | The session's own `log` callback | engine-plan.md rule 9 |
| Results and stats | The same facts, plus the stream's SACK round trip in the stats | .NET reports it; C has none |

Around the session, `ripcord-ffi/src/pairing.rs` exports the rest of what the Mac takes from the C core:

- the SRCH probe and reply parser, and the wake payload (the host owns those sockets);
- the account-id normaliser, ported from C, which alone has one, and differentially checked against it on
  20,000 generated inputs;
- the account key material and seed recovery;
- PIN registration over TCP 9295 (`ripcord-net::pairing`, with C's arm probe and read-until-close);
- account registration on a rendezvous client's control leg.

A registration returns a `RipcordPairingRecord`; saving it is the host's. Its `supports_gcm` is whether the
console answered `RP-SupportGcm`, which only a PS5 registration asked for as v2 (`ripcord_regist_pin`'s `v2`)
can produce; a host stores it with the pairing, since it decides the first session's control plane. A CSPRNG that refuses a draw
fails the registration with `RIPCORD_REGIST_NO_RANDOM` before anything is sent, and ends a session with
`RIPCORD_CLIENT_END_RANDOM_REFUSED`: nothing keyed from the refused draw goes out, the DISCONNECT still does
when the stream is up, and the handle stays usable. Until 2026-11-30 a refusal panicked and poisoned the
handle.

**Re-entrancy.** A callback may call into the ABI, but not into the handle whose call is running it: that
call returns `RIPCORD_STATUS_BUSY` and does nothing. Each handle's state sits in a `RefCell` reached only
through shared references, so the running call's borrow is never aliased; Miri checks it in the nightly
run, which needs no sockets for these tests. A free from inside a callback is deferred: the handle is freed
as the outermost call on it returns, and must not be used after the free.

**Windows sockets.** Every UDP socket a session opens has `SIO_UDP_CONNRESET` switched off, so an ICMP
port-unreachable for something it sent no longer fails its next receive. The `WSAIoctl` is `unsafe`, so it
lives in `ripcord-ffi/src/winsock.rs` and reaches `ripcord-net` through its `UdpSetup` hook; `socket2` has no
setter for it. The receive loop also skips a reset, for a Rust host that uses `ripcord-net` without the hook.

`RipcordClientConfig`'s port fields and `no_arm_broadcast` exist for tests. The `test-support` feature adds
`ripcord_loopback_console_*`, the scripted LAN console on loopback sockets, so each host's suite runs a real
session.

What tests the ABI:

| What | Result |
|---|---|
| Rust, through the ABI | `ripcord-ffi/tests/client_abi.rs`: a LAN session with a passcode, video, stats, input and the goodbye; bad configs refused; layouts reported |
| .NET | The harness hosts a session through `[UnmanagedCallersOnly]` callbacks and a GCHandle, as Phase 4 will, and checks 19 struct layouts with `Ripcord.Protocol.Halyard.Native`'s check |
| .NET, the dotnet client | `Ripcord.Protocol.Halyard.Native.Tests`: seam 1 against the loopback discovery console, and beside the managed implementations against the same consoles |
| Swift | `EngineClientTests`: the same session from `@convention(c)` callbacks, with CryptoKit doing the key agreement and `SecRandomCopyBytes` the randomness |
| Pairing | `pairing_abi.rs`: discovery, wake, the account id, the seed, and PIN registration against the loopback console, whose `/sess/rgst` answer is the console's real side of the derivation |

## Key agreement on Windows

The Windows host is .NET, so its backend is .NET's `ECDiffieHellman` (CNG, BCrypt, on Windows) behind the
engine's backend table: `clients/windows/src/Ripcord.Protocol.Halyard.Native/PlatformEcdh.cs`, one copy
shared by the app and the harness since 2026-11-30. The harness and the native test suite run
`session-crypto.kat` through the engine with it and compare the result with RustCrypto's. It passes on
macOS on Apple's implementation (34 checks), and on CNG itself on Windows x64 (34 checks, 2026-09-30).

## Measurements

The current headline figures. The dated runs behind them, and every other run, are in
[`BRINGUP.md`](BRINGUP.md).

### Per-packet crypto, C against Rust

| Harness | C core | Rust | Managed `HalyardPacketCrypto` |
|---|---|---|---|
| Swift, one harness for both engines (`ripcord-lab bench`), 2026-09-25, M4 Max, macOS 27 | 7.71–8.11 µs | 0.53–0.57 µs | — |
| .NET, same date and machine | — | 0.67–0.71 µs through P/Invoke | 16.1–17.3 µs |
| .NET on Windows x64, 2026-09-30, an x64 desktop, one run | — | 0.92 µs through P/Invoke | 14.29 µs |

With `overflow-checks = true` in the release profile (2026-11-30), the same harness on one Windows x64
desktop measured 0.73, 0.75 and 0.79 µs a packet before and 0.74, 0.73 and 0.76 µs after: no measurable
cost.

All three run one workload: `PacketCryptoBenchmark.swift`'s packets, 1,426 bytes each, spaced so that every
packet lands in its own GMAC rotation window. That is the worst case. At wire spacing Rust takes 0.54 µs
(`packet_bench`), because a rotation window then serves many packets. [`BRINGUP.md`](BRINGUP.md)
("Phase 1, measured") says where the gap to the C core comes from.

### What the engine costs in size

Measured on 2026-09-26 and 2026-09-27 on the M4 Max, because the app and each extension will link the
engine.

The shipping library (no `test-support`), stripped with `strip -x`, is 653 KB. It was 719 KB before the FEC
product table was removed. The build options tried:

| Build | Stripped `libripcord.dylib` | Decision |
|---|---|---|
| Without the FEC product table | 653 KB | Taken. A worst-case recovery (k 40, m 10, ten 1,400-byte units lost) takes 174 µs where it took 155 µs, against a 16.7 ms frame at 60 fps |
| `panic = "abort"` | 653 KB | Not taken. The plan's rule 5 rules it out: every export runs inside `catch_unwind` so that a panic ends one session rather than the host process |
| `lto = "fat"` | 719 KB | No change |
| `opt-level = "s"` / `"z"` | 720 KB / 672 KB | Not taken. `"z"` saves 47 KB and costs speed on the per-packet path; not taken without a benchmark that shows the cost is small |

What an executable carries, with dead-code stripping on from `Config/Project.xcconfig`:

| Binary, stripped | Before | After |
|---|---|---|
| `ripcord-lab` | 2.86 MB | 1.72 MB |
| The app's own executable | 3.71 MB | 2.64 MB |

In the stripped lab the engine's crates total 576 KB. RipcordKit's own Swift is the largest part at 641 KB.

## See also

[`BRINGUP.md`](BRINGUP.md) has the dated measurement record, and
[`docs/engine-plan.md`](../docs/engine-plan.md) has the plan.
