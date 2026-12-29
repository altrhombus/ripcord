# v1 Remote Play — implementation handoff

How to build a PS5 Remote Play **v1** (LAN) client from the spec in this directory. The Rust engine under
[`engine/`](../../engine/README.md) is the reference implementation; the build order below names its modules.

## Inputs

- **The spec:** [`ps5-remoteplay-v1-spec.md`](ps5-remoteplay-v1-spec.md). §0 is the test-vector index and §7
  an ordered checklist. [`README.md`](README.md) explains the confidence tags; an `[X]` value is not settled.
- **Protobuf:** [`stream_control.proto`](stream_control.proto) and
  [`bandwidth_probe.proto`](bandwidth_probe.proto), the control-plane schema.
- **Constants:** the registration and KDF tables and the context keys (spec §2.0, §2.1). The spec withholds
  them; this repository bundles them in `engine/data/halyard-v1-constants.json` ([`NOTICE`](../../NOTICE),
  "Interoperability constants"). An implementation built from the spec alone compiles without them and does
  not interoperate until it recovers them from its own captures.
- **Vectors:** the engine writes its known-answer vectors, which are never committed:

  ```
  cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors
  ```

  They land in `ports/libripcord/tests/vectors/` and need a build with the bundled constants. The engine's
  tests and the C core's check against them. The spec's own references, `captures/*_reimpl.py` (spec §0),
  are not committed either.
- **Pairing material** (registkey, companion/`RP-Key`, `RP-KeyType`) is not a constant: it comes from the
  user pairing their own console at run time (spec §2.0).

## Build order

Work spec §7 top to bottom. For each step make its vector pass first, then wire it to a socket: that turns
"debug a live stream" into "make the known-answer tests green". Engine modules are under
`engine/ripcord-proto/src/`; `connect/session.rs` is the connect sequence that drives them.

| # | Step | Spec | Engine module | Reference (`captures/`) |
|---|------|------|---------------|--------------------------|
| 1 | Registration / pairing (one-time, passcode) | §2.0 | `halyard/registration.rs`, `halyard/account_seed.rs`, `sess/regist.rs` | none (needs the registration table) |
| 2 | Session-control session-key KDF (`out1`,`out2`) | §2.1 | `halyard/control.rs` (`kdf`) | `kdf_reimpl.py` **[V]** |
| 3 | Per-field IV (HMAC-SHA256 over `out2‖counter`) | §2.1 | `halyard/control.rs` (`context_key`, `field_iv`) | `field_iv_reimpl.py` **[V]** (needs `context_key`) |
| 4 | `/sess/ctrl` field encryption (AES-128-CFB) | §2.1 | `halyard/control.rs` (`ControlField`), `crypto/modes.rs`, `sess/fields.rs`, `sess/requests.rs` | `rp_auth_reimpl.py` **[V]** |
| 5 | Streaminfo build + `AES-128-OFB(out1)` | §4.3 | `sess/launch_spec.rs`, `crypto/modes.rs` (`ofb`) | `streaminfo_reimpl.py` **[V]** |
| 6 | Control-plane protobuf messages | §4 | `takion/control.rs` | compile `stream_control.proto` |
| 7 | Stream key agreement: random `handshakeKey` → ECDH (P-521 at negotiated protocol versions 0xd to 0x11, spec §5.2) → `ecdhSignature` verify → SP800-108 KDF | §5.1–5.4 | `takion/negotiator.rs`, `crypto/ecdh.rs`, `stream/key_schedule.rs` | `stream_crypto_reimpl.py` **[C]**; **[V]** on a console since 2026-07-22 |
| 8 | Per-packet AES-128-CTR encrypt + 4-byte GMAC | §5.5 | `stream/packet_crypto.rs`, `takion/sealer.rs` | `stream_crypto_reimpl.py` **[C]**; **[V]** on a console since 2026-07-22 |
| 9 | Takion transport: single UDP socket, base-type demux, SCTP INIT/COOKIE/SACK | §3, §8 | `takion/chunks.rs`, `takion/connection.rs` | wire trace `captures/rudp_control_setup.pcapng` **[V]** |
| 10 | A/V header parse + per-frame reassembly | §6.1 | `stream/header.rs`, `stream/demux.rs`, `stream/fec.rs` | none (code-exact in spec) |

Steps 1–6 are the control plane: low-risk, and they bootstrap the stream layer (the streaminfo carrying
`handshakeKey` is itself `out1`-encrypted). Steps 7–8 are the stream crypto, where a new implementation
slips: an off-by-one in the nonce or keystream-offset wiring. Lean on the round-trip vector there before
going live.

*Evidence:* `field_iv_reimpl`, `kdf_reimpl`, `rp_auth_reimpl`, `rudp_control_setup`, `stream_crypto_reimpl`, `streaminfo_reimpl`.

## What does NOT block a first picture

The spec flags these; all are optional on a clean LAN:

- **FEC** (§6.2): with no packet loss the decoder never runs.
- **Takion RTO / window / congestion tuning** (§8.2): a minimal in-order + timeout-retransmit of DATA/SACK
  is enough on a LAN. Only the timing is unspecified.
- **Bandwidth / MTU probe** (§6, `bandwidth_probe.proto`): not required to stream on a LAN.
- **The raw pre-SCTP `PROTOCOL_VERSION_REQUEST` / IPv6-token exchange** (§8): the tokens are the endpoints'
  IPv6 addresses, so there is nothing to derive, and the engine's LAN sequence has no such step. The engine
  does negotiate the version, on channel `0x0015` once Takion is established, and the acknowledged version
  picks the curve (`start_keys` in `connect/session.rs`).
- **`disableRPEncryption`** (§4.3/§5.5): honor the toggle on the sender, but v1 LAN runs encrypted; the
  plaintext path is not needed for a first connection.

## Definition of done for "first picture"

1. Reference vectors 2–8 reproduced byte-for-byte in-language (known-answer tests green).
2. Pairing completes against the real console (persist registkey + companion + `RP-KeyType`).
3. `/sess/init` + `/sess/ctrl` accepted (control field crypto correct on the wire).
4. Takion connects (INIT/INIT_ACK/COOKIE_ECHO/COOKIE_ACK) on the negotiated UDP port.
5. `SESSION_REQUEST`/`SESSION_REPLY` exchanged, both `ecdhSignature`s verify, per-direction keys derived.
6. Type-`0x02` video packets GMAC-verify and AES-CTR-decrypt into valid H.264 NALUs → decoder → frame.

If 1–5 pass but 6 fails, suspect the step-7/8 nonce or keystream-offset wiring: compare live bytes against
`stream_crypto_reimpl.py` at the exact `keystream_offset` on the wire.
