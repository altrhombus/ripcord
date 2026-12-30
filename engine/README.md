# engine: the Rust protocol engine

The protocol engine every first-class client runs, and the project's reference implementation: derivations
and sequencing are defined here, and the known-answer vectors are written here. The plan is in
[`docs/engine-plan.md`](../docs/engine-plan.md), the measurement runs in [`BRINGUP.md`](BRINGUP.md), and
what is open in [`ROADMAP.md`](../ROADMAP.md).

## Layout

| Path | What it is | `unsafe` |
|---|---|---|
| `ripcord-proto/` | The protocol as sans-IO state machines. No sockets, no clock, no threads | forbidden |
| `ripcord-net/` | The I/O driver: runs `connect::Session` on `std::net` sockets, on the caller's thread | forbidden |
| `ripcord-ffi/` | The C ABI: every export. Its `build.rs` generates `ripcord.h` (cbindgen) and `NativeMethods.g.cs` (csbindgen) into `target/include/` | the only crate that uses it |
| `ripcord-protocol-lab/` | The harness, binary `protocol-lab`. `vectors [--out <dir>]` writes the nine `.kat` files and is their only writer; the LAN commands drive a console ([below](#the-labs-lan-commands)) | forbidden |
| `ripcord-kat/` | Runs the `.kat` files | forbidden |
| `ripcord-diff/` | Differential tests: builds the C core from `ports/libripcord/` and runs it beside the engine on generated inputs | in its wrappers only; never linked into a host |
| `ripcord-lanyard/` | The Lanyard (Xbox) SmartGlass lab, binary `lanyard-lab`: LAN discovery and wake, and the connect builder (record crypto behind a seam). A separate backend, not the PlayStation engine | forbidden |
| `hosts/dotnet/` | The .NET harness: the engine through its generated C# bindings, and the per-packet benchmark | n/a |
| `fuzz/` | The cargo-fuzz targets. Its own workspace; needs nightly | n/a |
| `deny.toml` | The dependency policy `cargo deny check` enforces | n/a |

- **Generated bindings** are never committed or edited. Change `ripcord-ffi/src/lib.rs` and the next
  `cargo build` rewrites both.
- **Key agreement is the host's**, supplied through `RipcordEcdhBackend` (null selects RustCrypto): CryptoKit
  on Apple (`clients/apple/RipcordKit/Engine/CryptoKitEngineECDH.swift`), CNG through .NET on Windows
  (`clients/windows/src/Ripcord.Protocol.Halyard.Native/PlatformEcdh.cs`). Each host's suite runs
  `session-crypto.kat` through its backend.
- **Test features** never belong in a shipping engine: `ripcord-ffi`'s `test-support` (`ripcord_kat_run` and
  the scripted consoles on loopback), `ripcord-proto`'s `scripted-console` and `ripcord-net`'s
  `loopback-console`.

## Building and testing

A stable Rust toolchain (`rustup`), and the .NET 10 SDK for the harness. `ripcord-diff` also needs Python 3
and a C compiler, and is skipped on Windows. From the repository root:

```sh
# The known-answer vectors, written by this engine (never committed). Run first.
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors

cd engine
cargo test --workspace --release --all-features      # on Windows add: --exclude ripcord-diff
cargo clippy --workspace --all-targets --all-features -- -D warnings
cargo deny --all-features check
cargo run --release --example packet_bench -p ripcord-proto

# The engine from .NET: layout check, demux callbacks, a loopback session, bench
dotnet run -c Release --project hosts/dotnet/Ripcord.Engine.Harness
```

Without the vectors, each vector test prints `SKIP` and passes. `cargo run -p ripcord-kat` fails instead.

**Capture-backed tests.** A few `ripcord-proto` tests check a derivation against captured ground truth,
which is private and never committed. They look for the captures folder in `RIPCORD_CAPTURES`, then at
`docs/protocol/captures`, and print `SKIP` and pass without it:

```sh
RIPCORD_CAPTURES=/path/to/captures cargo test -p ripcord-proto --all-features captured -- --nocapture
```

**Fuzzing and Miri.** `.github/workflows/engine-nightly.yml` runs both daily.

```sh
cargo +nightly fuzz run connect -- -max_total_time=60      # from engine/fuzz
RUSTFLAGS='--cfg sha2_backend="soft" --cfg aes_backend="soft"' cargo +nightly miri test -p ripcord-ffi --lib
```

Miri needs RustCrypto's portable backends: its aliasing model rejects the pointer use inside their hardware
intrinsics.

## The interop constants

`ripcord-proto/build.rs` reads the one committed bundle, `data/halyard-v1-constants.json` (`Client-Type` is
its `clientType`), and generates a module into `OUT_DIR`. No copy is committed. [`NOTICE`](../NOTICE) has the
inventory.

The `interop-constants` feature, on by default in `ripcord-proto`, `ripcord-net` and `ripcord-ffi`, is what
reads it. With `--no-default-features` every table is absent, a connect ends before reaching the console
with a log line saying why, and `ripcord_interop_constants_bundled()` returns false. The dotnet client's
`-p:BundleInteropConstants=false` and the Apple clients' `RIPCORD_BUNDLE_INTEROP_CONSTANTS = NO` select it.
Its test runs by name, since every other test needs the constants:
`cargo test -p ripcord-proto --no-default-features --lib bundle_tests`.

### The lab's LAN commands

`protocol-lab` drives a console on the LAN with this engine, the same on every desktop OS.
`protocol-lab <command> --help` has each command's options.

```sh
cd engine
cargo run --release -p ripcord-protocol-lab -- discover [host...]          # SRCH; awake or resting
cargo run --release -p ripcord-protocol-lab -- pair <host> <PIN> <account-id>
cargo run --release -p ripcord-protocol-lab -- consoles                    # and: forget <host>
cargo run --release -p ripcord-protocol-lab -- wake <host>
cargo run --release -p ripcord-protocol-lab -- connect <host> --seconds 20 # or --frames N; --v2 [--supports-gcm]
```

- **Redacted by default.** Names, addresses, host ids, account ids, MACs and keys print as the placeholders
  in [`docs/README.md`](../docs/README.md) ("Redaction placeholders"). `--show-identifiers` prints them raw. The
  registration key, the RP-Key and the passcodes are never printed at all, with or without it.
- **Pairings** are kept in `pairings.json` under `Ripcord/lab` in the platform's settings directory, in the
  Mac lab's format, so on a Mac the two labs share them. `--store <dir>` or `RIPCORD_LAB_DIR` moves it. On
  Windows the secrets are sealed with DPAPI for the current user; if that fails, nothing is saved. Elsewhere
  the file is owner-only (0600).
- **`connect`** wakes a resting console first, runs the LAN sequence to the stream, counts frames without
  decoding them, prints a stats line a second, then sends the goodbye and a summary: first-picture time,
  frames, loss and round trip. A locked console's passcode comes from `--passcode`, `RIPCORD_CONSOLE_PASSCODE`
  or the terminal.
- **Out of scope:** the account (cloud) commands. The engine has no cloud tier.

## Choices the engine makes

Behaviour a host or a port can get wrong, and every value still `[X]`. The specs in
[`docs/protocol/`](../docs/protocol/) own the wire formats.

### Takion

| Topic | The engine |
|---|---|
| Local verification tag | From the host's CSPRNG |
| INIT_ACK | Checked for our tag, base type 0 and a length of at least 52 |
| DATA that proves establishment | Processed, not dropped |
| After the handshake | The peer's tag is checked and incoming GMAC verified, starting in counting mode |
| SACK clearing | A full serial-number scan, so a TSN wrap leaves nothing unacknowledged |
| RTT | Seeded, then an EWMA (alpha 0.125) under Karn's rule |
| Retransmission | Each chunk once it is 300 ms old |
| Limits | In-flight chunks unbounded; a message is capped at 64 KB; reassembly is per channel |
| An unvalidated version's curve | An error, never a fallback curve |
| SESSION_REPLY | Version, required fields, signature length and curve are all checked |

### Discovery, wake and /sess

| Topic | The engine |
|---|---|
| Wake credential | Written as a signed 32-bit decimal; bad input is refused |
| SRCH awake test | An exact `200` token with the CR stripped |
| SRCH host names | Not truncated; non-ASCII is kept as lossy UTF-8 |
| /sess/init | The padded Host and `Rp-Version` by default, the LAN forms as options |
| A bad or missing RP-Nonce | A hard failure: nothing is sent unauthenticated |
| RP-OSType and device id | The caller's. A non-Windows host should send 10.0 |
| Np-AccountId | Whitespace and `+` allowed; an empty id is refused |
| Login passcode | At most 32 digits, refused beyond that |
| Control-frame length | Overflow guarded, with resynchronisation |

### STUN, 9303 and the rendezvous route

| Topic | The engine |
|---|---|
| STUN parsing | XOR-MAPPED before MAPPED, IPv4 and IPv6; an IPv6 mapping is never offered |
| STUN timing | 3 attempts of 500 ms per server, a fresh id each time |
| STUN socket | The host's choice |
| Candidate addresses | Strict dotted-quad IPv4. The choice is always an index; the caller applies consoleHost:9303 when it does not parse |
| Inbound bound | 16 KB. A chunk that would overflow it is left unacked so the peer resends |
| An oversized payload or cookie echo | A status or an `Unhandled` event, never a panic |
| /sess response wait | 30 s per stage |
| Keep-alive | The channel keeps running through 30 s of silence |
| PROBE_REPORT slots | The measured MTU and RTT, RTT clamped to 0 to 1000 ms. Which slot the console reads is `[X]` |
| Opener's request word | 0x40 `[X]`: in no capture, where the vendor client sends a small growing counter |

### The connect sequence

| Topic | The engine |
|---|---|
| Control-plane deadline | 20 s on the LAN, 60 s on rendezvous, over the arm probe, both TCP connects and /sess |
| Stream bring-up | One 35 s box from the Takion handshake to STREAM_INFO's ack |
| PROTOCOL_VERSION_ACK | 5 s, then the offered version. No console has been seen to withhold it, so the fallback is `[X]` |
| SESSION_ID before Takion, LAN | Required, inside a 20 s prompt window: a console without it drops every INIT |
| Sign-in | A stored passcode first; silence re-submits the same digits; an unknown verdict byte stops; 30 s for SESSION_ID after an accepted passcode on the LAN |
| Accepted passcode, no SESSION_ID, rendezvous | Carries on to the A/V leg `[X]` |
| A late prompt during the media wait | Handled `[X]`, without insisting on SESSION_ID after it |
| Peer filtering | Every socket reads only the console's endpoint |
| The console hanging up | A Takion DISCONNECT (with its reason) or a closed control session ends the session |
| Declared MTU | What the senkusha probe confirmed in both directions, else the interface MTU less 46 clamped to 530 to 1454, else 1454 |
| Declared RTT | The echo probe's least round trip when most of its ten pings came back, else the least of senkusha's round trips, rounded |
| RP-StartBitrate, RP-StreamingType | The configured bitrate, and 0 |
| Senkusha | Both legs, the echo probe, the MTU probe down then up, DISCONNECT, all inside an 8 s box. A console that ignores every probe costs time, never the session |
| Keyless senkusha SESSION_REQUEST | The encrypted key present and empty (`22 00`, `[W]`) |
| IDR | Asked at the start and every 200 ms until a keyframe arrives |
| Loss | CORRUPT_FRAME for each lost range, then the keyframe request |
| Adaptive bitrate | A ladder (bitrate cuts, 720p, 540p, half frame rate): down on 2% loss, up after 12 s clean, capped by low battery or throttling. The target reaches the console only in CONNECTION_QUALITY, opt-in because its unit is `[X]` |
| Control echo probe | Opt-in: after senkusha on the LAN, after sign-in on rendezvous |
| Input | State every 15 ms; history on a transition and every 200 ms unchanged; polled every 4 ms. The history window is the newest events that fit in 100 bytes |
| Simultaneous events in one poll | L3 and R3 before Options, Create and PS. Whether the order matters is `[X]` |
| Rest | Only on an explicit disconnect |
| Teardown on rendezvous | The 9303 close before any socket closes; without it the console keeps the session live |
| fps, HDR | 30 or 60, a third rate is `[X]`; HDR only with HEVC |

## The v2 control plane

The PS5's v2 control plane ([`docs/protocol/ps5-v2-control-plane.md`](../docs/protocol/ps5-v2-control-plane.md))
is in the engine, opt-in and on the LAN only. It has met a console and has never streamed;
[`ROADMAP.md`](../ROADMAP.md) says where it stops and what stays `[X]`.

- **Derivations:** `halyard::v2`, `halyard::rpcs`, `sess::v2`. `v2-control.kat` covers them and the v2
  packet sealing; only the engine writes or reads it.
- **Sequencing:** `connect::Session` behind `Config::control_v2` (the ABI's `control_v2`). A PS5 pairing that
  selects v2 (a rolled token, or `RP-SupportGcm` at registration) runs init, init2 and ctrl, then RPCS on the
  ctrl connection, then the stream bring-up on version 20 with SESSION_REQUEST's field 7. A token the console
  refuses (`0x80108d6c`) is retried as v1.
- **The rolled token** comes back as `Outcome::v2_next_token`. Persisting it is the host's job, once the
  session is accepted.
- **Packet offsets:** `stream::layout::PacketLayout` holds every offset; the demuxer, the sealer and the
  input writer ask it.
- **In the lab:** `pair --v2` records `RP-SupportGcm`; `connect --v2` keeps the rolled token with the
  pairing; `--supports-gcm` treats the console as taking v2 when the pairing does not say.

## The client ABI

`ripcord_client_*` in `ripcord-ffi/src/client.rs`. The version is `RIPCORD_API_VERSION`
(`ripcord-ffi/src/lib.rs`); bump it on any signature or layout change. The contract is the C core's
(`halyard_client.h`):

- one host thread calls connect, then pump until the session ends;
- every callback runs on that thread;
- buffers are borrowed for the call;
- the pad, the passcode, the media answer and the commands are pulled.

Where it differs from `halyard_client.h`:

| `halyard_client.h` | The Rust ABI | Why |
|---|---|---|
| Storage the host sizes and places (`struct_size`, `init`) | An opaque handle from `ripcord_client_new`, freed with `ripcord_client_free` | No hot-path allocation was a console-port constraint; the first-class hosts have a heap |
| The core's own CSPRNG and ECDH | `RipcordRandom` (required) and `RipcordEcdhBackend` (null: RustCrypto) | The engine reads no entropy source of its own, and key agreement is the platform's |
| `halyard_client_fds` and a deadline out | `ripcord_client_pump(client, max_wait_ms, &alive)` waits on the sockets itself | `std` has no portable readiness API, and a host only ever slept or polled on them |
| A `halyard_pairing_record` | Its fields in `RipcordClientConfig` | The engine does not parse pairing files |
| A process-wide log sink | The session's own `log` callback | engine-plan.md rule 9 |
| Results and stats | The same facts, plus the stream's SACK round trip in the stats | |

Around the session, `ripcord-ffi/src/pairing.rs` exports:

- the SRCH probe and reply parser, and the wake payload (the host owns those sockets);
- the account-id normaliser;
- the account key material and seed recovery;
- PIN registration over TCP 9295 (`ripcord-net::pairing`, with C's arm probe and read-until-close);
- account registration on a rendezvous client's control leg.

A registration returns a `RipcordPairingRecord`; saving it is the host's. Its `supports_gcm` is whether the
console answered `RP-SupportGcm`, which only a PS5 registration asked for as v2 (`ripcord_regist_pin`'s `v2`)
can produce; a host stores it with the pairing, since it decides the first session's control plane.

A CSPRNG that refuses a draw fails the registration with `RIPCORD_REGIST_NO_RANDOM` before anything is sent, and ends a session with
`RIPCORD_CLIENT_END_RANDOM_REFUSED`: nothing keyed from the refused draw goes out, the DISCONNECT still does
when the stream is up, and the handle stays usable.

**Re-entrancy.** A callback may call into the ABI, but not into the handle whose call is running it: that
call returns `RIPCORD_STATUS_BUSY` and does nothing. Each handle's state sits in a `RefCell` reached only
through shared references, so the running call's borrow is never aliased. A free from inside a callback is
deferred: the handle is freed as the outermost call on it returns, and must not be used after the free.

**Windows sockets.** Every UDP socket a session opens has `SIO_UDP_CONNRESET` switched off, so an ICMP
port-unreachable for something it sent no longer fails its next receive. The `WSAIoctl` is `unsafe`, so it
lives in `ripcord-ffi/src/winsock.rs` and reaches `ripcord-net` through its `UdpSetup` hook; `socket2` has no
setter for it. The receive loop also skips a reset, for a Rust host that uses `ripcord-net` without the hook.

`RipcordClientConfig`'s port fields and `no_arm_broadcast` exist for tests.

**Tests:** `ripcord-ffi/tests/client_abi.rs` and `pairing_abi.rs`; the .NET harness and
`Ripcord.Protocol.Halyard.Native.Tests`; `EngineClientTests` in Swift.
