# One engine, native shells: the plan

**The question this answers: what runs where on Ripcord's first-class platforms, and what the shared engine
is written in?**

The dotnet client and the Apple clients run the engine. This file keeps what is still in force: the
position, the engine's rules and the decisions. Open items are in [`../ROADMAP.md`](../ROADMAP.md), which
wins where the two disagree.

## The position

Native apps on every first-class platform, one protocol engine underneath them, written in Rust.

The first-class platforms are Windows, macOS and Linux now, and iOS, iPadOS and Android later. The console
ports do not shape the architecture: they stay on the C core (see "The console ports").

- **One engine, not one per platform.** What a user sees or feels is native per platform: the UI, video
  decode and present, audio, controllers, where secrets live. Nobody experiences the wire protocol, and
  every protocol change needs driving on a console once per engine.
- **Rust, not C.** The engine parses bytes from the LAN and the open internet before anything is
  authenticated. In C, a length it trusts is a memory-safety bug; in Rust with no `unsafe`, it is at worst
  a failed session.

The threading contract is the C core's: one host-owned thread, no threads or locks inside, a hot path that
does not allocate, caller-owned lifetimes.

## The layer map

| Layer | Windows | macOS · iOS · iPadOS | Linux | Android |
|---|---|---|---|---|
| Wire protocol: SRCH, wake, pairing, `/sess`, Takion, crypto, stream, FEC, STUN, the connect sequence | Rust engine | Rust engine | Rust engine | Rust engine |
| Session lifecycle: reconnect, watchdog, stats, bitrate policy | .NET (`Ripcord.Client`) | Swift (`SessionController`) | the shell's language | Kotlin |
| What each state means to a person | .NET (`Ripcord.Presentation`) | Swift | the shell's language | Kotlin |
| Cloud tier: OAuth, console list, cloud wake, signaling | .NET (`Ripcord.Cloud.Halyard`) | Swift (`RipcordKit/Cloud`) | `ripcord-cloud`, see below | `ripcord-cloud`, see below |
| mDNS (no client does it yet) | none: the SRCH probe alone | Bonjour | Avahi | `NsdManager` |
| Video, audio, input | D3D12 + MFT, WASAPI, GameInput + HID | VideoToolbox, Core Audio, GameController | open (VA-API or Vulkan Video, PipeWire, SDL or hidraw) | MediaCodec, AAudio, `InputDevice` |
| Credentials | DPAPI | Keychain | Secret Service | Keystore |
| UI | WinUI 3 | SwiftUI/AppKit/UIKit | open (Qt or GTK) | Jetpack Compose |

**mDNS is not protocol.** It is DNS-SD, and each platform's own service does it. The engine keeps the SRCH
probe, which is the console's own protocol.

## The engine

### Shape

A Cargo workspace at `engine/`. [`engine/README.md`](../engine/README.md) ("Layout") has the crates.

- **`ripcord-proto` is sans-IO:** it owns no socket, reads no clock and starts no thread. The host hands it
  datagrams and the current time; it hands back datagrams to send, frames and events. So tests control time,
  the threading contract holds by construction, and all I/O sits in `ripcord-net`.
- **`unsafe` is `ripcord-ffi`'s alone** among the crates a host links; the rest forbid it.
- **`std` is allowed** everywhere.

### Dependencies

Few. `cargo-deny` enforces the list and the licences.

- **Symmetric crypto: RustCrypto** (`aes`, `aes-gcm`, `ctr`, `sha2`, `hmac`).
- **Key agreement: the operating system's, where it has one.** The curve arithmetic is the one primitive
  the project declines to own (`rc_ecdh.h` says why). `ripcord-proto` defines an `Ecdh` trait and the host
  supplies the backend:

  | Platform | Backend |
  |---|---|
  | macOS, iOS, iPadOS | CryptoKit |
  | Windows | CNG, through .NET |
  | Linux, Android | RustCrypto (`p256`, `p521`) |
  | Tests and fuzzing | RustCrypto, so the suite runs anywhere |

  Every backend runs the same known-answer vectors on its own platform. A backend that has not passed them
  there is not used there.
- **No async runtime.** Hosts own their threads, and async belongs in the host's own concurrency model.
- **Nothing else by default.** `socket2` where `std::net` falls short on socket options.

### The interop constants

`engine/data/halyard-v1-constants.json` is the one committed bundle; [`engine/README.md`](../engine/README.md)
("The interop constants") says how a build reads it. The C core keeps one checked literal of `Client-Type`,
which `BundledInteropConstantsTests` holds to the bundle.

### The C ABI

Every host reaches the engine through one C ABI. It presents the contract of the C core's
`halyard_client.h`; [`engine/README.md`](../engine/README.md) ("The client ABI") lists where the two
differ.

The rules:

1. **The header is generated** by `cbindgen` from `ripcord-ffi`. Nobody writes or edits `ripcord.h` by
   hand.
2. **Host bindings are generated from that header where a generator exists:** Swift imports it directly
   through a module map; .NET uses `csbindgen`; Kotlin's route is decided in the Android plan.
3. **API stability, not ABI stability.** Every host lives in this repository and ships the engine built
   from the same commit, so every host builds in CI whenever `ripcord.h` changes.
4. **A layout check at load.** `ripcord_api_version()` and `ripcord_struct_size(id)` for every struct
   that crosses the boundary. Bindings compare them against their own view and refuse to run on a
   mismatch.
5. **No panic crosses the boundary.** Every export runs inside `catch_unwind`. A panic ends that session
   with an error the host can report; it never unwinds into Swift or .NET, and never aborts the app.
   Panics are bugs: parsers return errors, arithmetic on wire values is checked (the release profile keeps
   `overflow-checks` on), and the fuzzers flag any panic. A host CSPRNG that refuses a draw is not a panic:
   the session ends with its own reason, `RIPCORD_CLIENT_END_RANDOM_REFUSED`.
6. **The threading contract.** One host-owned thread calls connect and pump, the engine creates no threads
   and takes no locks, and everything the host tells the session is pulled through a callback on that
   thread.
7. **Buffers passed to a callback are borrowed;** the host copies what it keeps.
8. **Sockets cross as `intptr_t`,** because `SOCKET` is pointer-sized on Windows.
9. **Logging is per session,** not process-wide as the C core's `rc_log_set_sink` is.
10. **Re-entrancy is refused, not undefined.** A callback that calls into the handle whose call is running
    it gets `Busy` and nothing happens; a free from inside a callback is deferred until that call returns.

### Builds

| Host | How | Output |
|---|---|---|
| Apple | An Xcode build phase runs `cargo` for the SDK being built. An XCFramework waits ([`ios-plan.md`](ios-plan.md)) | static |
| Windows | `Ripcord.Protocol.Halyard.Native` and `Ripcord.App` in `Ripcord.slnx` run `cargo` for `x86_64-pc-windows-msvc` or `aarch64-pc-windows-msvc`, as `$(RipcordNativePlatform)` says (`RipcordEngine.targets`) | `ripcord.dll` per architecture, shipped as `ripcord_engine.dll` beside the app, whose own assembly is `Ripcord.dll` |
| Linux | `cargo` | static or shared |
| Android | `cargo-ndk`, per ABI | `.so` |

CI for the workspace: `cargo test` (which includes the vector runner), `clippy -D warnings` and
`cargo-deny` on every pull request; Miri over `ripcord-ffi`'s tests and a coverage-guided fuzz run that
keeps its corpus, nightly (`engine-nightly.yml`).

## The reference implementation

The Rust engine is the reference implementation. Known-answer vectors cannot be committed, because they are
derived from the bundled constants (`ports/libripcord/README.md`, "The interop constants are generated,
never copied"), so a vector exists only while code exists to generate it. That code is the engine's
`protocol-lab vectors`, the vectors' only writer.

The rule:

- **Derivations are defined by the engine and checked by everything that ships them.** Key schedules, KDFs,
  field ciphers, registration wraps, message codecs: anything where a byte-exact answer is computed from
  constants. Every other implementation that ships a derivation (the C core, the Apple clients' key
  agreement) checks itself against the vectors, and the engine checks itself against our own captures
  wherever a capture holds the answer (`testing::captures`, self-skipping; `RIPCORD_REQUIRE_CAPTURES=1`
  makes a skip a failure). A derivation no other shipping implementation has is checked against captures,
  the console, or itself; the vectors say which.
- **Sequencing has no second implementation.** Connect ordering, retry budgets, the rendezvous
  choreography, pump timing. New sequencing lands in the Rust engine only, tested against the scripted
  console, the captures where they exist, and hardware.
- **Differential testing against the C core** (`engine/ripcord-diff`): the same generated and fuzz inputs
  run through both, and any difference in output is a finding.

## The phases

| Phase | What | State |
|---|---|---|
| 1 | The spike and the gate: stream crypto, the demuxer and FEC through the C ABI, at or below the C core's per-packet cost | Measured in [`engine/BRINGUP.md`](../engine/BRINGUP.md) ("Phase 1, measured") |
| 2 | The engine at parity, layer by layer; each layer done when its `.kat` files pass, its fuzz target runs and differential tests against the C core run clean | Built; `engine/BRINGUP.md` has each layer |
| 3 | The Apple clients relink onto the engine | Relinked: RipcordKit reaches the protocol only through `ripcord.h`. Its hardware checks are in `ROADMAP.md` |
| 4 | The dotnet client onto the engine, one seam at a time | Done, and the managed engine deleted (below). What is left on hardware is in `ROADMAP.md` |
| 5 on | iOS and iPadOS ([`ios-plan.md`](ios-plan.md)), Linux, Android | Each gets its own plan file when it starts |

### Phase 4: the dotnet client's seams

`clients/windows/src/Ripcord.Protocol.Halyard.Native` holds the generated bindings and the native
implementations of the seams `Ripcord.Presentation` defines:

| Seam | Stays in .NET |
|---|---|
| `IConsoleScanner`, `IConsoleReachabilityProbe`, `IConsoleWakeCoordinator` | cloud wake |
| `IConsoleRegistrar` | the pairing UI and the credential store |
| `IStreamingSessionSource`, LAN route | `SessionController`, `AdaptiveBandwidthController`, media, input |
| `IAccountConsolePairing` and the account route (`AccountRouteSession`, `HalyardAccountConsoleSession`) | `Ripcord.Cloud.Halyard`, which drives the engine's rendezvous calls |

The shell goes through the seams and nothing else. `ShellSeamTests` holds it: no file in `Ripcord.App`
names a `Ripcord.Protocol.*`, `Ripcord.Cloud.*` or `Ripcord.Engine.*` namespace, and the App project
references none of those projects.

### Retiring the managed engine

Decided 2026-12-16; the code was deleted on 2026-12-23 and is in git history, where the tag
`managed-engine-final` marks the last commit that has it.

- **There is no fallback.** A fallback nobody works on would run a different app. `HalyardAppServices.Create`
  builds the Rust seams only, and a library that can't load is a start-up message
  (`EngineUnavailableException`). `ProtocolLab` runs the Rust engine only; `--engine managed` is an error.
- **Kept in .NET:** the cloud tier (`Ripcord.Cloud.Halyard`), the pairing record (the format stored
  credentials are kept in), LAN discovery and the search and wake clients, `HalyardConsoleCandidates`,
  `HalyardLocalNetwork` and the device identity.
- **Gone:** every .NET derivation (the registration cipher and KDF, the control KDF) and the dotnet
  client's copy of `Client-Type`. Don't bring one back: the dotnet client computes none itself.
- **`v2-control.kat` has no second reader.** The C core checks every record kind in the other vector files
  and never opens this one, so the parts of the v2 control plane no capture covers (the envelope sealing,
  RPCS framing, the HMACs) are checked only against themselves. Accepted.

## The console ports

The ports do not shape this architecture, and get no veto over the engine's language or design.

- **`libripcord` is the ports' core.** It keeps its tests, its fuzz harnesses and its CI job. It gets
  fixes, and new protocol work only when a port needs it and someone is working on that port. It does not
  promise parity with the first-class clients.
- **The ports keep their own version lines.**
- **Moving a port onto the Rust engine is a later, per-port decision.** Because the engine is sans-IO, a
  port would supply its own I/O and link the protocol crate.
- **When the last port moves or is retired, `libripcord` is retired.**

## What each client must agree on

With the session lifecycle and the Presentation layer written again in each ecosystem, what stays shared is
**what is true**, not the code that says it.

- **A behaviour contract, `docs/session-contract.md`** (not yet written). It maps the engine's facts (the
  stages, the end reasons, the stats clocks) to what a person must be told, as a table with no wording,
  since wording is each platform's own.
- **One scripted console for every client's tests,** exported behind `ripcord-ffi`'s `test-support`
  feature, so a scenario added once is checked by every host's suite.

## The cloud tier

This is the duplication the plan does not remove: HTTPS and JSON that changes rarely, with each platform's
own sign-in tools. The dotnet client keeps `Ripcord.Cloud.Halyard`; Apple keeps `RipcordKit/Cloud`.

**Linux and Android share a `ripcord-cloud` crate in the engine workspace,** built when the first of the
two starts. It does the HTTPS, the JSON, the push WebSocket and the signaling. It does not own sign-in:
each shell shows the OAuth redirect with its platform's own tool and hands the crate the result. It keeps
to the engine's rule of no async runtime, so its clients are blocking ones run on a host thread.

## Deferred, on purpose

| Question | Decided in |
|---|---|
| Kotlin's route to the engine: JNI stubs or UniFFI | The Android plan |
| The Linux toolkit (GTK4 and libadwaita, or Qt and Kirigami) and the shell's language | The Linux plan |
