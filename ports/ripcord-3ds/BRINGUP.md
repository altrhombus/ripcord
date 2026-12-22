# ripcord-3ds: bring-up record

The dated record of bringing the 3DS port up and of what was measured on hardware. An entry describes the
state when it was written, so an early one is older than a later one. [`README.md`](README.md) has the current
state and the build instructions.

Three things have changed since the early entries:

- The protocol modules they place under `source/` (crypto, discovery, session, takion, stream, `rc_log`) and
  the tests under `tests/` now live in [`ports/libripcord`](../libripcord).
- The known-answer vectors are written by the Rust engine
  (`cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors`). When these entries were
  written the .NET implementation wrote them, through a `vectors` command of `tools/Ripcord.ProtocolLab` that
  no longer exists. "Checked against .NET" below records what was done at the time.
- Case counts are those of the entry's date. The suite has grown since.

## Why this exists

This port is a completeness test for `docs/protocol/`. Until it, the spec had produced one working
implementation, by the people who wrote it, in the language they wrote it alongside. A second client, in a
different language, on a different OS, on a CPU with a different word order, shows which parts of the spec
are enough to build from and which only look complete because the author already knew the answer.

Every place this port had to guess is a defect in the spec. That is why the port lives in this repository: a
"the spec didn't say" finding belongs in the same tracker as the spec.

A PS5 streaming to a handheld you already own is also worth having.

## Can the hardware actually do this?

New 3DS only. The original 3DS has no video decode hardware and is not a target.

| | Budget | Assessment |
|---|---|---|
| CPU | ARM11 MPCore @ 804 MHz, no crypto extensions | **Measured: ~25 µs per control-field encryption** (HMAC-SHA256 + one AES-128 block) — the control plane is free; the A/V path's AES-128-CTR is a real cost, extrapolated affordable at low bitrate but not yet measured directly |
| Video | MVD hardware H.264 decoder (New 3DS only) | H.264 only — HEVC must be refused at negotiation |
| Colour | Y2R hardware YUV→RGB | The established homebrew path: MVD → Y2R → PICA200 texture |
| Screen | 400×240 | Everything downscales; quality loss is free |
| Wi-Fi | 802.11b/g, 2.4 GHz | **Measured (UDP receive, idle): 2.16% loss at 2 Mbps, 4.33% at 3 Mbps** — not the blocker it was assumed to be, at the bottom rung's actual target |
| Audio | Opus in software + DSP | Affordable |

The table is as first written. The per-packet A/V crypto cost has since been measured on hardware
(2026-08-12): see [`SETUP.md`](SETUP.md), "Architectural research still owed", item 1.

Wi-Fi is not the binding constraint on an idle core. An `ftpd` transfer (TCP, upload) sustained around 10
Mbps, dipping to 8 and peaking near 13. The UDP link test in [`SETUP.md`](SETUP.md) Phase 2, in the direction
and protocol the A/V path uses, reached ~10.4 Mbps goodput at the top of a 1→12 Mbps ramp, with modest loss
well past the bottom rung's 1.5–3 Mbps target.

A simulated CPU load changes that. At the same 2–3 Mbps target, loss roughly quadruples (9.68% / 17.93%), and
above ~5 Mbps target the busy-CPU goodput flattens around 3–3.4 Mbps however much more the sender pushes. The
load is a synthetic proxy, not real MVD/Y2R decode timing. The finding to keep is the direction, that CPU
contention costs UDP throughput. The specific busy ceiling is not. Phase 2 in [`SETUP.md`](SETUP.md) has the
full numbers and that caveat.

Controls: the touchscreen is a real DualSense touchpad and the gyro is a real gyro. The C-stick is a poor
right stick, ZL/ZR are digital so there are no analog triggers, and there is no L3/R3.

## Verification, and its limits

The vector files are the contract between two implementations. The Rust engine computes the answers, this
side recomputes them, and a disagreement means one of the two misread
`docs/protocol/ps5-remoteplay-v1-spec.md`. The rest of this section is as recorded when the .NET
implementation wrote the vectors.

171 control-plane vectors passed, covering:

- **KDF**: all 32 entries of both lookup tables swept, for both console families, plus cases where the two
  table indices deliberately differ (a port that reuses one index for both agrees on most inputs otherwise).
- **Context key selection**, including the high-band codec cases that win over the version selector.
- **Field IV**: counters spanning the 32-bit edge, because a little-endian or 32-bit counter write passes
  every short session and then fails a long one.
- **CFB / OFB** at lengths either side of the block boundary, where CFB's partial-final-block rule bites.
- **End-to-end**: nonce and companion in, base64 header value out.

The stream plane adds its own files on the same contract: `stream-crypto.kat` (GMAC, the stream KDF,
per-packet nonce/tag) and, since Phase 6a, `session-crypto.kat` and `control-proto.kat`:

- **ECDH**: fixed private scalar to public point, and to shared secret, on both P-256 and P-521. The scalars
  are fixed because a key agreement has no known-answer vector otherwise, and
  `rc_ecdh_keypair_from_private()` is in the header for that reason, not as a test-only back door. The check
  is on the code around mbedtls's curve arithmetic: curve selection, point layout, and whether the shared X
  is written at the curve's full width. P-521 tests the last: its X is 521 bits in a 66-byte field, so a
  leading zero byte lands about half the time.
- **Protobuf**: `SESSION_REQUEST` encodings and `SESSION_REPLY` decodings against Google.Protobuf's own
  output, including a payload long enough to need a two-byte length varint and a reply carrying a nested
  field this port does not model.

The FIPS-197 AES vector and the FEC ground truth (the console's own dumped inverse table) are the only two
checks independent of Ripcord. Everything else tests agreement between two implementations, and two
implementations can agree and both be wrong: a shared misreading of the spec would pass both sides.

Verified when this section was written:

- The host build compiled clean under `-Werror -Wconversion -Wsign-conversion` and passed all 3,240 cases
  across ten runners.
- `make crosscheck` confirmed the modules with no `.3dsx` of their own still compiled for ARM11.
- `source/app/main.c` had run the control-plane logic on a real New 3DS. "Where this stands" below has the
  on-device numbers.

Nothing above Phase 2 had been spoken to a real console at that point. The 2026-08-12 entries below record
the runs that changed that.

## Where this stands

Done:

- [x] AES-128, SHA-256, HMAC-SHA-256, CFB128, OFB, CTR
- [x] Control-session KDF (PS5 and PS4 variants)
- [x] Per-field IV derivation and context-key selection
- [x] Field cipher and streaminfo cipher
- [x] Constants generation from the committed bundle
- [x] Host-side known-answer runner
- [x] On-device smoke test, booted on real New 3DS hardware: all self-consistency checks passed
- [x] First green build: host KAT runner (171/171) and the 3DS cross-compile both pass
- [x] On-device ARM11 timing: ~25 µs per control-field encryption (1000 in 25 ms). The control plane's
      total crypto cost per connect is on the order of 125 µs. SETUP.md Phase 1 says what this does and does
      not settle
- [x] SOC service lifecycle (`source/net/rc_soc.c`): the 0x1000-aligned 0x100000 buffer, owned in one place
- [x] UDP link test run over a real Wi-Fi link, idle and under simulated CPU load. Idle reaches ~10.4 Mbps
      goodput at the top of a 1→12 Mbps ramp with modest loss at the bottom rung's 2–3 Mbps target (2.16% /
      4.33%). The load roughly quadruples loss at the same rates (9.68% / 17.93%) and flattens busy goodput
      around 3–3.4 Mbps above ~5 Mbps target. SETUP.md Phase 2 has the full numbers and the caveat on what
      the synthetic load models
- [x] Dual console/SD-card logging (`source/util/rc_log.c`): all four on-device programs write everything
      they print to a `.log` file next to their own `.3dsx`
- [x] LAN discovery: the SRCH probe/parse (`source/discovery/halyard_discovery.c`) and an on-device app
      (`ripcord-3ds-discovery.3dsx`) that broadcasts it for both console families and lists what answers.
      Parser checked against 24 hand-transcribed cases from `docs/protocol/ps5-local-discovery.md` in
      `tests/discovery_test.c`. Compiles and links clean; not run against a real console when this entry was
      written (it ran on 2026-08-12, below)
- [x] The `/sess/init` -> `/sess/ctrl` exchange: the control-listener arm probe
      (`source/session/halyard_control_arm.c`), the HTTP-like request/response builder and parser
      (`halyard_sess_request.c`), the five encrypted field plaintexts (`halyard_sess_fields.c`), and the
      persistent binary control-channel frame (`halyard_ctrl_message.c`, corrected against a stale "RPCS
      magic" doc, see SETUP.md Phase 4). 53 cases in `tests/session_test.c`, including one end-to-end chain
      through the already-verified control-field cipher. The on-device app (`ripcord-3ds-session.3dsx`)
      compiles and links clean; not run against a real console when this entry was written (it ran on
      2026-08-12, below)
- [x] Takion transport: the SCTP 4-way handshake, DATA/SACK chunks with fragmentation/reassembly, and a
      minimal in-order-accept + fixed-interval-retransmit reliable channel (`source/takion/`). The pure
      codecs are checked in `tests/takion_test.c` (61 cases) against known-answer packets taken from the
      .NET side's own captured-vector tests. This phase caught a doc/implementation mismatch:
      `docs/protocol/ps5-session-transport.md`'s "RPCS" description does not apply to Takion (it documents an
      unrelated, older transport). Takion's own reliable channel (`takion_reliable_channel.c`) has no host
      test, same as `rc_soc.c`/`rc_tcp.c`. The on-device app (`ripcord-3ds-takion.3dsx`) compiles and links
      clean; not yet run against a real console. GMAC sealing, FEC and the stream-key/SESSION_REQUEST
      exchange are out of scope here; SETUP.md Phase 5 says where the line was drawn and why
- [x] Stream framing, demux, FEC (`source/stream/`):
      - the 18-byte A/V packet header (`stream_header.c`: video's 11/11/10-bit unit packing against audio's
        byte-wide fields);
      - GF(2^8) field arithmetic and systematic Cauchy Reed-Solomon erasure coding
        (`fec_galois.c`/`fec_reed_solomon.c`), checked against the console's own dumped inverse table, not
        only a self-consistency round-trip;
      - the stream-plane packet crypto (`rc_gcm.c`'s GMAC, `stream_key_schedule.c`'s KDF,
        `stream_packet_crypto.c`'s per-packet nonce/key rotation), all cross-checked against the .NET
        reference through the vector files, the method Phase 0 established;
      - the demuxer (`stream_demux.c`): frame reassembly by frame-index, FEC recovery of dropped source
        units, IDR/keyframe detection with SPS/PPS re-prepending, HEVC against H.264 classification, and
        audio redundant-unit stripping.

      2,808 cases across four host test binaries: `stream_crypto_test` 65, `fec_test` 2,654 (the field-law
      sweep over all 256 GF values dominates), `stream_header_test` 58, `stream_demux_test` 31. The last
      runs the whole pipeline end to end (framing → crypto seam → FEC recovery → assembly) against synthetic
      packets through the passthrough crypto stub. No on-device app at this point: with no ECDH/
      SESSION_REQUEST exchange there were no real stream keys, so nothing a console sent could be decrypted.
      SETUP.md has the scope line

- [x] The stream key agreement (`source/crypto/rc_ecdh.*`, `source/takion/takion_control_proto.*`,
      `source/takion/takion_session_negotiator.*`): ephemeral ECDH on P-256 and P-521, the
      `SESSION_REQUEST`/`SESSION_REPLY` protobuf envelope, `ecdhSignature` verification, and the derivation
      of all four per-direction key/IV values `stream_packet_crypto` needs. This is the one primitive the
      port does not implement itself: elliptic-curve arithmetic is delegated to mbedtls
      (`dkp-pacman -S 3ds-mbedtls`) behind the `-DRC_CRYPTO_MBEDTLS` seam in `rc_crypto.h`, as the .NET side
      also delegated EC. Built without that define the seam fails cleanly and does not fake a key agreement,
      so the host build still needs only a C compiler. 115 new host cases (`ecdh_test` 44,
      `control_proto_test` 71): the ECDH ones cross-checked against the .NET vectors using fixed private
      scalars (a key agreement has no known-answer vector otherwise), the protobuf ones against
      Google.Protobuf's own encoding of `docs/protocol/stream_control.proto`. No on-device app at this
      point, same as Phase 5.5

- [x] The media pipeline, decoding real console output on hardware (`source/media/rc_mvd.c`,
      `source/mvdreplay/`): GMAC-sealed control traffic, `STREAM_INFO` parsing and ack, and H.264 decode
      through the New 3DS MVD block onto the top screen, scaled by the ARM11 into the 800x240 wide-mode
      framebuffer. Measured over 60 seconds against a real PS5: 1,782 pictures, 0 process errors, 0 render
      errors, 29.7 fps presented, 2 units lost in 5,397, 80% of each frame carrying detail.

      Six decoder faults came first, and MVD reported success through all of them. In the order they
      mattered:

      1. a frame-detection sentinel that wrote into the buffer the next P-frame predicts from;
      2. rendering per NAL unit when the console sends one slice per MTU (a 25 KB keyframe is ~20 units);
      3. `MVDSTD_SetConfig` called before the parameter sets, not after;
      4. a BUSY retry that did not re-apply the config the way 3dbrew documents;
      5. libctru's `MVD_CHECKNALUPROC_SUCCESS` omitting `0x17005`, a status the hardware returns and which
         decodes as Success;
      6. a cold decoder needing the first access unit fed twice before it latches onto a sequence.

      SETUP.md Phase 6 has the full account, including two wrong turns that cost more than any of the bugs.

      `ripcord-3ds-mvdreplay.3dsx` made this tractable: it feeds a captured elementary stream to MVD with no
      console, no network and no session to time out, in about two seconds, with identical bytes every run.

Hardware runs, then what was open. [`SETUP.md`](SETUP.md) has this as a phased plan with the toolchain
steps:

- [x] **Ran the probes against a real PS5 (2026-08-12).** Run sheet and triage are in
      [`HARDWARE-PROBES.md`](HARDWARE-PROBES.md). Discovery found the console awake and resting, with every
      field parsing. The session probe reached `/sess/init -> 200`, `/sess/ctrl -> 200`, session ready
      (17-byte session id) on the first attempt, and rest mode round-tripped. So the Phase 0 control-plane
      crypto (KDF, per-field IV, CFB field cipher, running counter, and the hardcoded codec selector 2) is
      confirmed against real hardware, not only against our own .NET implementation. Four control-channel
      message types arrived that neither implementation modelled (`0x0016`/2B, `0x0017`/9B, `0x0003`/4B,
      plus a 1-byte `0x0005`); the framing skipped all of them cleanly. Two bugs, both ours, both invisible
      to host vectors (SETUP.md Phases 3 and 5): a `bind()` on port 0 that SOC rejects with `EINVAL`, and a
      49.6 KB stack local that data-aborted in its own prologue against libctru's 32 KB stack. The 3DS build
      now enforces `-Wframe-larger-than=8192`, which caught a second oversized frame in the FEC decoder

- [x] **The combined connect flow** (`source/connect/`, `ripcord-3ds-connect.3dsx`): the only program that
      carries a real control session through to derived stream keys, and so the only way to test Takion or
      the ECDH agreement against a console. Control plane -> sign-in gate -> session-ready -> senkusha on
      9297 -> Takion on 9296 -> SESSION_REQUEST/REPLY -> per-direction keys, single-threaded, with the
      control channel's heartbeats serviced throughout (including from inside the Takion handshake's wait
      loops, through a tick callback). Adds `rc_random` (libctru's CSPRNG), the launch-spec builder
      (verified byte-for-byte against .NET across 5 cases) and a shared `pairing.txt` loader. Built, not run
      when this entry was written (it ran on 2026-08-12, next)

- [x] **Ran the connect probe against a real PS5 (2026-08-12): `STREAM KEYS DERIVED`.** Confirmed in one
      run: the Takion transport (on two independent associations), senkusha bring-up, the stream port being
      9296, the fragmented SESSION_REQUEST encoding, the launch spec byte for byte, the streaminfo cipher at
      counter 0 (pinned by no vector on either side until then, and written back into the .NET call site),
      that omitting `adaptiveStreamMode` is harmless, P-521 for client version 17, and `rc_random` on
      device. The run before it found a bug: continuation fragments were going out on channel 0, the
      console's own channel, because the module had documented the channel field as "reserved, unconfirmed".
      It was the first message this port had fragmented

- [ ] Re-run the standalone Takion probe, only against a peer we control. The standalone probe never
      exercised the transport, so it has no hardware evidence either way. The transport itself is confirmed
      through the connect flow. [`HARDWARE-PROBES.md`](HARDWARE-PROBES.md), "Probe 3", says why a failure
      against a console would prove little
- [ ] Opus audio: built, not validated on hardware
- [ ] Input mapping, including touchscreen → touchpad and gyro → gyro: built, not validated on hardware
- [ ] Pairing-record import from a desktop Ripcord install
- [ ] **For later discussion:** on-device PIN-based pairing. Distinct from record import: this would perform
      pairing on this port. The PIN route (spec §2.0) rides the same plain-TCP 9295 connection Phase 4 built
      `rc_tcp` for, and its KDF is a 32-entry table XOR-folded with the on-screen PIN, sealed with the
      AES-128-CFB/HMAC-SHA256 primitives already ported. Nothing in it is OAuth/TLS-shaped, unlike the
      account-based/no-PIN route. Two open questions before it is buildable: (a) the registration table
      isn't a bundled constant yet (captures-folder only), and bundling it needs the same deliberate NOTICE
      amendment already made twice, a project-owner call; (b) the spec's request-body plaintext includes
      `Np-AccountId` even on the PIN route, so the client may need to already know its own PSN account ID
      from somewhere. Unresolved

The summary written before the hardware runs, kept for its distinctions:

- Phases 1 and 2 settled both hardware questions they existed to answer. The control plane's crypto costs
  ~25 µs per field. The link sustains the bottom rung's target with modest loss on an idle core (2.16% at 2
  Mbps, 4.33% at 3 Mbps), and a simulated CPU load roughly quadruples that loss at the same rates. That is a
  real signal about contention, though the synthetic load is not a stand-in for decode cost.
- Phases 3, 4 and 5 were implemented and passing their own hardware-free parser tests: SRCH discovery, the
  `/sess/init` -> `/sess/ctrl` exchange, and the Takion transport.
- The pairing record `ripcord-3ds-session.3dsx` reads is a provisional `pairing.txt` for exercising Phase 4.
  It is not the "Pairing-record import from a desktop Ripcord install" item above, which is still open.
- Stream framing, FEC and the demuxer were implemented and self-tested (2,808 host cases) against the
  passthrough crypto stub. Phase 6a then supplied real per-direction stream keys from the ECDH key agreement
  and the `SESSION_REQUEST`/`SESSION_REPLY` exchange, cross-checked against the .NET side on both curves.
- Neither phase had an on-device app then: 5.5 had nothing real to decrypt, and 6a had no socket attached by
  design and still needed a launch spec and a connect flow around it.

The hardware run has since happened, and so has the media pipeline. Everything from discovery to a decoded
picture is confirmed against a real console, not only against our own .NET implementation. That was the risk
this port carried and the question it existed to answer: the spec produced a second working implementation,
on hardware it was not written for.

**What is left, in order:**

This list was written after the first decoded picture. [`README.md`](README.md) has the current state of
each item.

- **Audio.** Opus decode and NDSP output. When written, the demuxer separated and stripped redundant audio
  units and nothing consumed them. Since done (README, Status).
- **Input.** Controller state to the console. When written, nothing was sent back and the session was
  read-only. Since done (README, Status).
- **Senkusha's measurement legs.** RTT echo and MTU-in/MTU-out (spec §6.4). Done 2026-08-13 (SETUP.md Phase
  6f): RTT 2 ms from 10/10 echoes, MTU 1454 in both directions. They are not a quality blocker; the note in
  SETUP.md records that this was assumed and measured to be false.
- **Picture quality**, which is a screen problem, not a pipeline problem. 640x360 into 240 rows discards
  37.5% of them; `smoothing=1` averages the straddled pair and is on by default.
