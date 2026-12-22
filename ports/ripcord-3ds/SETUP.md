# ripcord-3ds — setting up a Linux build box

A Linux box can drive the whole loop: generate vectors, verify the C on the host and cross-compile the
`.3dsx`. This is what that takes, in order.

## 1. Getting the tree across

This is a direct copy of the working directory, not a clone, so the gitignored material comes along.

**Decide about the captures folder.** A wholesale copy brings `docs/protocol/captures/` (real captures,
session keys and account identifiers) onto another machine. None of this work needs it: the tests that read it
self-skip when it is absent, and `ports/ripcord-3ds` never touches it. Exclude it unless you have a specific
reason:

```sh
rsync -av --exclude 'captures/' --exclude 'bin/' --exclude 'obj/' \
    /path/to/ripcord/ user@linuxbox:~/ripcord/
```

**Drop `bin/` and `obj/`.** They carry Windows-built artifacts and baked-in probing paths, and a stale `obj/`
lets a build appear to succeed while reusing generated files instead of running codegen. If you have already
copied them:

```sh
find ~/ripcord -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
```

<details>
<summary>If a future setup ever starts from <code>git clone</code> instead</summary>

A clone does **not** produce a buildable tree. `docs/` is gitignored in full, and
`Ripcord.Protocol.Halyard.Takion` compiles `docs/protocol/*.proto` at build time via Grpc.Tools. Without them
you get:

```
error CS0246: The type or namespace name 'Avstream' could not be found
error CS0246: The type or namespace name 'ControlMessage' could not be found
```

which names types, not missing files, several projects downstream of the cause. The spec and `ROADMAP.md`
would be missing too. Copy them out of band, and never `git add -f` them through a branch: those ignore rules
are the publication-review gate.

</details>

## 2. Toolchain

Install instructions drift; check <https://devkitpro.org/wiki/Getting_Started> against what follows.

### devkitPro (Debian / Ubuntu)

```sh
wget https://apt.devkitpro.org/install-devkitpro-pacman
chmod +x install-devkitpro-pacman
sudo ./install-devkitpro-pacman

sudo dkp-pacman -Syu
sudo dkp-pacman -S 3ds-dev        # devkitARM, libctru, 3dsxtool, picasso, tex3ds
```

Then pick up the environment (or log out and back in):

```sh
source /etc/profile.d/devkit-env.sh
echo "$DEVKITPRO $DEVKITARM"      # expect /opt/devkitpro /opt/devkitpro/devkitARM
```

`ports/ripcord-3ds/Makefile` hard-errors if either variable is unset.

**Required since Phase 6a:** the ECDH backend, the one primitive the port does not implement itself (see
`source/crypto/rc_ecdh.h`).

```sh
sudo dkp-pacman -S 3ds-mbedtls
```

The host-side test runner builds for this machine, not the 3DS, and needs its own copy:

```sh
sudo apt install libmbedtls-dev
```

The two are different majors: devkitPro ships 2.28.x, Debian ships 3.6.x, and 3.x moved several struct fields
behind `MBEDTLS_PRIVATE`. `rc_ecdh.c` uses only the function-level `mbedtls_ecp_*` / `mbedtls_mpi_*` API,
which is stable across both, and extracts the shared X via `mbedtls_ecp_point_write_binary`. If you need a
field 3.x has hidden, add another write_binary-shaped detour and do not define `MBEDTLS_ALLOW_PRIVATE_ACCESS`.

Neither package is needed to build the rest of the port. `make ECDH_BACKEND=none` (either makefile) drops
both, and the ECDH runner then reports a skip and exits 0.

### .NET SDK

Needed only to run the managed test suites (step 5 in section 3). The vectors come from the Rust engine's
`protocol-lab` (step 1), which needs `cargo`. This file does not cover installing it. There is no
`global.json`, so any 10.0 SDK works.

```sh
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
export PATH="$HOME/.dotnet:$PATH"   # add to your shell profile
dotnet --version                     # expect 10.0.x
```

### Host C toolchain

```sh
sudo apt install build-essential python3   # gcc, make, and the constants generator
```

## 3. Verify the setup

Run these in order. Each one is a gate. Do not skip ahead when one fails.

```sh
# 1. The engine builds and the vector emitter runs. It writes four files, not one.
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors
#    expect: wrote ports/libripcord/tests/vectors/control-crypto.kat
#            kdf=80 ctxkey=21 iv=13 mode=33 field=14  (ps4 tables present)
#            wrote .../stream-crypto.kat    gmac=9 streamkdf=4 packetnonce=12 packettag=12
#            wrote .../session-crypto.kat   ecdhpub=6 ecdhshared=8 ecdhsig=4 streamkeys=8
#            wrote .../control-proto.kat    sessionreq=5 sessionreply=5

# 2. The C compiles and agrees with it - ten runners, no hardware involved.
make -C ports/libripcord/tests
#    expect: self-test: AES-128 matches FIPS-197 C.1
#            171 / 24 / 53 / 61 / 65 / 2654 / 58 / 31 / 44 / 71 passed, 0 failed  (3,244 total)
#    if ecdh_test says "skipped: built without an ECDH backend", libmbedtls-dev is missing

# 3. The cross-compile produces seven homebrew binaries...
make -C ports/ripcord-3ds
#    expect: ripcord-3ds.3dsx, -linktest, -discovery, -session, -takion, -connect, -mvdreplay

# 4. ...and the modules that have no .3dsx of their own still compile for ARM11.
make -C ports/ripcord-3ds crosscheck
#    expect: all app-less modules compile clean for ARM11

# 5. Optional sanity on the managed suites.
dotnet test clients/windows/tests/Ripcord.Protocol.Halyard.Tests/Ripcord.Protocol.Halyard.Tests.csproj
#    expect: all pass, with skips where the captures folder is absent
```

Steps 2 and 3 have been run against a real devkitPro install. Fixes made getting there:
- A naming collision between the SHA-256 context typedef and the one-shot hash function in
  `source/crypto/rc_crypto.h`/`rc_sha256.c`, which is illegal in C. The function is now `rc_sha256_hash`.
- libctru's headers need `-isystem`, not `-I`, so this project's `-Werror -Wconversion -Wsign-conversion`
  policy is not applied to code it does not own.
- Two build products using an order-only prerequisite on the same directory target make GNU Make see a
  dependency cycle, and it silently drops the directory creation. The link then fails with "No such file or
  directory" for a directory that was never created. Each recipe in both Makefiles now runs `@mkdir -p $(@D)`
  itself.

## 4. The daily loop

```sh
make -C ports/libripcord/tests           # after any change under source/ — fast, no hardware
make -C ports/ripcord-3ds            # when you want a .3dsx to try on hardware
make -C ports/ripcord-3ds mvdreplay  # just the offline decoder harness
```

**Decoder work does not need a console.** Set `dumpvideo=1` in `pairing.txt`, run `ripcord-3ds-connect.3dsx`
once, and it writes the H.264 elementary stream to `video.264` beside the .3dsx. Put that next to
`ripcord-3ds-mvdreplay.3dsx` for a two-second edit/run loop on identical bytes, with no network, no keys and
no session to time out.

The replay checks its own input on load and prints `frame_num gap(s)`. Trust that line: ffmpeg conceals gaps
silently, so a damaged capture still decodes perfectly on a PC. The dump buffers in RAM and writes once, after
the media window closes.

`ffmpeg -i video.264 frame%03d.png` is the ground truth for what MVD is supposed to produce.

Regenerate vectors only when the engine's crypto changes:

```sh
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors
```

The `.kat` files are deterministic, so an unexpected diff there means the crypto changed.

## 5. The plan from here

Wi-Fi is not the blocker it was assumed to be: `ftpd` sustained ~10 Mbps, dipping to 8 and peaking near 13.
The console's bottom rung is 640×360 @ 60, which wants roughly 1.5–3 Mbps.

**Phase 0 — first green build. Done.** Step 2 (host KAT runner, 171/171) and step 3 (ARM11 cross-compile) both
pass, so the control-plane crypto is correct in C.

**Phase 1 — first boot. Done.** `ripcord-3ds.3dsx` booted on a real New 3DS: all self-consistency checks
passed, and `source/app/main.c` measured 1000 field encryptions in 25 ms, about 25 µs each (ARM11 @ 804 MHz,
`osSetSpeedupEnable(true)` in effect). One field encryption is one HMAC-SHA256 (IV derivation) plus one
AES-128 block, and a connect uses five (RP-Auth, RP-Did, RP-OSType, RP-StartBitrate, RP-StreamingType), on the
order of 125 µs in total. This is not a measurement of the A/V stream cipher (AES-128-CTR, per packet, not per
field). That was measured later: see item 1 of "Architectural research still owed".

**Phase 2 — confirm the link properly. Done**, with one caveat about what "busy" measures.
`source/linktest/main.c` (build with `make -C ports/ripcord-3ds linktest`) brings up libctru's SOC service and
listens for 1426-byte UDP payloads with sequence numbers, printing goodput, sequence-gap loss and p99
inter-arrival jitter per stage. It pairs with `tools/udp_link_test_sender.py <3ds-ip>`, which ramps 1→12 Mbps
in five-second stages.

The first run (2026-08-12) measured the harness, not the link. p99 landed within a few hundred microseconds of
~16,850 µs or ~33,400 µs on every stage, idle and busy alike: one and two vblank periods at 60 Hz, because the
receive drain shared a loop with `gspWaitForVBlank()`. It also produced a false ~2 Mbps ceiling. The drain now
polls continuously and the HUD redraws on its own ~10 Hz clock.

The second run (2026-08-12), against the fixed harness, is the answer. Idle goodput scales with target rate
and reaches ~10.4 Mbps at the 12 Mbps stage, consistent with the `ftpd` figure. At the bottom rung's target,
idle loss is 2.16% at 2 Mbps and 4.33% at 3 Mbps. With Y toggled on (simulated CPU load) loss roughly
quadruples at the same rates, to 9.68% at 2 Mbps and 17.93% at 3 Mbps. Above ~5 Mbps busy goodput flattens
around 3–3.4 Mbps whatever the target, with loss past 70% at the top of the ramp, while idle keeps climbing
toward the ~10 Mbps ceiling. CPU contention on this core costs UDP receive throughput.

What this does not settle: `spin_busy_work()` burns a flat ~8 ms once per outer-loop pass, a crude proxy for
contention and not a model of MVD decode. The direction of the finding holds. The ~3.3 Mbps busy ceiling is
shaped by the synthetic load's duty cycle and predicts nothing about real decode. Under high loss a dropped
run of packets shows up as one large gap between survivors, so jitter and loss are correlated in the busy
stages.

**Phase 3 — sockets and discovery. Run and confirmed on real hardware (2026-08-12).** A PS5 was found both
awake and resting, with `host-type`, `host-name`, `host-id` and `system-version` all parsing, so the SRCH wire
format holds in both console states.

The first run failed, and the bug was ours. `bind()` returned `EINVAL` (errno 22) before a packet went out:
the socket bound port 0, and the 3DS SOC service rejects a zero port. Discovery now binds a fixed port (9310,
retrying up to 9313) and logs which it got. A console answers SRCH to whatever source port the probe came
from, so any nonzero port works. Host vectors cannot catch this class of fault, an idiom that is right on the
reference platform and invalid on the target: no vector exercises a socket.

`source/discovery/halyard_discovery.h`/`.c` implements the wire format from
`docs/protocol/ps5-local-discovery.md`, a plain-ASCII exchange shaped like HTTP status lines but not real
HTTP: a `SRCH * HTTP/1.1` CRLF-terminated broadcast on UDP 9302 (PS5) or 987 (PS4), answered `HTTP/1.1 200 Ok`
(awake) or `HTTP/1.1 620 Server Standby` (resting) with `host-id`/`host-type`/`host-name`/`system-version`
header-like fields. `host-request-port` is deliberately not parsed (see section 6).

The parser has no socket knowledge, so `tests/discovery_test.c` checks it on the host with no vector file: the
test's literal strings are transcribed from the spec's request, response and standby examples. 24 cases pass,
covering the spec's worked examples, a PS4-profile response, missing and defaulted fields, mixed-case header
names and a datagram truncated before its trailing blank line.

`source/discovery/main.c` (build with `make -C ports/ripcord-3ds discovery`) is the on-device half. It
broadcasts SRCH for both console families and lists every distinct console, deduplicated by host-id, that
answers within a four-second window. The window is generous because a resting console answers slowly.

**Phase 4 — `/sess/init` -> `/sess/ctrl`. Run and confirmed on real hardware (2026-08-12), first try.**
Against a real PS5:

```
/sess/init -> 200
/sess/ctrl -> 200
ctrl message type 0x0005, 1 bytes
session ready (17-byte session id)
ctrl message type 0x0017, 9 bytes
ctrl message type 0x0016, 2 bytes
requested rest mode
rest mode acknowledged
ctrl message type 0x0003, 4 bytes
```

`/sess/ctrl -> 200` means the console accepted all five encrypted `RP-*` fields, so the Phase 0 control-plane
crypto (the KDF, the per-field IV, the AES-128-CFB field cipher, the running counter and the hardcoded codec
selector 2) is correct against real hardware. The binary control channel then framed correctly (17-byte
session id), and a Y press round-tripped rest mode (`0x0050` -> `0x8050`) and closed the session cleanly.

Four message types arrived that this port does not model:

| Type | Payload | Status |
|---|---|---|
| `0x0005` | 1 byte | Known to the .NET side as the login/"you may stream" signal; the payload size is new, and `source/session/main.c` only special-cases `0x0004` so this fell through to the generic log |
| `0x0016` | 2 bytes | **Unknown to both implementations** |
| `0x0017` | 9 bytes | **Unknown to both implementations** |
| `0x0003` | 4 bytes | **Unknown to both implementations**, arrived after the rest-mode ack |

The framing skipped each cleanly, which is itself a check on `halyard_ctrl_message.c`. Their meanings are open
questions.

This phase was ported from the project's own reference implementation, which needs no independence boundary
(CONTRIBUTING.md's independence section says so).

**A doc correction surfaced during this phase.** `docs/protocol/ps5-session-transport.md` (and every doc file
that repeats it) describes the persistent binary control channel as `RPCS`-magic framing. That was superseded
on 2026-08-03 (`cap50`): no `RPCS` magic appears on the wire. The format is an 8-byte
header (`u32` BE payload length, `u16` BE type, `u16` BE reserved(0)) with no magic.
`source/session/halyard_ctrl_message.c` implements it. The transport document has since been corrected: the
`RPCS` frame is the v2 control plane's ("What rides inside a `0x02` chunk").

**What's implemented**, with host-side tests in `tests/session_test.c` (53 cases) that need no hardware and no
vector file:

- **The control-listener arm probe** (`source/session/halyard_control_arm.c`). The console does not keep its
  TCP control port (9295) open continuously. A 4-byte UDP `SRC3`/`SRC2` probe opens it briefly, and one probe
  covers both `/sess/init` and the `/sess/ctrl` reconnect that follows.
- **The `/sess/init`/`/sess/ctrl` HTTP-like request builder and response parser**
  (`source/session/halyard_sess_request.c`). GET, header-only, hand-built. `/sess/init` presents
  `RP-Registkey` as plaintext hex and gets `RP-Nonce` back. `/sess/ctrl` is served `Connection: keep-alive`
  and becomes the persistent binary channel.
- **The five encrypted `/sess/ctrl` fields** (`source/session/halyard_sess_fields.c`): `RP-Auth`, `RP-Did`,
  `RP-OSType`, `RP-StartBitrate`, `RP-StreamingType`, at counters 0-4 of the running per-connection counter
  (see section 6). `RP-Auth`/`RP-Did`/`RP-OSType`'s plaintext shapes are wire-confirmed `[V]`;
  `RP-StartBitrate`/`RP-StreamingType`'s 4-byte-little-endian encoding is `[X]`: it appears in no verified
  vector, only in shipped (untested) behaviour.
- **The binary control-channel frame** (`source/session/halyard_ctrl_message.c`), in the corrected format
  above.
- **The on-device orchestrator** (`source/session/main.c`, build with `make -C ports/ripcord-3ds session`):
  arm, connect, `/sess/init`, derive the control key via `halyard_control_field_init` (codec selector 2; the
  full `RP-KeyType` -> selector mapping is a tracked refinement this port does not resolve), reconnect,
  `/sess/ctrl`, then answer `HEARTBEAT_REQ` on the binary channel. Missing that makes a real console reset the
  session ~15-30 s in. It reads a provisional `pairing.txt` (key=value text) since this port does not pair.
  The "Pairing-record import" backlog item is separate and unstarted.
- The `/sess/init`/`/sess/ctrl` sockets are non-blocking from the moment they connect
  (`wait_for_sess_response()` polls with a 5-second bound, and `rc_tcp_send_all()` retries
  `EAGAIN`/`EWOULDBLOCK` the same way), so a console that never answers gives a bounded failure.

**Phase 5 — Takion. Run on hardware (2026-08-12); it crashed, and the crash was a real bug.** The standalone
probe died with an ARM11 data abort before printing anything past its banner: a write 12 bytes below the stack
pointer into an unmapped guard page (`FAR = 0x07ffb944` against `SP = 0x07ffb950`), in the function prologue.

The cause: `takion_reliable_channel` is 49.6 KB (`TAKION_MAX_UNACKED` 32 x `TAKION_MAX_PACKET` 1500) and was
an ordinary local in `run_takion()`. libctru gives a `.3dsx` main thread a 32 KB stack in total
(`__stacksize__` defaults to `0x8000`). It is now `static`.

The 3DS build now passes `-Wframe-larger-than=8192`, so an oversized frame fails the build. It caught a second
instance at once: `fec_reed_solomon_decode` held three 64x64 scratch matrices, 12.6 KB, several frames deep
inside the demux flush path. Those are `static` too, which makes that function non-reentrant and
single-threaded-only. That is flagged in the source.

`stream_demux` is **513 KB** (about 2 MB today, with the unit cap at 256), so a `stream_demux demux;` local
would have died the same way. Both oversized structs carry the warning in their headers.

The re-run after the fix reached `handshake: sending INIT to <console>:9297` and then `handshake did not
complete (5 attempts x 1000 ms)`. That failure is structural:

- **The console has no listener open outside a live session.** It opens its stream UDP ports only between
  `/sess/ctrl` and the stream, so a standalone INIT has no recipient on any port.
- **9297 is the senkusha port, not the stream port.** The A/V stream sits on 9296, one below (wire-confirmed).

So `ripcord-3ds-takion.3dsx` keeps its value only against a peer we control, a host-side responder or a second
3DS. Takion had no hardware evidence either way at this point. (Superseded: see Phase 6b, which confirmed the
transport through the connect flow.)

Handshake, reliable delivery and reassembly were ported from the project's own reference implementation (see
the note on Phase 4).

**A doc mismatch surfaced here too.** `docs/protocol/ps5-session-transport.md` documents a different transport
(an older or other-generation RUDP framing with a `24 4F 24 4F` magic and `RPCS` frames), superseded by the
Takion findings in `docs/protocol/ps5-remoteplay-v1-spec.md` secs 3 and 8, which are what this phase
implements. Ignore that doc file for Takion wire format.

Takion is "essentially SCTP over UDP" (spec sec8, wire-validated against a capture). The 13-byte message
header (base type, verification tag, GMAC tag, keystream offset), the SCTP 4-way handshake
(INIT/INIT_ACK/COOKIE_ECHO/COOKIE_ACK, chunk types straight from RFC 4960) and DATA/SACK reliable delivery are
checked byte-for-byte against known-answer packets transcribed as literal hex strings in `tests/takion_test.c`
(61 cases). INIT_ACK/COOKIE_ECHO/COOKIE_ACK and the DATA continuation-fragment shape have no captured vector
and are checked by round-trip. Each module's header comment says which confidence level applies where.

**What's in scope, and what's deliberately deferred**, per the spec's "sufficient for a clean-LAN first
picture" framing (sec8.2) and `docs/protocol/IMPLEMENTATION.md`'s "what does NOT block a first picture" list:
- In scope: the handshake (active-open only, since this port never answers an INIT), DATA chunk build/parse
  with fragmentation, SACK build/parse (cumulative-only: gap/dup blocks were never observed on a clean-LAN
  capture, though parsing tolerates a peer sending them), a single-in-flight-message reassembler
  (`source/takion/takion_reassembler.c`), and a minimal in-order-accept + fixed-interval-retransmit +
  cumulative-SACK reliable channel. The reassembler has one slot on the grounds that a continuation fragment
  carries no channel id. (Superseded: see Phase 6b. A continuation carries the channel at value offset 4.)
- Deferred at this phase: FEC (it lives in the A/V demux/reassembly layer, not Takion's SCTP sublayer), RTT
  estimation/Karn's algorithm/congestion-window tuning (wire format is `[V]`, only timing is unspecified, and
  a fixed 300ms retransmit interval is used), the keyless senkusha probe, the
  `PROTOCOL_VERSION_REQUEST`/IPv6-token exchange, and GMAC sealing (it needs the stream cipher, which has a
  separate KDF from the control plane's). FEC arrived in Phase 5.5 and senkusha's bring-up in Phase 6b.
- `source/takion/takion_reliable_channel.c` owns a socket, so like `rc_soc.c`/`rc_tcp.c` it has no host-side
  test, only the on-device app (`source/takion/main.c`, build with `make -C ports/ripcord-3ds takion`). That
  app drives the handshake and a synthetic test message against a `takion.txt`-configured host:port, without
  the session-ready gating or senkusha probe a real connection sequence needs first.

**Phase 5.5 — stream framing, demux, FEC. Implemented and fully host-tested; no on-device app yet.**
(Superseded as a status: the connect flow runs this layer against a real console. See Phase 6d.) Ported from
the project's own reference implementation (see the note on Phase 4).

**What's implemented**, in `source/stream/`:

- **The 18-byte A/V packet header** (`stream_header.c`), bit-exact per spec sec6.1: video packs
  `unit_index`/`total_units-1`/`parity_units` as 11/11/10-bit fields, and audio packs byte-wide fields
  (parsing audio with the video layout yields nonsense unit counts). `PayloadOffset` accounts for the
  type-specific prefix (+3 video, +2 audio/other) and the optional extended-header flag. No captured A/V
  vector existed in the captures folder (no capture paired A/V traffic with usable stream keys), so
  `tests/stream_header_test.c` (58 cases) is a build/parse round-trip self-test.
- **GF(2^8) field arithmetic and Cauchy Reed-Solomon** (`fec_galois.c`/`fec_reed_solomon.c`): exp/log tables
  over primitive polynomial `0x11d`, the `matrix[i][j] = 1/(i XOR (m+j))` coding matrix, and
  Gauss-Jordan-based encode/decode. `tests/fec_test.c`'s `test_galois_matches_console_inverse_table` checks
  this port's inverse table against bytes dumped live from the vendor client's own field object (the head and
  tail of its `1/b` division-table row), which is unique to polynomial `0x11d` across all 16 primitive
  degree-8 polynomials. Everything past the field itself (matrix construction, encode, erasure recovery) is
  self-consistency: it proves this port's decoder inverts this port's encoder, not that it matches a
  console-produced parity unit. 2,654 cases, most of them the field-law sweep over all 256 GF values,
  including the case showing recovery is independent of slot stride (the console's stride is its coded length,
  ours is free). `FEC_MAX_TOTAL_UNITS` (64) bounds a frame's total unit count for this port's fixed-size
  buffers (no malloc anywhere in this port). The wire's 11-bit `unit_index` field permits up to 2048.
- **Stream-plane packet crypto** (`rc_gcm.c`'s GMAC over GF(2^128), `stream_key_schedule.c`'s SP800-108 KDF,
  `stream_packet_crypto.c`'s per-packet nonce derivation and periodic GMAC-key rotation), checked against
  `tests/vectors/stream-crypto.kat` (gmac/streamkdf/packetnonce/packettag vectors) in
  `tests/stream_crypto_test.c` (65 cases). ECDH is not implemented here: `stream_packet_crypto` takes an
  already-derived `aes_key`/`base_iv` pair, which Phase 6a supplies.
- **The demuxer** (`stream_demux.c`) splits the multiplexed stream by packet type, verifies and decrypts each
  media packet through a crypto seam (`stream_demux_passthrough_crypto`, identity, for testing without real
  keys, or `stream_demux_packet_crypto`), reassembles video units into whole Annex-B frames keyed on frame
  index, triggers FEC recovery when enough units survive, detects IDR/IRAP slices to decide when to re-prepend
  the out-of-band SPS/PPS parameter sets, classifies HEVC vs. H.264 from those parameter sets (never from
  slice headers: an ordinary H.264 slice byte can read as a valid HEVC type), and strips audio's redundant
  loss-concealment units down to the one real Opus frame per packet. It is callback-based
  (`stream_demux_sink`). `tests/stream_demux_test.c` (31 cases) runs the whole pipeline end to end against the
  passthrough seam, including a real FEC-coded frame with two of four source units dropped and the original
  bytes recovered exactly.

The phase had no app of its own because the crypto seam means nothing without a live stream key. Every file in
`source/stream/` cross-compiles warning-free for ARM11 (`-march=armv6k -mtune=mpcore -mfloat-abi=hard
-mtp=soft -D__3DS__`) and the module links against libctru.

**Phase 6a — the stream key agreement. Implemented and host-tested; no on-device app yet.** (Superseded as a
status: Phase 6b ran it on hardware and reached `STREAM KEYS DERIVED`.) It supplies the keys
`stream_packet_crypto` lacked.

**The one thing this port does not implement itself** is elliptic-curve arithmetic.
`source/crypto/rc_ecdh.h`/`.c` is a seam over mbedtls (`-DRC_CRYPTO_MBEDTLS`), with two fixed properties:

- **No fake fallback.** Built without a backend, every entry point fails and `rc_ecdh_available()` returns 0.
  A stub returning predictable "shared secrets" would let a broken build pass its own tests and then negotiate
  a session with no confidentiality, so the test runner skips instead.
- **The RNG is the caller's.** mbedtls's own entropy sources assume a hosted OS the 3DS does not provide, so
  on device randomness comes from libctru, and known-answer vectors require a fixed private key. The callback
  signature matches mbedtls's `f_rng`.

**What's implemented:**

- **`source/crypto/rc_ecdh.*`**: P-256 and P-521 keygen, public-key recovery from a fixed scalar, and
  shared-secret derivation. Peer keys are validated as on-curve before being multiplied by our private scalar
  (the invalid-curve attack leaks the scalar a subgroup at a time), and a peer key whose length implies the
  other curve is refused: the wire carries no curve id, so length is the only thing distinguishing them.
- **`source/takion/takion_control_proto.*`**: a hand-rolled proto2 codec for the two messages this exchange
  needs, about 200 lines with no malloc and no code generator. Field numbers come from
  `docs/protocol/stream_control.proto`, which is the authority.
- **`source/takion/takion_session_negotiator.*`**: builds `SESSION_REQUEST`, consumes `SESSION_REPLY`,
  verifies the peer's `ecdhSignature` in constant time before touching its key, and derives all four
  per-direction key/IV values. Socket-free by design.

**On `handshakeKey`, which is the easiest thing here to get wrong.** It is 16 fresh random bytes the client
generates per session. It is not derived from the pairing record and not related to the control-plane KDF. It
reaches the console inside the launch spec, OFB-encrypted under the control plane's `out1` key and base64'd,
as the JSON member `handshakeKey`, which is why the control plane has to be up before this exchange runs. Its
only job is binding the two ECDH public keys to a session the console already agreed to. A fixed value in
place of random bytes removes the exchange's only protection against a man in the middle.

**Verification**: 115 host cases, in two runners.

- `ecdh_test` (44) reads `tests/vectors/session-crypto.kat`. The private scalars are fixed, because a key
  agreement has no known-answer vector otherwise, and `rc_ecdh_keypair_from_private()` is in the public header
  for that reason. Under test is the code around mbedtls's curve arithmetic: curve selection,
  uncompressed-point layout, full-width coordinate writes, peer validation. The `streamkeys` vectors run the
  whole chain (scalar → shared secret → KDF → keys) with no intermediate handed over. A full simulated
  negotiation against a hand-encoded reply checks that both sides land on the same four values with the
  directions crossed, and that a one-bit-flipped `ecdhSignature` is refused.
- `control_proto_test` (71) checks encodings byte-for-byte against Google.Protobuf's own output.

**A note on the P-521 coordinate width.** X is at most 521 bits but the field is 66 bytes, so the top seven
bits are always zero and the first byte is always `0x00` or `0x01`. A leading zero byte lands about half the
time, against roughly 1-in-256 on P-256, so an implementation writing the coordinate at its trimmed natural
length fails these vectors immediately.

**What is deliberately not here.** The launch spec (`launchSpecJson`) is a caller-supplied input: it needs
session configuration (codec, resolution, bitrate) and belongs to the connect flow. `make crosscheck` confirms
all three modules compile clean for ARM11.

**Phase 6b — the combined connect flow. Run on hardware (2026-08-12); got most of the way, and found a real
wire bug.** `ripcord-3ds-connect.3dsx` carries a live control session through senkusha to the stream plane.
Two runs against a real PS5 were identical:

```
/sess/init -> 200 ; /sess/ctrl -> 200 ; session ready
senkusha: established / PROTOCOL_VERSION_ACK / SESSION_REPLY - bring-up complete
stream: Takion ESTABLISHED (9296)
stream: SESSION_REQUEST 1716 bytes (curve P-521), fragmenting
<nothing>
```

**What this settles.** The Takion transport is confirmed against real hardware on two independent associations
(9297 and 9296), including the 4-way handshake, DATA, SACK and reassembly, since senkusha's PROTOCOL_VERSION
and SESSION exchanges both completed. Senkusha's bring-up is confirmed. The stream-plane handshake on 9296 is
confirmed, settling the 9296-vs-9297 ambiguity the spec left open.

**The bug: continuation fragments were sent on channel 0.** The 1716-byte SESSION_REQUEST is the first message
this port fragmented, and `takion_data_chunk.c` zero-filled value offsets 4-7 of a continuation, having
documented those four bytes as "reserved, meaning unconfirmed". They are not reserved: the channel sits at
value offset 4 in both fragment shapes and only the reserved region shrinks (3 bytes to 2), which is why the
payload offset differs (9 vs 8). So every fragment after the first went out labelled channel 0, the channel
the console sends on. `takion_data_build_continuation` now takes the channel, and `takion_test.c` asserts both
the round-trip and the literal byte offset.

The negotiate loop's timeout path also had no message, so the run logged nothing after "fragmenting". The wait
now names itself and reports how many reliable messages arrived on the stream channel.

**The run after the fix (2026-08-12) reached `STREAM KEYS DERIVED`.** The console returned a 203-byte
SESSION_REPLY, its `ecdhSignature` verified, and both per-direction key/IV pairs came out. That confirms,
against real hardware:

- **The Takion continuation-fragment layout.**
- **The hand-rolled SESSION_REQUEST protobuf**, including the fragmented encoding of a 1716-byte message.
- **The launch spec**, byte for byte.
- **The streaminfo cipher at counter 0.** No captured vector had pinned the counter, and `RP-Auth` already
  uses counter 0 with the CFB field cipher, so the two share an IV and their first keystream blocks are
  identical. It is correct all the same: the console recovered the handshakeKey from inside that document,
  which is the only way the signature could verify.
- **Omitting `adaptiveStreamMode:"resize"` is harmless.**
- **P-521 for client version 17**, the ECDH agreement itself, and `rc_random` on device.

**Phase 6d — MVD decode. Two hardware bugs found and fixed; no picture yet.** Three findings:

1. **MVD's input buffer needs `linearMemAlign(size, 0x40)`, not `linearAlloc`.** With plain linearAlloc every
   NAL unit was rejected: 1105 fed, 1105 errors. All units failing is the signature of the block refusing the
   buffer. A bad bitstream fails only some.
2. **The render target has to be a 16-bit screen the console does not own.** After the alignment fix the
   symptom became 0 pictures with zero process errors and ~15 render errors per session. `gfxInitDefault()`
   gives the top screen 24-bit BGR8 while MVD emits BGR565, and `consoleInit(GFX_TOP)` had handed that
   framebuffer to printf.
3. **The receive loop drained one packet per 2 ms tick.** A keyframe is a burst of a dozen units, so a
   one-packet drain guarantees overflow, and unit loss ran at ~48%.

A decode-on/decode-off A/B produced identical loss (1799 vs 1743 units), which ruled out CPU contention and
keyframe loss-amplification in one measurement and pointed at the drain. Keep that toggle.

**Also confirmed in these runs:** IDR requests work (keyframes went from 1 per session to 15-18), and the A/V
GMAC verifies on essentially every packet across ~3,700 per run.

**Phase 6e — a real picture. Six decoder faults, none of which MVD reported.** 2026-08-13. Measured over 60
seconds against a real PS5: 1,782 pictures, 0 process errors, 0 render errors, 29.7 fps presented, 2 units
lost in 5,397, 80% of each frame carrying detail. Until then the symptom was a flat mid-grey field with only
moving macroblocks showing content, while every error counter in the port read zero.

In the order the faults mattered:

1. **The frame-detection sentinel wrote into the reference picture.** It stamped `0x1111` into four corners of
   the output buffer before every access unit. The stream has `refs=1`, so that buffer is what the next
   P-frame predicts from, and intra prediction and motion compensation spread the wrong pixels outward every
   frame, resetting only at an IDR. It also flushed the whole 460 KB buffer from the CPU cache each frame.
   Retired entirely. The render result is the signal, and MVD's status codes are reliable (they correctly
   returned `OutOfResource` for an undersized work buffer and `Internal` for slices fed without parameter
   sets).
2. **Rendering ran per NAL unit.** The console emits one slice per MTU: a 25 KB keyframe is ~20 IDR units at
   640x360, not just at higher resolutions. Checking for a completed picture after each meant declaring one
   ~20 times per keyframe and blitting partial frames. One access unit is one picture.
3. **`MVDSTD_SetConfig` ran before the parameter sets.** 3dbrew's procedure is explicit: process the SPS and
   PPS NAL units, then begin the main video processing.
4. **The BUSY retry did not re-apply the config.** 3dbrew, on `0x17002`: the reference client re-issues
   `{GetConfig, SetConfig, ControlFrameRendering}`. This code re-called render alone. The retry path is not
   rare: hardware shows ~2 render calls per picture.
5. **libctru's `MVD_CHECKNALUPROC_SUCCESS` is incomplete.** Hardware returns `0x17005`, which decodes as level
   0 (Success), module 92 (MVD). The macro enumerates `0x17000`-`0x17004` and `0x17007` only. Every `process
   error` count in the earlier logs may therefore have included successes. Trust the level field.
6. **A cold decoder needs the first access unit fed twice.** Replaying one file in a loop, the first pass was
   grey for its entire length and every pass after a rewind was perfect, from byte-identical input. A rewind
   hands MVD the whole first access unit again (SPS, PPS and all ~20 IDR slices) after it has already seen
   them once. Repeating only the parameter sets changed nothing.

Fault 6 explains the live history. A real session is always the first pass, and at zero loss the console sends
about one keyframe a minute, so a decoder that never latched onto the sequence had nothing to recover with.
Runs with enough packet loss to trigger repeated IDR requests cleared up partway through, which is why more
loss looked like better video.

Two method traps from this phase are failure-signature rows in [`HARDWARE-PROBES.md`](HARDWARE-PROBES.md). A
`dumpvideo=1` capture written to SD on the receive thread had 332 `frame_num` discontinuities across 941
pictures and still decoded perfectly on a PC, so it was used as known-good input. And two picture-health
diagnostics passed a grey field: a count of non-zero samples, then luminance spread. The metric that works is
the fraction of the frame that differs from its own mean: a UI screenshot is 40-80%, a cleared buffer with
motion painted into it is single digits.

`source/mvdreplay` broke the deadlock: it feeds a captured elementary stream to MVD with no console, no
network and no session to time out, with `ffmpeg` as ground truth (section 4). Before it, every hypothesis
cost a full connect flow against a real console.

**Ruled out as causes of the grey field, so nobody re-litigates them:** CABAC (3dbrew: Baseline, Main and High
are all supported at levels 1-3.2; the stream is Main 3.1); `outdata1` (offset 0x68 is "only used when the
output format type is value 0x00020001", which is not ours, and splitting the buffers changed nothing); the
work buffer (`refs=1`, so the DPB needs almost nothing); linear memory (~25 MB free); and libctru's init
sequence (disassembling `mvd.o` shows `mvdstdInit` issuing all three of 3dbrew's documented commands:
`0x00050100` and `0x001B0040` as literal-pool words, `0x00180000` as an inline immediate).

**Phase 6f — senkusha's measurement legs, and a theory they disproved.** 2026-08-13. Both legs were ported
from `clients/windows/src/Ripcord.Protocol.Halyard.Takion/` (the same-project reference implementation, which
carries the `[W]` capture citations for every field) and both worked against a real console on the first
attempt:

```
senkusha: RTT 2 ms from 10/10 echoes
senkusha: MTU 1454 confirmed both directions
```

The launch spec now declares measured figures in place of `rtt: 0` and an assumed MTU.

Throughput did not move: 0.71 Mbps, as before. The theory that a console with no RTT or MTU falls back to a
conservative encode is measured to be false. The console sends the same ~0.70 Mbps either way. Two things
follow:

- **`streambitrate` / `bwKbpsSent` does not govern the encoder, and neither does senkusha.** A 4x change in
  the request (8000 vs 2000) produced a 3% change in delivery, on a link with 2 lost units in 5,400. Whatever
  sets the rate, it is not any input this client currently controls.
- **That is very likely fine.** Decoding a capture on a PC shows the PS5 home screen at 0.10 bits/pixel with
  every label legible. What limits text on the 3DS is that 640x360 has to become 225 rows on a 240-row screen,
  a display constraint and not a bandwidth one.

(Unresolved: the first point is not settled. Item 4 of "Architectural research still owed" saw 960x540 clamped
to 640x360 while asking for 2000 kbps and asks whether a higher `streambitrate` unlocks a higher rung, and
[`HARDWARE-PROBES.md`](HARDWARE-PROBES.md) has failure-signature rows with 960x540 on the wire. Neither file
records a run that reconciles those with the measurement above. Both observations are kept.)

The `BANDWIDTH_COMMAND` leg remains unimplemented and, per spec 6.4, has never been observed in any capture we
hold. It stays `[X]`.

## Architectural research still owed

Questions raised after the Phase 6d decode work, with the answers that have come back. Items 1, 2, 4 and 5 are
answered, 3 is partly addressed, and 6 was scoped here. Items 3 to 6 follow the optimisation results.

**1. Per-packet A/V crypto cost on the ARM11. Answered on hardware, 2026-08-12.** Owed since Phase 1. The
traffic is roughly 4,300 video and 5,900 audio packets per 60-second window at ~1,100 bytes each, and every
one costs an AES-128-CTR pass plus a GMAC over the whole packet. The figures are in the table below. The
connect probe had also been verifying GMAC twice per packet, once directly and once inside
`stream_demux_ingest`'s crypto seam, about 10,000 redundant whole-packet GMACs a minute. The direct check is
now sampled at 1-in-16, which keeps the corruption-vs-crypto-fault diagnostic.

**2. Which cores this port may use. Answered on hardware, 2026-08-12.** libctru's `threadCreate` takes a core
id and documents the constraints: processor 0 is always available, processor 1 needs `APT_SetAppCpuTimeLimit`,
and processor 2 is New3DS-only and needs exheader kernel flag 0x2000, which for a `.3dsx` means whatever the
Homebrew Launcher's host application carries. The probe tries `threadCreate` on each core and reports what
took:

```
core 0: available      core 2: available
core 1: no             core 3: available
core 1: available after APT_SetAppCpuTimeLimit(30%)
```

Cores 2 and 3 need the BASE memory region, which the Homebrew Launcher's host application evidently has. So
decode, packet crypto and the frame scale can all be moved off the network thread. That carries a cost:
`fec_reed_solomon_recover_source` keeps 8 KB of scratch `static` because this port had no threads, and would
need caller-supplied scratch.

(Unresolved: this probe shows `threadCreate` succeeding on core 2. [`HARDWARE-PROBES.md`](HARDWARE-PROBES.md),
"Platform and threads", records hard locks with the frame scale threaded onto core 2, gives two different
causes for them, and says to leave `scalethread=0`. Both are kept.)

**Cost per stage**, measured in one 60-second window before any optimisation:

| stage | calls/60 s | us/call | % of one core |
|---|---|---|---|
| demux + decrypt (per packet) | 10,310 | **2,183** | 38% |
| ARM11 scale (per frame) | 335 | **12,691** | 7% *as measured* |
| MVD feed (per NAL) | 1,611 | 1,988 | 5% |
| GMAC verify (per packet) | 645 | **1,264** | 1.4% *sampled 1-in-16* |
| MVD render (per frame) | 1,027 | 197 | 0.3% |

Two of those figures were measured under conditions that will not hold:

- **The scale ran on only ~1/4 of frames**, because the geometry sweep spends most of its time on candidates
  that skip the blit. Resampling is permanent (item 4), so every frame pays it: 1,743 frames x 12.7 ms = 37%
  of a core, not 7%.
- **GMAC was sampled at 1-in-16.** Unsampled that is 10,310 x 1,264 us = 22% of a core, though the demux
  figure already contains a second, unsampled GMAC of its own.

Realistic total: ~80% of one core at 640x360, before audio, input or any UI. Single-core is not viable.

### Optimisation results, measured on hardware

| stage | before | after | change |
|---|---|---|---|
| GMAC verify | 1,264 us | **129 us** | **9.8x** |
| demux + decrypt | 2,183 us | **1,070 us** | 2.0x |
| ARM11 scale | 12,691 us | **4,687 us** | 2.7x |
| MVD feed | 1,988 us | 2,151 us | - |
| MVD render | 197 us | 223 us | - |

GHASH was predicted at 5.4x from a host benchmark and delivered 9.8x, because the bit-serial loop's cost on
ARM11 was dominated by the 16-byte shift the table removes. The scale was predicted at 1.6x and delivered
2.7x: x86 has a divider and the ARM11 does not, so removing 96,000 `__aeabi_idiv` calls per frame is worth
more here than the host could show.

Whole-pipeline budget, projecting the scale onto every frame and GMAC unsampled: ~80% of one core -> ~41%.

Unit loss fell from 1-3% to 0.7% (29 of 4,155) with no network change, only CPU work removed. That is the
Phase 2 effect in reverse: the receive loop and the frame pipeline compete for the core.

**Memory:** the MVD work buffer sized itself at 5,868 KB against the browser's 9,217 KB default, and the whole
media module reported 6,584 KB. (Superseded: see item 3. The work buffer is now the larger of the calculated
size and the default.)

**GHASH: done, 2026-08-12.** `gf128_mul` is byte-indexed: a 256-entry table of `b * H` plus a 256-entry
reduction table, built once per GMAC rotation window (~650 packets) and cached in `stream_packet_crypto` via a
prepared `rc_gmac_key`. The bit-serial version ran 128 iterations per multiply, each a 16-byte shift and a
conditional 16-byte XOR, about 3,000 byte-operations, and a 1,100-byte packet needs ~69 multiplies. The table
version needs ~544 byte-operations per multiply.

- The reduction table stores only two bytes per entry, because multiplying a block whose only content is byte
  15 by x^8 leaves a result that is nonzero solely in bytes 0 and 1. That was verified exhaustively over all
  256 entries in a host prototype.
- The 65 existing GMAC known-answer vectors (`tests/stream_crypto_test.c`) pass unchanged.

**The scale stage.** The inner loop computed the source row as `((y - y_offset) * src_h) / draw_h` per pixel,
and the ARM11 has no hardware divider: that expression compiles to a `bl __aeabi_idiv` call, executed 96,000
times a frame, plus a multiply and a branch. Both maps are now precomputed once (400 + 240 entries, rebuilt
only if the geometry changes), with `map_y` holding the source row's offset so the multiply disappears too,
and the letterbox bands are written as their own runs.

What was left is memory traffic. Reads walk a column of the source with a 1,280-byte stride, so nearly every
pixel touches a fresh cache line, and reordering the loops only moves that cost to the writes.
[`HARDWARE-PROBES.md`](HARDWARE-PROBES.md), "Display and scaling", records the 32x32 tiled blit that followed.

**3. Memory budget - PARTLY ADDRESSED.** MVD's work buffer no longer takes the browser's 9.0 MB default:
`mvdstdCalculateBufferSize` now sizes it for this stream (H.264 level 3.1 at the negotiated resolution),
falling back to the default if the calculation fails or returns something implausible - a decoder that
will not start is worse than one that is generous. (Superseded: the calculation under-reports, and at
960x540 its size made the first keyframe fail with `0xD86170CC`. `rc_mvd.c` now takes the larger of the
calculated size and the default, so the saving is gone.) The module reports its own total at startup, so the
figure stops being something anyone has to reconstruct from three headers.

The fixed allocations counted when this item was raised: MVD's work buffer at `MVD_DEFAULT_WORKBUF_SIZE` = 9.0
MB, `stream_demux` at 513 KB (about 2 MB today, see Phase 5), two Takion channels at ~50 KB each, the MVD
input staging at 256 KB and its output buffer at ~460 KB. That is ~10.3 MB before audio, input or any UI. The
GHASH tables add ~9.6 KB (two prepared keys at ~4.8 KB).

**4. Which resolutions the console will negotiate. Answered on hardware, 2026-08-12.** Six candidates, one
full connect each (`proberesolutions=1` in pairing.txt):

| Asked | Result |
|---|---|
| 640x360 | accepted as asked |
| 400x240 | refused |
| 320x180 | refused - encoder error |
| 480x270 | refused - encoder error |
| 512x288 | refused - encoder error |
| 960x540 | **clamped to 640x360** |

Every non-ladder resolution produced the same `DISCONNECT` reason: the console's video capture failed to
initialise, with result code `-5`. That is a capability limit and not a policy, so a different launch spec
does not change it. 400x240 and 512x288 are both macroblock-aligned and still refused:
the criterion is the standard ladder, not alignment.

Consequence: scaling on this side is mandatory. MVD will not scale
([`HARDWARE-PROBES.md`](HARDWARE-PROBES.md), "Where the video path stands") and the console will not send
anything the screen can display directly, so every frame is resampled by the ARM11 or the PICA200 between
decode and display. That per-frame cost is part of the fixed budget.

**Open:** 960x540 came back as 640x360, not refused, and the launch spec was asking for only 2000 kbps at the
time. The choice may be bandwidth-driven, in which case a higher `streambitrate` might unlock a higher rung.
One probe run with `streambitrate=8000` would answer it. (Unresolved: Phase 6f compared 8000 with 2000, saw a
3% change in delivery and concluded the request does not govern the encoder. It does not say which rung was on
the wire, and [`HARDWARE-PROBES.md`](HARDWARE-PROBES.md) has rows with 960x540 on the wire. Both observations
are kept, and no run recorded here reconciles them.)

The probe's back-to-back sessions produced `/sess/init -> 403` and `ECONNRESET` when the console had not
finished tearing the previous one down. The inter-session gap is now 5 s, up from 2 s.

**5. Frame pacing. Done.** Frames were being swapped the instant a decode completed, which tears and wastes
work. Presentation is now rate-limited to the 60 Hz interval, and the run reports frames presented per second
alongside frames decoded. `gspWaitForVBlank` is deliberately not used: it would block the receive loop for up
to 16.7 ms, and a stalled drain caused this port's largest packet-loss regression (see the Phase 6d note on
the one-packet-per-tick drain). The swap is throttled while the loop keeps draining, and an early frame waits
in the back buffer.

**6. Audio. Scoped, not started.** (Superseded as a status: [`HARDWARE-PROBES.md`](HARDWARE-PROBES.md),
"Audio", has failure signatures from the implementation in `source/media/rc_audio.c`.) What the scoping found:

- **`3ds-libopus`** is not installed by default. It is installed here (`dkp-pacman` package `3ds-libopus`,
  1.4-1). Opus is a pure decoder with no platform entanglement, so it needs no seam.
- **NDSP is the output path** (`ndspInit`, `ndspChnSetFormat`, `NDSP_FORMAT_STEREO_PCM16`).
- **The demuxer already delivers the frames.** `audio_frame_ready` fires ~1,900-6,000 times per window in real
  runs, with the redundant loss-concealment units already stripped down to the one real Opus frame per packet.
  The 14-byte audio header from STREAM_INFO is the decoder configuration.

The work: decode Opus frames to PCM16 and feed NDSP, with a small ring buffer to absorb jitter. The open
question was cost: Opus at 48 kHz on an ARM11 lands on the same core budget as the packet crypto and the frame
scale.

**Phase 6 — media.** MVD H.264 decode → Y2R → PICA200, Opus audio, input mapping.

Pairing is not on this list: pair with desktop Ripcord and copy the record across. See the README.

## 6. Gotchas worth knowing before you hit them

- **`osSetSpeedupEnable(true)`**: without it a New 3DS runs at the old clock, and any performance number
  describes a machine you are not targeting. `source/app/main.c`, `source/linktest/main.c`,
  `source/discovery/main.c`, `source/session/main.c` and `source/takion/main.c` all call this first thing in
  `main()`. A new on-device entry point needs its own call.
- **`socInit` buffer size**: 0x100000, aligned to 0x1000. Undersizing it produces drops that look exactly like
  a Wi-Fi ceiling. `rc_soc_init()` (`source/net/rc_soc.c`) owns this. Use it, not `socInit` directly.
- **No per-packet `printf`**: console output alone caps throughput well below the link. Counters only.
  `source/linktest/main.c` prints once per stage.
- **HEVC must be refused at negotiation**: the MVD decoder does H.264 only.
- **The constants are generated, never copied.** `tools/gen_constants.py` reads the one committed bundle at
  build time and writes into `build/`, which is gitignored. Never check a generated constants file in.
- **The binary control-channel frame has no "RPCS" magic**, despite what
  `docs/protocol/ps5-session-transport.md` (and every doc file that repeats it) says. The format is an 8-byte
  header with no magic. See Phase 4 above and the header comment of `source/session/halyard_ctrl_message.c`.
- **The control-field counter is one running per-connection value, not per-message-type.** The five
  `/sess/ctrl` fields use counters 0-4, and a later login-passcode submission on the binary channel continues
  at 5. Restarting it for a later message on an established connection reuses an IV.
- **`SO_BROADCAST` before `sendto()` to a broadcast address.** Without it the OS refuses the send.
  `source/discovery/main.c` sets it once at socket setup.
- **`host-request-port` is a documented red herring.** The LAN wake exchange, which this port does not
  implement, goes to the discovery port itself (9302/987), never to this advertised value, on both console
  families. See `docs/protocol/ps5-local-discovery.md`. `halyard_discovery.c` does not parse it.
- **A shared directory as an order-only prerequisite (`| $(BUILD)`) is not safe once two build products use
  it.** GNU Make can see a dependency cycle and silently drop the `mkdir`. See the note in section 3. Every
  recipe in both Makefiles runs `@mkdir -p $(@D)` itself.
- **A literal `/*` inside a `/* ... */` doc comment is a hard error under `-Werror` (`-Wcomment`).** Phrases
  like `*out_chunk/*out_chunk_length` or a path fragment ending in `/*` read as a nested-comment start. Reword
  them.
