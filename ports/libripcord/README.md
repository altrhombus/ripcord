# libripcord — the portable protocol core

The PS5 Remote Play protocol in portable C99, shared by every Ripcord port. No console SDK, no platform
headers, no `#ifdef` naming a target.

It is the console ports' core. The first-class clients run the Rust engine
([`docs/engine-plan.md`](../../docs/engine-plan.md)), which presents this core's contract
(`client/halyard_client.h`). This core keeps its tests, its fuzz harnesses and its CI job, and takes fixes and
the protocol work a port needs. It does not promise parity with the first-class clients, and it is retired
when the last port moves off it or is retired.

The Rust engine is the reference implementation: it writes the known-answer vectors this core checks itself
against, and `engine/ripcord-diff` tests the engine differentially against this core.

Older records call it `ports/common`, its path until 2026-09-24. The macOS client
([`docs/macos-plan.md`](../../docs/macos-plan.md)) used it until 2026-09-26, when it moved to the Rust engine.

It was extracted from the [3DS port](../ripcord-3ds), where 71 of 88 source files referenced no operating
system. The coupling was three libctru calls in three files, plus sockets.

## What's here

```
crypto/     AES-128, SHA-256, HMAC, GCM/GMAC, cipher modes, the ECDH seam
halyard/    the control KDF, field IV derivation, field ciphers, registration (PIN and account), the account seed
session/    /sess/rgst (PIN and account), /sess/init -> /sess/ctrl, the binary control channel, launchSpec, pairing records;
            halyard_dgram*.c, the UDP 9303 control transport (prelude, chunks, association, pump) the
            account route and internet play share, and halyard_dgram_session.c, what the session layers
            need from it (the control session's byte pipe, the rgst exchange, a rendezvous leg);
            halyard_wan_candidates.c, which candidates an internet connect offers and which of the
            console's it talks to
discovery/  the SRCH probe and its response parser, and the LAN wake datagram
takion/     the SCTP-over-UDP transport: handshake, DATA/SACK, reassembly, senkusha, key negotiation
stream/     A/V framing, Cauchy Reed-Solomon FEC over GF(2^8), packet crypto, frame reassembly
input/      controller state -> input packet
net/        rc_tcp.c, a minimal TCP client; rc_udp.c; rc_stun*.c, the STUN reflexive-address client and
            the NAT classification (rc_stun_mapping.c)
util/       base64, hex, text/header parsing, logging, program-dir resolution
platform/   rc_platform.h - the seam, and the ONLY thing here that names an OS
tests/      the host-side known-answer suite (4,702 assertions on 2026-09-25), plus the host seam implementation
tools/      gen_constants.py, udp_link_test_sender.py, build-mbedtls.sh + its minimal config
```

Dependency direction matches the dotnet client's: `halyard/` depends on `crypto/`, never the reverse, and
`crypto/` knows nothing about PlayStation. `discovery/` and `net/` answer network questions, not protocol
ones, and depend on neither.

## The seam

[`platform/rc_platform.h`](platform/rc_platform.h) is the complete list of what this core asks of an OS: a
monotonic millisecond clock, a sleep, a high-resolution tick, and a CSPRNG. Sockets are not in it. They are
called as plain BSD names, and vitasdk ships POSIX socket headers whose names also link. The header records
what that does and does not settle.

The rule: nothing goes in that header that only one platform needs. A seam earns its place by having at least
two real implementations. Anything a single port wants belongs in that port's tree, reached through a callback
the port installs. That is how the media path works, and why decode, audio and present are absent from the
seam.

Three implementations have been written. Two are in this tree:

| | |
|---|---|
| `ports/ripcord-3ds/source/platform/rc_platform_3ds.c` | libctru — the hardware-verified one |
| `tests/rc_platform_host.c` | plain POSIX, for the host tests |
| *`rc_platform_vita.c`, on the Vita branch* | vitasdk — compiles and links; never run |

The third is not in this tree and arrives when that port does. Two findings below came from it: sockets need
no seam, and `inet_aton` is a BSD extension, not C99.

The host implementation is what makes this a seam: the host build notices when a "portable" file grows a
dependency on a console.

## Building and testing

No console, no cross-compiler, just a C compiler:

```sh
# 1. Generate the known-answer vectors from the Rust engine (from the repo root)
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors

# 2. Run them
make -C ports/libripcord/tests

# 3. Compile EVERY portable file, including the ones no runner links
make -C ports/libripcord/tests compile

# 4. Fuzz the parsers that face the network (see "Fuzzing" below)
make -C ports/libripcord/tests fuzz-replay                 # any compiler, ASan+UBSan
make -C ports/libripcord/tests fuzz-run FUZZ_CC=clang      # needs a clang with libFuzzer
```

`make compile` exists because the runners stop at the socket boundary. Without it `net/rc_tcp.c`,
`session/halyard_control_session.c`, `takion/takion_reliable_channel.c` and parts of `util/` were compiled
only by the cross-compiler, and that is the set where a platform assumption hides. It found two: `inet_aton`
is a BSD extension, not C99 (vitasdk's documented helper is `sceNetInetPton`), and `clock_gettime` needs an
explicit `_POSIX_C_SOURCE` under strict `-std=c99`.

The ECDH backend needs no package installed. `rc_ecdh.c` delegates P-256/P-521 to Mbed TLS (see
`crypto/rc_ecdh.h` for why), and `tools/build-mbedtls.sh` builds only its ECP/MPI layer, five translation
units, from a pinned, SHA-256-verified 2.28.8 release into a gitignored directory. Nothing third-party is
vendored into this tree, on the same reasoning that keeps the interop constants generated, not copied.

| `ECDH_BACKEND` | Effect |
|---|---|
| `local` (default) | Builds the pinned ECP/MPI layer as above |
| `mbedtls` | Links a system `libmbedcrypto` |
| `none` | Skips the ECDH cases; `ecdh_test` reports a skip and exits 0 |

A build can supply its own backend. Defining `RC_ECDH_EXTERNAL_BACKEND` compiles only the backend-neutral
half of `rc_ecdh.c`, and the build provides the five backend entry points itself. The macOS client did this
with CryptoKit, checked by running this tree's `tests/ecdh_test.c` against it. The seam stays for any port
whose platform has its own implementation.

The version is pinned to 2.28.8 because that is what devkitPro packages as `3ds-mbedtls`: one version, one
`rc_ecdh.c`, two ports.

## Fuzzing

This core parses bytes from the LAN and from a console, much of it before anything is authenticated:
discovery replies from whatever answers a broadcast, the Takion handshake, SACK, DATA and reassembly, and the
stream headers. It is C, so a length it trusts is a memory-safety bug. `tests/fuzz/` has one harness per
surface:

| Harness | Reaches |
|---|---|
| `fuzz_discovery.c` | The SRCH reply parser |
| `fuzz_takion.c` | Message framing, every handshake chunk, SACK, DATA, and a reassembler that lives across datagrams |
| `fuzz_control.c` | The `/sess/ctrl` byte stream and every Takion control-message parser |
| `fuzz_stream.c` | Stream headers, frame assembly and FEC recovery, with the passthrough crypto seam so it also reaches what an authenticated console could drive |
| `fuzz_stun.c` | The STUN Binding Response parser - the one surface that faces the open internet rather than the LAN |
| `fuzz_account.c` | Account pairing: the console's `customData1` seed, and the `/sess/rgst` reply - completeness (`halyard_dgram_http_complete`, the one check), split, decrypt, pairing-record parse |
| `fuzz_dgram.c` | The 9303 prelude and chunk parsers, HTTP completeness, and an association fed datagrams in every phase - what the internet path's control plane and A/V hole-punch read before anything is authenticated |
| `fuzz_wan.c` | Candidate addresses as the cloud tier hands them over, unterminated fields included, and the choice between them |
| `fuzz_rendezvous.c` | The control session over the 9303 byte pipe: frames arriving as datagram payload in any split, a raw datagram or a Close between them, the parser, resync and field decrypt behind it |

Stateful harnesses read their input as a sequence of length-prefixed records, one per datagram
(`fuzz/fuzz_input.h`), so a second packet can find the state the first one left.

There are two modes because Apple's clang ships the sanitizers but not libFuzzer. `fuzz-replay` links each
harness against `fuzz/replay_main.c`, a deterministic driver that is not a fuzzer. It proves every harness
runs cleanly under the sanitizers on every host and replays a crash file found elsewhere. `fuzz-run` is the
coverage-guided run, and CI does it on Linux for 60 seconds per harness.

## The interop constants are generated, never copied

`engine/data/halyard-v1-constants.json` is committed under a specific, narrow
argument in the repository `NOTICE`, made once about one file. This tree keeps **no copy**:
`tools/gen_constants.py` reads that one file at build time and generates a C translation unit into a
gitignored `build/`. A second checked-in copy would quietly turn one bounded exception into two, and the
second would carry no argument at all. Everything under `tests/vectors/` is generated and gitignored on
the same reasoning.

## Not part of `Ripcord.slnx`

`dotnet build` cannot build this and never will. Sharing a repository with Ripcord buys shared specs, shared
constants and shared test vectors. It does not mean sharing a build system with cross-compilers for other
CPUs and other operating systems.
