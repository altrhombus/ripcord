# One engine, native shells — the plan

**The question this answers: what runs where on Ripcord's first-class platforms, what the shared engine
is written in, and how the project gets there from the engines it has today?**

Settled 2026-09-25 and amended 2026-11-30, when the Rust engine became the reference implementation and
Phase 4 moved ahead of the dotnet client's 1.0. The decisions are under "Decisions" at the end; two are
deliberately left to the platform plans that need them, and the whole plan passes through one gate, the
spike in Phase 1. This is a
forward-looking plan. Work that lands moves to [`journal.md`](journal.md) and the open items stay in
[`../ROADMAP.md`](../ROADMAP.md), as everywhere else in the repository. Where this file and the roadmap
disagree about what is still open, the roadmap wins.

[`macos-plan.md`](macos-plan.md) predates this plan and chose the C core for the Mac. This plan changes
that choice *after* the Mac's first release work is underway, and says below how the Mac moves without
stopping.

## The position

**Native apps on every first-class platform, one protocol engine underneath them, written in Rust.**

The first-class platforms are Windows, macOS and Linux now, and iOS, iPadOS and Android later. They are
what this architecture is designed for. The console ports matter, but they do not get to shape it: they
stay on the C core they already run, and are revisited on their own terms (see "The console ports").

Two ideas, argued separately:

**One engine, not one per platform.** What makes an app feel native is everything a user can see or
feel: the UI, video decode and present, audio, controllers, where secrets live, and the system features.
That is native per platform by construction. The wire protocol is the opposite: nobody experiences it,
so a native implementation buys a user nothing, and it is where extra implementations cost most.
Every protocol change needs driving on a console once per engine, and the protocol is a reverse-
engineered target that a firmware update can move. Writing a port is cheap now; proving it on hardware
and keeping it in step is not, and that cost multiplies.

**Rust, not C, for that engine.** Once one engine sits in front of the network on every first-class
platform, its memory safety stops being a nice property and becomes the main one. The engine parses
bytes from the LAN and from the open internet before anything is authenticated: SRCH replies from
whatever answers a broadcast, STUN responses, the UDP 9303 prelude, the Takion handshake. In C, a length
it trusts is a memory-safety bug; in Rust with no `unsafe`, it is at worst a failed session. Beyond
safety, Rust fits every first-class platform: each has a well-supported Rust target, and there are mature
ways to reach a Rust library from Swift, C#, Kotlin and C++.

What the C core got right carries over: the threading contract (one host-owned
thread, no threads or locks inside), a hot path that does not allocate, caller-owned lifetimes, and the
test vectors. The Rust engine is designed to present the same contract, so a host cannot tell which
engine it is linked against.

## The layer map

| Layer | Windows | macOS · iOS · iPadOS | Linux | Android |
|---|---|---|---|---|
| Wire protocol: SRCH, wake, pairing, `/sess`, Takion, crypto, stream, FEC, STUN, the connect sequence | Rust engine | Rust engine | Rust engine | Rust engine |
| Session lifecycle: reconnect, watchdog, stats, bitrate policy | .NET (`Ripcord.Client`) | Swift (`SessionController`) | the shell's language | Kotlin |
| What each state means to a person | .NET (`Ripcord.Presentation`) | Swift | the shell's language | Kotlin |
| Cloud tier: OAuth, console list, cloud wake, signaling | .NET (`Ripcord.Cloud.Halyard`) | Swift (`RipcordKit/Cloud`) | open, see below | open, see below |
| mDNS | .NET (`Ripcord.Core.Net`) | Bonjour | Avahi | `NsdManager` |
| Video, audio, input | D3D12 + MFT, WASAPI, GameInput + HID | VideoToolbox, Core Audio, GameController | open (VA-API or Vulkan Video, PipeWire, SDL or hidraw) | MediaCodec, AAudio, `InputDevice` |
| Credentials | DPAPI | Keychain | Secret Service | Keystore |
| UI | WinUI 3 | SwiftUI/AppKit/UIKit | open (Qt or GTK) | Jetpack Compose |

- **Windows stays a .NET app.** The shell, Presentation, the cloud tier, media and input interop and the
  session lifecycle stay where they are. What moves is the roughly 13,000 lines of protocol engine under
  `Ripcord.Protocol.Halyard*`, behind seams that already exist. Windows moves once, straight onto the
  Rust engine; it never passes through the C core.
- **mDNS is not protocol.** It is DNS-SD, and every platform has a native service for it that handles
  permissions and interface changes better than a hand-written responder would. The engine keeps the
  SRCH probe, which is the console's own protocol.

## The engine

### Shape

A Cargo workspace at **`engine/`**, beside `ports/libripcord/`:

| Crate | What it is | `unsafe` |
|---|---|---|
| `ripcord-proto` | The protocol as pure state machines: parsers, codecs, crypto, Takion, stream, FEC, pairing, STUN, the connect sequence. **Sans-IO**: it owns no socket, reads no clock and starts no thread. The host (the crate below) hands it datagrams and the current time; it hands back datagrams to send, frames and events | `#![forbid(unsafe_code)]` |
| `ripcord-net` | The I/O driver: sockets (`std::net`), deadlines, the connect and pump loop that runs `ripcord-proto` on the caller's thread | forbidden |
| `ripcord-ffi` | The C ABI. Every exported function, the generated header `ripcord.h`, `staticlib` and `cdylib` outputs | the only crate that may use it |
| `ripcord-kat` | Runs the `.kat` files `protocol-lab vectors` generates, unchanged | forbidden |
| `ripcord-protocol-lab` | The harness, binary `protocol-lab`: `vectors` writes the known-answer files (added 2026-11-30); the LAN commands come next | forbidden |
| `fuzz/` | `cargo-fuzz` targets, one per surface, mirroring `ports/libripcord/tests/fuzz/` | — |

**Why sans-IO**, when the ports no longer force it: it is the right design on its own merits. It lets the
engine be tested deterministically (the scripted console, time controlled by the test), keeps the "hosts
own the threads" contract honest by construction, and keeps all I/O in one small crate that is easy to
review. It would also let a port adopt the engine later without the engine changing, but that is a side
effect, not the reason.

**`std` is allowed** everywhere. Nothing in this plan constrains the engine to `no_std`.

### Dependencies

Few, and each one argued for. `cargo-deny` enforces the list and the licences.

- **Symmetric crypto: RustCrypto** (`aes`, `aes-gcm`, `ghash`, `sha2`, `hmac`, `hkdf`). Pure Rust,
  maintained, and able to use AES-NI, PCLMULQDQ and the ARMv8 crypto extensions where the CPU has them.
  This retires the C core's hand-written AES and GCM.
- **Key agreement: the operating system's, where it has one.** The curve arithmetic is the one primitive
  the project has always declined to own (`rc_ecdh.h` says why), and the same reasoning prefers the
  OS vendor's implementation over a library's where both exist. `ripcord-proto` defines an `Ecdh` trait
  and the host supplies the backend:

  | Platform | Backend |
  |---|---|
  | macOS, iOS, iPadOS | CryptoKit, as `macos-plan.md` already decided |
  | Windows | CNG (`BCrypt`) |
  | Linux, Android | RustCrypto (`p256`, `p521`) |
  | Tests and fuzzing | RustCrypto, so the suite runs anywhere |

  Every backend runs the same known-answer vectors in CI, on its own platform,
  as `ecdh_test.c` does for CryptoKit today. A backend that has not passed them on its platform is not
  used there.
- **No async runtime.** The engine uses neither Tokio nor any other executor; hosts own their threads, and
  async belongs in the host's own concurrency model.
- **Nothing else by default.** `socket2` if `std::net` falls short on socket options.

### The interop constants

The rule in `ports/libripcord/README.md` holds unchanged: the bundle in
`engine/data/halyard-v1-constants.json` is the only committed copy. `ripcord-proto`'s
`build.rs` reads that one file and generates a Rust module into `OUT_DIR`, as `tools/gen_constants.py`
does for C. No copy is checked in.

The bundle lives in `engine/data/` since 2026-11-30, beside the reference implementation, and the
dotnet client embeds it from there. `Client-Type` is in it too, under `clientType`: `build.rs` reads it,
and the dotnet client generates its constant from it at build time. The C core keeps one literal so its
message builder can concatenate it at compile time; `BundledInteropConstantsTests` holds that copy to the
bundle and checks that no other committed file carries the value.

### The C ABI

Every host reaches the engine through one C ABI. It starts as **the contract `libripcord` already
exposes**: `halyard_client.h` (connect, pump, the callbacks, the rendezvous calls) plus what the Mac's
`CLibripcord.h` pulls in for discovery, wake, pairing and STUN. Presenting the same contract is what lets
the Mac switch engines by relinking.

The rules:

1. **The header is generated** by `cbindgen` from `ripcord-ffi`. Nobody writes or edits `ripcord.h` by
   hand.
2. **Host bindings are generated from that header where a generator exists:** Swift imports it directly
   through a module map, as it does `CLibripcord.h` today; .NET uses ClangSharp or `csbindgen`; Kotlin's
   route (JNI stubs or UniFFI) is decided in the Android plan.
3. **API stability, not ABI stability.** Every host lives in this repository and ships the engine built
   from the same commit. The rule is that every host builds in CI whenever `ripcord.h` changes.
4. **A layout check at load.** `ripcord_api_version()` and `ripcord_struct_size(id)` for every struct
   that crosses the boundary. Bindings compare them against their own view and refuse to run on a
   mismatch.
5. **No panic crosses the boundary.** Every export runs inside `catch_unwind`. A panic ends that session
   with an error the host can report; it never unwinds into Swift or .NET, and never aborts the app.
   Panics are also treated as bugs: parsers return errors, arithmetic on wire values is checked (the
   release profile keeps `overflow-checks` on), and the fuzzers flag any panic. A host CSPRNG that refuses
   a draw is not a panic: the session ends with its own reason, `RANDOM_REFUSED`.
6. **The threading contract is unchanged.** One host-owned thread calls connect and pump, the engine
   creates no threads and takes no locks, and everything the host tells the session is pulled through a
   callback on that thread.
7. **Buffers passed to a callback are borrowed;** the host copies what it keeps.
8. **Sockets cross as `intptr_t`,** because `SOCKET` is pointer-sized on Windows.
9. **Logging is per session,** not process-wide as `rc_log_set_sink` is today.
10. **Re-entrancy is refused, not undefined.** A callback that calls into the handle whose call is running
    it gets `Busy` and nothing happens; a free from inside a callback is deferred until that call returns.

### Builds

| Host | How | Output |
|---|---|---|
| Apple | `cargo` for `aarch64-apple-darwin`, and the iOS device and simulator targets later, packaged as an XCFramework the Xcode project links | static |
| Windows | `Ripcord.Protocol.Halyard.Native` and `Ripcord.App` in `Ripcord.slnx` run `cargo` for `x86_64-pc-windows-msvc` or `aarch64-pc-windows-msvc`, as `$(RipcordNativePlatform)` says (`RipcordEngine.targets`) | `ripcord.dll` per architecture, shipped as `ripcord_engine.dll` beside the app, whose own assembly is `Ripcord.dll` |
| Linux | `cargo` | static or shared |
| Android | `cargo-ndk`, per ABI | `.so` |

The Windows developer still runs `msbuild Ripcord.slnx`; `cargo` is a prerequisite, the way the C++
toolchain is today.

CI for the workspace: `cargo test` (which includes the vector runner), `clippy -D warnings`, `cargo-deny`,
Miri over `ripcord-ffi`'s tests, and a coverage-guided fuzz run that keeps its corpus between runs. The
C core's fuzzing never had a first real run; the Rust engine's fuzzing starts on day one.

## The reference implementation

**The Rust engine is the reference implementation** (decided 2026-11-30). Until then the .NET protocol
code was, because it came first and had met the most hardware. The engine has since streamed on hardware
and passes every vector, and keeping the reference in a stack that stops shipping after Phase 4 would
leave the project's most-tested code in its least-used place.

**Known-answer vectors cannot be committed**, because they are derived from the bundled constants
(`ports/libripcord/README.md`, "The interop constants are generated, never copied"). A vector exists only while
code exists to generate it. That code is the engine's `protocol-lab vectors` (`engine/ripcord-protocol-lab`),
and the C core, the engine and the Apple clients check against what it writes. Until 2026-12-21 a .NET
generator (`ProtocolLab vectors`) drew the same inputs through the .NET derivations and CI required its files
to be byte-identical to the engine's. That generator and its CI step are gone ("Retiring the managed engine"
below): the engine is the vectors' only writer, and the C core's readers stay.

The rule:

- **Derivations are defined by the engine and checked by everything that ships them.** Key schedules, KDFs,
  field ciphers, registration wraps, message codecs: anything where a byte-exact answer is computed from
  constants. The Rust engine is the reference and writes the known-answer vectors; every other
  implementation that ships a derivation (the C core, the Apple clients' key agreement) checks itself
  against them, and the engine checks itself against our own captures wherever a capture holds the answer.
  (Amended 2026-12-16. Until then a new derivation was also written in .NET; that requirement ends with the
  managed engine, and a derivation no other shipping implementation has is checked against captures, the
  console, or itself, and the vectors say which.)
- **Sequencing does not.** Connect ordering, retry budgets, the rendezvous choreography, pump timing.
  The engines are ports of each other there and share their mistakes; what catches errors is a console.
  New sequencing lands in the Rust engine only, tested against the scripted console, the gitignored
  captures where they exist (self-skipping, like the `Live*VectorTests`), and hardware.
- **The v2 control plane is finished in Rust.** Its sequencing is frozen in .NET and completed in the
  engine. Its .NET derivations pass vectors from our own captures; those capture tests move to the engine
  before the .NET code goes (amended 2026-12-16, "Retiring the managed engine").

**During the transition, the C core is a free second implementation of everything**, sequencing included.
Differential testing uses that: the same scripted-console scenario and the same fuzz input run through
both engines, and any difference in output is a finding.

After Windows moves (Phase 4), the .NET protocol projects stop shipping in the app. They stay as a
test-only second implementation of the derivations, cut down to what the vector checks and `ProtocolLab`
need.

## The phases

Each phase has an exit criterion, and is done when that is met, not when its code is written.

### Phase 0 — record the direction

*Done 2026-09-25.* See the journal.

- `architecture.md`: the Rust engine is the engine the first-class clients run; the .NET
  protocol code is the reference for derivations; `libripcord` is the console ports' core.
- `docs/README.md`: a row for this file.
- `macos-plan.md`: a note under "Why the C core" pointing here.
- `ports/libripcord/README.md`: its new scope (see "The console ports").
- `ROADMAP.md`: a section for this plan, holding its open items.

**Exit:** the documents agree with each other.

### Phase 1 — the spike, and the gate

A vertical slice through the hottest path: **stream packet crypto, the demuxer, and FEC**, in
`ripcord-proto`, exported through `ripcord-ffi`.

- It passes `stream-crypto.kat` and the stream tests' scenarios.
- It is benchmarked the way `ripcord-lab bench` measured the C core: **8.1 µs per packet** (GMAC verify plus
  CTR decrypt, 1,426 bytes) on an M4 Max. It is also measured on Windows x64 and ARM64, where the C core
  never was.
- It links into the Mac lab through the generated header, and into a .NET test harness through the
  generated bindings. Both are the real integration paths, not stand-ins.
- Binary size is recorded.

**Exit, and the gate:** the vectors pass; per-packet cost is at or below the C core's on the same machine;
both hosts link and call it. If the gate fails, the fallback is the C core as the engine: the same phases,
with Phase 2 becoming "close the C core's gaps" and Phase 3 falling away.

### Phase 2 — the engine at parity

Port bottom-up in the order the C core layers itself: crypto and the Halyard derivations, then Takion,
the stream, discovery and wake, `/sess` and registration, STUN and the 9303 transport, the rendezvous
route, and last the connect sequence behind the `halyard_client` contract.

The crypto layer includes the `Ecdh` backends: CryptoKit carried over from the Mac, CNG written new, and
RustCrypto, each run against the vectors by a CI job on its own platform.

Each layer is done when its `.kat` files pass, its fuzz target is running, and differential fuzzing
against the C core has run clean. The scripted console (`ports/libripcord/tests/fake_dgram_console.h`) is
ported to Rust early, since every layer above Takion is tested against it, and is exported by
`ripcord-ffi` behind a test feature so the Mac and .NET test suites can drive it too.

Parity is measured, not asserted. The matrix is every capability the dotnet client uses today, which
engines provide it, and how each has been verified (vectors, captures or hardware). The gaps already
known, from `ROADMAP.md` and `halyard_client.h`, are closed in Rust only:

- senkusha echo and MTU probes inside the connect sequence;
- CORRUPT_FRAME;
- sending CONNECTION_QUALITY (the bitrate policy stays in the host, as `AdaptiveBandwidthController`
  does on Windows, but the engine needs a call to send its answer);
- discovery and wake inside the sequence;
- a round-trip time in the stats, which `SessionStatistics.RoundTripTimeMs` needs and the C core's stats
  do not carry;
- the rendezvous route from another network (on the same LAN it has streamed 1080p from the Mac,
  journal 2026-09-25);
- PS4's account route `[X]`;
- the account-id encoding, where the C core wraps silently past `UINT64_MAX` and .NET falls back to
  UTF-8.

**Exit:** every row in the matrix is either in the Rust engine and verified at least as well as .NET's,
or recorded as deliberately host-side. The Mac lab streams through the Rust engine with the figures it
recorded on the C core (1080p60, 0 lost of 2,404, first picture in under 5 s).

### Phase 3 — the Mac switches engines

The Mac keeps building on `libripcord` until Phase 2's exit. Protocol work it needs before then lands in
C as it does today, and the port to Rust picks it up; after Phase 1 passes, new protocol work that the Mac
does *not* need immediately lands in Rust first.

The switch itself is a relink: `CLibripcord.h` is replaced by the generated `ripcord.h`, and the Xcode
project links the XCFramework instead of compiling `ports/libripcord/`. For a period, `ripcord-lab` can run
either engine against the same console, which is the comparison that matters most.

**Exit:** the Mac's parity checklist in `macos-plan.md` passes on the Rust engine, on hardware.

**Where it stands (2026-09-26).** The relink is done, ahead of Phase 2's formal exit, at the project
owner's direction: RipcordKit reaches the protocol only through `ripcord.h`, and the Mac project no longer
compiles `ports/libripcord/`. The Rust engine links as a static library built by cargo from a build phase; the
XCFramework waits for the iOS targets. Instead of one lab that runs either engine, the comparison run
uses a lab built from the commit before the relink, which is the C core's last Mac build, against the
same console. The exit criterion, the parity checklist on hardware, is still open.

### Phase 4 — Windows onto the engine

**Before the dotnet client's 1.0** (decided 2026-11-30, replacing "after 1.0, as a 1.x change"). 1.0 is on
hold so that it ships on the engine every first-class client will run, rather than on one it is about to
leave. The cost is the one this paragraph used to give as the reason to wait: the hardware checks done for
1.0 on the managed engine have to be run again on the Rust one. The seams below are still taken one at a
time, each driven on hardware before the next.

The new project is **`clients/windows/src/Ripcord.Protocol.Halyard.Native`**. It holds the generated bindings and native
implementations of the seams `Ripcord.Presentation` already defines, alongside the managed ones in
`Ripcord.Presentation.Halyard`. Nothing above that layer changes: not `Ripcord.Presentation`, not the
WinUI shell, not the media or input interop.

How a session is hosted:

- A dedicated thread per session calls connect, then pump, waiting on the session's sockets between
  calls.
- Callbacks are `[UnmanagedCallersOnly]` statics; the `user` pointer is a `GCHandle` to the session object.
- Video and audio callbacks copy into pooled buffers and publish to the observables `IStreamingSession`
  already exposes, so the decode pipeline sees the same `EncodedVideoFrame` it does today.
- `poll_input` reads the latest state the input sink published, swapped in atomically; `poll_commands`
  reads an `Interlocked` flags word; cancellation comes from the `CancellationToken`.
- The session's storage is `NativeMemory.AlignedAlloc`, outside the GC.

One seam at a time, lowest risk first, each behind a switch with the managed implementation still
present, and each driven on hardware before the next starts. Seam 4 was built (2026-12-16) straight after seam 3,
both waiting on hardware together. Seam 3 was built (2026-12-16) while seams 1 and
2 still wait for their ARM64 run, as seam 2 was built ahead of seam 1. Seam 2 was built before seam 1's hardware run
(2026-12-01, on its own branch), so that it is ready the night seam 1 passes; it merges only after that:

| Order | Seam | Replaces | Stays in .NET |
|---|---|---|---|
| 1 | `IConsoleScanner`, `IConsoleReachabilityProbe`, `IConsoleWakeCoordinator` | the SRCH probe and LAN wake | mDNS; cloud wake |
| 2 | `IConsoleRegistrar` | PIN pairing | the pairing UI and the credential store |
| 3 | `IStreamingSessionSource`, LAN route | `HalyardStreamingSession`, Takion, stream crypto | `SessionController`, `AdaptiveBandwidthController`, media, input |
| 4 | `IAccountConsolePairing` and the account route (`AccountRouteSession`, `HalyardAccountConsoleSession`) | the 9303 transport, rendezvous, account registration | `Ripcord.Cloud.Halyard`, which drives the engine's rendezvous calls the way `RipcordKit/Cloud` does |

The switch is a developer setting, never a user-facing control, because the standing rule is that no
user-visible control is inert. **Since 2026-12-16 the Rust engine is the default** for all four seams: unset,
`rust` or an unknown value is Rust, and `RIPCORD_ENGINE=managed` asks for the managed engine. (Before then it was
the reverse.) It is read once, in `HalyardAppServices.Create`. When the Rust engine can't load, the app falls back
to managed and the pairing trace (`RIPCORD_TRACE_PAIRING=1`) says why; the trace records the choice either way. `ProtocolLab` has the same
switch (`--engine managed|native`, since 2026-12-01), so a command run once each way compares the two engines.
It covers each seam as the seam lands (`discover` for seam 1) and `replay`, through the engine's demuxer. Unlike
the app it never falls back: native on a command without a native implementation, or with no engine to load,
is an error.

The shell goes through the seams and nothing else. `SessionPage`'s three `Ripcord.Protocol.Halyard*` imports and the
App's direct references to those projects were stale, and both went on 2026-09-30. Since 2026-12-01
`ShellSeamTests` holds it: no file in `Ripcord.App` names a `Ripcord.Protocol.*`, `Ripcord.Cloud.*` or
`Ripcord.Engine.*` namespace, and the App project references none of those projects.

**Exit:**

- The 1.0 hardware checklist passes on the native engine, on x64 and ARM64.
- The recorded LAN figures hold: 1080p60 at 0.4% loss and about 23 Mb/s, with demux to present at or
  under 18 ms.
- One release ships with native as the default and managed as the fallback. (The default flipped on
  2026-12-16, ahead of the checklist, so that the checklist and the ARM64 runs test what players get, and new
  work stops having to be balanced across two engines.)

**Then:** the managed engine leaves the App's graph, and the `Ripcord.Protocol.Halyard*` projects are
reduced to what the Rust path still needs. **Amended 2026-12-16:** there is no release with managed as the
fallback, and the .NET derivations are not kept as a test-only twin; see "Retiring the managed engine".

### Retiring the managed engine (decided 2026-12-16)

**The decision.** The managed engine is no longer maintained, so it is not a fallback: a fallback nobody works
on would run a different app (no pairing from another network, the v2 control plane frozen) and draw bug
reports about code nobody is changing. When the Rust engine can't load, the app says so plainly. The managed
code stays in git history, and the last commit that has it gets a tag. The ARM64 run replaces the
one-release-fallback step as the gate.

**What stays in .NET either way.** The PSN cloud tier (`Ripcord.Cloud.Halyard`: OAuth, the console list, the
cloud wake, the rendezvous signaling), mDNS, and whatever the Rust path calls into below the app. The cleanup
removes what the Rust path does not reach; it does not remove projects wholesale.

**The inventory (2026-12-16, a type-reference trace, not a build).** The three managed protocol projects hold
about 15,100 lines. Rooted in everything else, with the managed seams (`HalyardConsoleScanner`,
`HalyardReachabilityProbe`, `HalyardConsoleWakeCoordinator`, `HalyardConsoleRegistrar`, the engine switch) and
the managed branches' entry points cut:

| Area | Still reached | Unreached |
|---|---:|---:|
| `Common/Control` | 1,242 | 575 |
| `Common/Crypto` | 1,661 | 1,590 |
| `Common/Discovery` | 595 | 0 |
| `Common/Input` | 0 | 346 |
| `Common/Streaming` (FEC, demux) | 0 | 990 |
| `Takion` (with Senkusha) | 0 | 2,572 |
| `Protocol.Halyard/Discovery` | 1,406 | 272 |
| `Protocol.Halyard/Session` | 334 | 2,501 |
| `Protocol.Halyard/Transport` | 686 | 369 |
| **Total** | **5,924** | **9,215** |

- **Unreached:** the managed session and its factory, Takion and Senkusha, the stream demuxer and FEC, input
  packing, the `/sess` control-message codec, the packet and stream crypto, the v1 and v2 session crypto, RPCS,
  the session token, the PIN registration client and pairing service, and the session control channels.
- **Still reached:** the registration crypto and the pairing record (the format stored credentials are kept
  in), the control field crypto and KDF, the control association used by account pairing, LAN discovery and
  the search and wake clients, `HalyardConsoleCandidates`, the datagram registration transport (for
  `DefaultRouteAddress`), the device identity and the interop constants. This is an upper bound: two hosts,
  `HalyardAccountConsoleSession` and `HalyardAccountConsolePairing`, hold an engine branch and a managed
  branch in one file, and the trace counts both. Removing the managed branches will shrink it.

**What has to happen before anything is deleted:**

1. **Move the capture-grounded tests to the engine.** This is the real loss to avoid. The .NET suite checks
   derivations against our own captures through about a dozen fixtures (control crypto, registration crypto,
   stream packets and keys, the account key path and transport, FEC frames, the no-PIN correlation sweep, and
   the v2 key schedule and envelopes); the engine reads one (`v2_control_key_vectors.json`), and the C core
   none. A second implementation only agrees with the first; a capture is what the console did. Each fixture
   gets an engine test (self-skipping, through `testing::captures`) before the .NET test that reads it goes.
2. **Decide `v2-control.kat`.** The C core checks every record kind in the other eight vector files. Nothing
   but .NET reads this one, so once .NET goes, the parts of the v2 control plane no capture covers (the
   envelope sealing, RPCS framing, the HMACs) are checked only against themselves. Step 1 narrows that; the
   rest is accepted, recorded here when it is.
3. **The ARM64 run** of the seams on the Rust default.
4. **Then, on its own branch:** remove the managed branches in the app layer; delete what the trace calls
   unreached, and the tests that cover only it; drop `--engine managed` from `ProtocolLab`; tag the last
   commit with the managed engine; rerun the trace on the result.

**Brought forward (2026-12-21).** Part of step 4 was done ahead of steps 1 and 3, because waiting had a cost:
the PS4 account wrap was corrected in the engine and the .NET copy of it was not, so CI's vector diff failed
and the fallback would have run a derivation known to be wrong.

- The engine switch is gone. `HalyardAppServices.Create` builds the Rust seams only, `RIPCORD_ENGINE` is read
  by nothing, and a library that can't load is a start-up message (`EngineUnavailableException`), not a
  fallback. There is no opt-out before the ARM64 run: a fault found there is fixed in the engine.
- The .NET vector generator and its CI step are removed. That settles step 2 as recorded there:
  `v2-control.kat` is checked against the one capture fixture the engine reads and otherwise against itself.
- `ProtocolLab` runs the Rust engine by default; `--engine managed` stays for comparison runs until step 4.
- The managed code is still in the tree, unreachable from the app, with its tests. The .NET PS4 account wrap
  (`HalyardRegistrationKdf`) is known to be wrong and is not being fixed; it goes with the rest.

### Phase 5 and on — iOS and iPadOS, Linux, Android

Each gets its own plan file, in the shape of `macos-plan.md`, when it starts.

- **iOS and iPadOS** extend RipcordKit to a multi-platform framework. *Started 2026-09-27* in
  [`ios-plan.md`](ios-plan.md), with Apple TV and a watch remote beside them: RipcordKit builds for iOS and tvOS,
  over the engine built per SDK rather than an XCFramework for now, and one app target runs on all three.
- **Linux** starts with two decisions: the toolkit (GTK4 and libadwaita, or Qt and Kirigami) and the
  shell's language. Neither affects the engine or any phase before Linux. If the shell is Rust, it can
  depend on `ripcord-net` and `ripcord-cloud` directly rather than through the C ABI.
- **Android** starts with one: JNI stubs over the C ABI, or UniFFI. Everything above the engine is
  Kotlin, and the cloud tier is `ripcord-cloud`.

## The console ports

**The ports do not shape this architecture.** Retro consoles are a much smaller audience than the
first-class platforms, and their toolchains are the least stable part of the project, so they do not get
a veto over the engine's language or design.

- **`libripcord` becomes the ports' core.** It keeps its tests, its fuzz harnesses and its CI job. It
  gets fixes, and new protocol work only when a port needs it and someone is working on that port.
  It no longer promises parity with the first-class clients.
- **The ports keep their own version lines.** `ps3-v1.0` stays published as the reference build of the
  PS3 port as it was made.
- **Moving a port onto the Rust engine is a later, per-port decision.** The 3DS and Vita have community
  Rust targets. The PS3 has had a tier 3 target (`powerpc64-sony-ps3`) since 5 September 2026,
  with `core` and `alloc` only, nightly, and a post-link patcher. Because the engine is sans-IO, a port
  would supply its own I/O and link the protocol crate. Whether that is worth doing is for when a port
  is next worked on, not now.
- **When the last port moves or is retired, `libripcord` is retired.** Until then it stays.

## What each client must agree on

With the session lifecycle and the Presentation layer written again in each ecosystem, what has to stay
shared is **what is true**, not the code that says it. `Ripcord.Presentation` holds lessons learned on
hardware: "asked remotely" is not "woken", a failure names its cause, and a paused scene is not a dead
console.

- **A behaviour contract, `docs/session-contract.md`.** It maps the engine's facts (the stages, the end
  reasons, the stats clocks) to what a person must be told, as a table with no wording, since wording is
  each platform's own. It is the file a new client is written from.
- **One scripted console for every client's tests.** The Rust port of the scripted console, exported
  behind `ripcord-ffi`'s test feature, drives the same scenarios in every host's suite. A scenario added
  once (a refused passcode, a console that closes mid-stream) is then checked by every client.

## The cloud tier

This is the duplication this plan does not remove. It is about 2,700 lines of HTTPS and JSON, it changes
rarely, and each platform's own sign-in tools matter to how the app feels. Windows keeps
`Ripcord.Cloud.Halyard`; Apple keeps `RipcordKit/Cloud`, which is done.

**Linux and Android share a `ripcord-cloud` crate in the engine workspace.** That makes three cloud
implementations rather than four, and keeps JSON parsing in Rust. Its test is the Mac's: request bodies
compared byte for byte against what the .NET code sends.

The crate does the HTTPS, the JSON, the push WebSocket and the signaling. It does not own sign-in: the
OAuth redirect is shown by each shell with its platform's own tool (a Custom Tab on Android, the portal
or the default browser on Linux), and the crate receives the result. It keeps to the engine's rule of no
async runtime, so its HTTP and WebSocket clients are blocking ones run on a host thread. It is built when
the first of Linux or Android starts, not before.

## Risks

- **Rewriting a core that works.** The C core reached hardware parity on the Mac this week. The mitigations
  are the gate in Phase 1, the same test vectors, differential testing against the C core, and the Mac
  switching only when Phase 2 exits.
- **Two engines during the transition.** For a while, the Mac's in-flight protocol work lands in C and is
  then ported. The rule in Phase 3 keeps that window short.
- **Windows regressions in a client that already works.** This is why Phase 4 holds 1.0 until it is done,
  moves one seam at a time, keeps both engines switchable and has `ProtocolLab` A/B runs. (Until the managed
  engine retires: after that, the ARM64 run and hardware are the check.)
- **Sequencing loses its second implementation** once the C core is no longer maintained in step. That
  is accepted deliberately: the second implementation was never independent. The scripted console and
  hardware runs replace it and have to keep up with new work.
- **The C ABI becomes the most depended-on file in the project.** Rules 1 to 4 exist for this.
- **Panics as a denial of service.** Safe Rust turns a trusted-length bug into a panic instead of memory
  corruption, which is the point, but a panic reachable from the network still ends a session. Rule 5 and
  the fuzzers treat any panic as a bug.

## Independence

Nothing here changes the rules. Rewriting this project's own C and C# in Rust is porting within one
project, which `CONTRIBUTING.md` permits explicitly. Other projects' implementations of this protocol stay
out, in Rust as in any other language, and new protocol behaviour is still derived from this project's
own captures and spec before it is written anywhere.

## Decisions (settled 2026-09-25)

| Question | Decision |
|---|---|
| What shapes the architecture | **The first-class platforms**: Windows, macOS and Linux now; iOS, iPadOS and Android later. The console ports do not |
| The engine | **One engine for every first-class client, in Rust**, sans-IO, with `std`. Subject to the Phase 1 gate; if the gate fails, the C core is the engine |
| What the ports get | **`libripcord`**, limited to fixes and port-driven work. Moving any port to the Rust engine is decided per port, later. `ps3-v1.0` stays published |
| When Windows moves | **Before 1.0** (amended 2026-11-30; was "after 1.0"), straight onto the Rust engine, one seam at a time |
| When the Mac moves | **At Phase 2's exit**, by relinking. It keeps building on `libripcord` until then |
| The reference implementation | **The Rust engine** (amended 2026-11-30; was the .NET code). It generates the vectors once `ripcord-kat` takes that over |
| What keeps two implementations | **Derivations**: the engine defines them and writes the vectors; every other shipping implementation checks against them, and the engine against our captures (amended 2026-12-16; was "and a .NET second implementation"). **Sequencing**, the v2 control plane's included, lives in the Rust engine only |
| Symmetric crypto | **RustCrypto** |
| Key agreement | **The OS's where it has one**: CryptoKit on Apple, CNG on Windows; RustCrypto on Linux and Android. Each backend passes the known-answer vectors on its own platform in CI |
| mDNS | **Each platform's native service** |
| The Linux and Android cloud tier | **One shared crate, `ripcord-cloud`**, built when the first of the two starts |

**Deferred, on purpose:**

| Question | Decided in |
|---|---|
| Kotlin's route to the engine: JNI stubs or UniFFI | The Android plan |
| The Linux toolkit (GTK4 and libadwaita, or Qt and Kirigami) and the shell's language | The Linux plan |

Neither affects the engine, its C ABI, or any phase before that platform starts.
