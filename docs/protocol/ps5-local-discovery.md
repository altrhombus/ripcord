# PS5 Remote Play — local discovery (UDP 9302 SRCH) and the TCP control-channel path

LAN discovery and wake, the arm probe, the plain-TCP control channel a LAN session uses, and what differs
on a PS4. The first capture behind it was a connection to a known console with the console's own internet
access blocked, so nothing on the console side could reach PSN.

The sources are set out in [`NOTICE`](../../NOTICE); each source is recorded in
`docs/protocol-research-log.md`.

**Redaction note**: the console's discovery response contains a hardware identifier (structurally
a MAC address) and a user-assigned device nickname - neither is reproduced here, only their field
names/formats. No IP addresses are reproduced - see the general redaction policy in
`ps5-network-architecture.md`.

## UDP 9302 — `SRCH` discovery broadcast

One request/response pair on UDP port 9302.

**Request** (client → LAN broadcast address):

```
SRCH * HTTP/1.1
device-discovery-protocol-version:00030010

```

**Response** (console → client, unicast):

```
HTTP/1.1 200 Ok
host-id:<12 hex digits>
host-type:PS5
host-name:<user-assigned device name>
host-request-port:997
device-discovery-protocol-version:00030010
system-version:<8-digit numeric string>

```

Notes:
- Both request and response are plain ASCII, `\r\n`-terminated, HTTP-status-line-like but not full
  HTTP (no headers section separator beyond the trailing blank line, no `Host:`/`User-Agent:`
  etc.) - a lighter-weight protocol than the `/sess/*` exchanges.
- `device-discovery-protocol-version` is echoed identically in the response - a version-match
  check.
- `host-id` is a 12-hex-digit value, structurally consistent with a MAC address (matches the
  6-hex-digit suffix seen in this same console's mDNS hostname in earlier captures, i.e. the
  mDNS suffix is the back half of this full identifier). Not reproduced here - see redaction note.
- `host-name` is a user-assigned nickname for the console (distinct from the `PS5-<hex>` mDNS
  hostname) - also not reproduced.

  **The vendor persists this identity and not the address (2026-09-06).** From static analysis of the string
  table in our own copy of the vendor control DLL, the per-console record fields are, per family:

  ```
  PS4-Mac:        PS5-Mac:
  PS4-RegistKey:  PS5-RegistKey:
  PS4-Nickname:   PS5-Nickname:
  ```

  Three fields, and no address among them, so a console is keyed by its MAC and its address is
  rediscovered, not remembered.

  **`[C]` on the field names, `[X]` on the interpretation.** The strings are certain; that they are a
  persisted record is inferred from their `key: value` shape, from being distinct from the wire header
  (`RP-Registkey: %s`, different capitalisation and prefix), and from the field set being exactly what a
  client would need to keep. Not corroborated against real stored data.

  Ripcord keeps the last address as a cache and rediscovers by `host-id` only when a probe at that address
  fails.
- `host-request-port: 997` is not where wake goes: a PS5 discovers and wakes on 9302 and a PS4 on 987
  (the LAN wake and PS4-family sections below). No capture shows the announced port in use.
- `system-version` is an 8-digit numeric firmware version string, readable before any session is
  established.
- In the vendor control DLL the discovery, search and wake sockets are one family at about RVA
  `0x1ee000`-`0x220000` (2026-09-03): `SRCH` to 9302 from source port 9303 with `00030010`/`00020020`,
  and the `SRC3`/`SRC2` probe.

*Evidence:* `cap53`, `dll-5.5`.

## The alternate control channel: plain TCP

A directly-reachable LAN console runs the session-establishment exchange (`ps5-v2-control-plane.md`) over
a plain TCP connection to port 9295, the low end of the 9295-9297 port pool documented in
`ps5-session-transport.md`. Over the internet the same exchange rides UDP 9303
(`ps5-v2-control-plane.md` §15).

Observed behavior:
- Two TCP connections were opened to port 9295, both immediately following the SRCH exchange.
- The first (`Connection: close`) carried a single `GET /sie/ps5/rp/sess/init HTTP/1.2` request/
  response pair, then closed.
- The second (`Connection: keep-alive`) carried `GET /sie/ps5/rp/sess/ctrl HTTP/1.1`, then stayed
  open for the rest of the session, carrying the same `RPCS`-magic binary control frames
  documented in `ps5-session-transport.md`: byte-for-byte the same frame format (`RPCS` + 4-byte
  big-endian length + payload), carried directly by the TCP byte stream instead of wrapped in
  the RUDP framing. So the `RPCS` frame format is transport-agnostic. (That frame is the v2
  control plane's; a v1 session's frames carry no magic, see `ps5-session-transport.md`.)
- **`POST /sie/ps5/rp/sess/rgst` was not sent.** Registration is one-time (`ps5-remoteplay-v1-spec.md`
  §2.0): the client went straight from SRCH discovery to `/sess/init` with the key it already held. When it
  is sent, the PIN route's goes to TCP 9295 and the account route's over the UDP 9303 association
  (`ps5-session-transport.md`, "The account-route control transport").
- The registration key presented was the same value observed in every other capture of this
  console+account pair (LAN reconnect, WAN, and the online-first-pairing capture): it is not re-issued
  per transport or per network path.
- The request/response headers (`RP-Registkey`, `RP-Pubkey`, `RP-Hmac`, `RP-Nonce`, `RP-DevACha`,
  `RP-DevAChaTag`, `RP-Data`, `RP-Tag`) are otherwise identical in name and apparent structure to
  the UDP/9303 exchange. Only the transport differs, not the application-layer protocol.
- `User-Agent` on this capture's requests was `remoteplay OSX`.

The TCP path does not depend on the console's own internet state: a later home-LAN capture with the
console fully online (2026-07-12) also used plain TCP on 9295 for control, with the UDP stream on 9296/9297.

## The stream

On the LAN the A/V and input stream runs on UDP port 9296, and the bandwidth probe on 9297
(`ps5-v2-control-plane.md` §11). Its packet structure (channel byte, size classes: ~1459/1466 B
video fragments, 310 B audio, 70/71 B control) is identical to the 9297 stream documented in
`ps5-av-stream.md`.

## LAN wake (rest mode -> awake)  **[V]** from our own capture (2026-08-03)

Confirmed by capturing the vendor client waking a console with the console's internet blocked at the
router: the wake is a purely local exchange, no cloud. The sequence, all on UDP 9302 (the discovery
port):

```
client -> 9302  SRCH * HTTP/1.1 ...                 (broadcast)
console         HTTP/1.1 620 Server Standby ...      (the sleeping-console status line)
client -> 9302  WAKEUP * HTTP/1.1 ...                (the wake; no reply)
client -> 9302  SRCH * HTTP/1.1 ...                  (poll)
console         HTTP/1.1 200 Ok ...                  (awake)
```

**The WAKEUP datagram** (verbatim; the lines are LF-terminated, not CRLF, unlike SRCH):

```
WAKEUP * HTTP/1.1
client-type:vr
auth-type:R
model:w
app-type:r
user-credential:<registkey-dec>
device-discovery-protocol-version:00030010
```

The single-letter values (`client-type:vr`, `model:w`, `app-type:r`, `auth-type:R`) are copied verbatim;
their meaning is not separately derived. **`user-credential`** is fully derived: the RegistKey read as a
base-16 integer, in decimal. In the capture, `<registkey-dec>` = `0x<registkey-hex>`, and the RegistKey wire
value `<registkey-wire>` hex-decodes to the ASCII `"<registkey-hex>"`. So
`user-credential = int(ascii(hex_decode(RP-Registkey)), 16)`.

**The advertised `host-request-port` is not the wake port.** The standby reply advertises
`host-request-port:997`, but the WAKEUP goes to 9302, not 997 and not the public-documentation 987. At
protocol version `00030010` the wake rides the discovery port, so the 997-vs-987 discrepancy above is moot
for this purpose.

Ripcord's wake did not work until it sent from UDP source port 9303 and sent the broadcast `SRCH` first,
both as in the capture. A console resting a while answered its first unicast `SRCH` in about 2 s `[X]`
(2026-09-25, one run).

**The reverse (awake -> rest mode)** is not a discovery message: it is an empty `0x0050` frame on the binary
control channel, acked `0x8050` **[V]** (`cap52`, 2026-08-03).

*Evidence:* `cap49`, `cap52`, `handshake_9303`.

## PS4 — same protocol, family-parameterised  **[W]** from our own capture (2026-08-03)

A PS4 remote-play session (account/PIN login, then LAN reconnects) captured on the same LAN shows the PS4
speaks the same Remote Play protocol as the PS5 documented above: the discovery/wake exchange, the TCP
9295 HTTP-like control channel with an encrypted body, and the UDP 9296/9297 Takion four-way handshake all
match. Only five wire values differ, and each is a straightforward console-family parameter:

| Parameter | PS4 (our own capture) | PS5 (our own captures) |
|---|---|---|
| Discovery + wake UDP port (`SRCH`/`WAKEUP`) | **987** | **9302** |
| `device-discovery-protocol-version` (SRCH + WAKEUP) | **`00020020`** | **`00030010`** |
| UDP source port of the `WAKEUP`, and of the `SRCH` polls after it `[W]` | **987**, then an ephemeral port | **9303** for both |
| Control-listener-arming probe (UDP 9295, **from** UDP 9295) | **`SRC2`** → reply **`RES2`** | **`SRC3`** → reply **`RES3`** `[V]` (to the vendor's probes); what earns a reply is `[X]`, see below |
| `/sess/*` URL family segment | **`/sie/ps4/rp/sess/…`** | `/sie/ps5/rp/sess/…` |
| `RP-Version` header on `/sess/rgst` | **`10.0`** | `1.0` |

There are two distinct probes, exactly as on PS5: the 4-byte binary `SRC2`/`RES2`
sent before the TCP 9295 control connect (whether the console needs it is `[X]`, see below; in the capture,
client→`.255:9295` `SRC2`, then console→client `RES2 01 05 00`), and the HTTP-like `SRCH * HTTP/1.1`
discovery/wake broadcast on 987. Do not conflate them.

*Evidence:* `arm_probe_survey.py`, `cap53`.

### The arm probe's source port and timing (2026-12-16)

A survey of every capture in the collection (113 arm probes; no addresses kept):

- **The vendor client sends `SRC3`/`SRC2` from UDP source port 9295**, to the limited broadcast address on 9295,
  once per connect `[V]` (39 probes). The console answered 38 of them, **to port 9295**, in 1-315 ms (most in
  1-3 ms). The one it didn't answer was followed by a fresh probe 30 s later, not by a connect.
- **The vendor connects TCP 9295 about 500 ms after the reply** `[V]`: 501-504 ms after a 1-2 ms reply, 587 ms
  after an 87 ms one, consistently reply + ~500 ms.
- **Ripcord's clients sent the probe from an ephemeral port** (unicast and broadcast), and the console answered
  4 of 42 `[V]`, each the first probe of its capture, to that ephemeral port. Unanswered, every client waited out
  its 2 s reply window and a 200 ms settle before connecting, which the console then accepted (resets seen in a
  few runs are not explained by the probe). Where the console did answer, a connect 200 ms after the reply was
  accepted (four captures, two of them v2-validation captures) `[V]`.
- **The source port is not the explanation** `[V]`. The same evening, live against both consoles (a PS5 and
  a PS4, awake), neither answered `SRC3`/`SRC2` sent from UDP 9295 or from an ephemeral port, unicast,
  broadcast, or both. So what earns the vendor its reply is still `[X]`; it may be something before the probe,
  or the probe's sender, not its port. Ripcord sends from 9295 anyway (an ephemeral port when 9295 is taken),
  as the vendor does, keeping the unicast copy so a stateful firewall matches any reply to an outbound flow.
- **An awake console accepts the control connect without a reply** `[V]`: both consoles accepted TCP 9295 in
  under 25 ms with no probe at all, and as fast 0, 100 and 300 ms after one. So for an awake console the 2 s
  wait for `RES3`/`RES2` buys nothing; whether a resting or long-idle console needs the probe, and how long
  after it, is `[X]`.
- **Whether a registration needs the probe is `[X]`.** The code long stated that a `/sess/rgst` POST without it
  is refused with `RP-Application-Reason: 80108bff`; no recorded run isolates that. The causes of `80108bff`
  seen on hardware are others: a registration after the console's pairing screen had closed, an account-route
  registration sent to TCP 9295, and a first `/sess/init` moments after a pairing. Ripcord sends the probe
  before registering anyway, as the vendor does.

Everything else is byte-for-byte the same shape: the `SRCH` (CRLF-terminated) and `WAKEUP` (LF-terminated)
line formats, the full WAKEUP field set (`client-type:vr` / `auth-type:R` / `model:w` / `app-type:r` /
`user-credential` / `device-discovery-protocol-version`), and the
`user-credential = int(ascii(hex_decode(RP-Registkey)), 16)` derivation. The PS4's credential is negative,
which pins the field as a signed 32-bit decimal (a detail the positive PS5 sample left ambiguous).

**987 wakes a PS4 `[V]` (four captures, 2026-08-03).** Each shows the console answering `SRCH` with
`620 Server Standby` (resting), then, after a `WAKEUP` to `:987`, `200 Ok` (awake) ~20 s later, followed by a
stream. A console with network-wake disabled drew zero replies.

*Evidence:* `arm_probe_survey.py`, `cap53`, `cap54`, `cap55`, `cap56`, `cap57`, `run-2026-12-16b`.

### PS4 session control-field crypto — derived and validated **[V]** (2026-08-03)

Not the PS5 control-field KDF. The KDF
variant differs: the dispatcher `FUN_101ede80` selects one of ~15 variants by a mode (protocol/
version discriminator; PS5 = 1, PS4 = 0) and then by RP-KeyType (1/2/3/4/6). PS5 is (mode 1, keytype 2) →
`FUN_1fe340` (the engine's `kdf`, `engine/ripcord-proto/src/halyard/control.rs`); PS4 is (mode 0, keytype 2) → `FUN_1fdd80`, reversed
statically from our own DLL:

```
material[i] = ((nonce[i] + 0x36 + i) & 0xff) ^ Tb[i]                        # Tb @ RVA 0x2fc86d, idx nonce[0]>>3
key[j]      = (((Ta[j] ^ companion[j]) + 0x21 + j) & 0xff) ^ nonce[j]       # Ta @ RVA 0x2fba45, idx nonce[7]>>3
```

Same role convention as PS5 (companion-derived = AES key, nonce-derived = IV material) and the same
field-IV/CFB machinery; only the context key differs, and it follows from the mode: the engine's `context_key`
with version selector 0 → `B_eq_0` (PS5's mode 1 → `B_eq_1`). Validated three ways against our own capture: all three sessions' on-wire
`RP-Auth` reproduce byte-for-byte, `RP-OSType` decrypts to the readable ASCII `Win11.0\0`, and
`RP-Did`/`RP-StartBitrate` decrypt to structured/zero values. The PS4's two KDF
tables are bundled (`ps4KdfTable1`, `ps4KdfTable2`; `NOTICE`), and the engine's `kdf` and `context_key` select
by console family.

*Evidence:* `cap53`, `dll-5.5`.

### PS4 A/V stream key schedule — same as PS5, **[V]** (2026-08-03)

The Takion `SESSION_REPLY` in our own PS4 capture parses as the identical PS5-v17 protobuf: `clientVersion = 17`,
`ecdhPublicKey` = 133-byte P-521, `ecdhSignature` = 32-byte HMAC-SHA256, empty `serverVersionString` (a
SESSION_REPLY has no `encryptedKey`; corrected 2026-09-26, `cap53` and `cap54` re-read). So the PS4 this project targets
negotiates the P-521/v17 stream handshake, not P-256. Unlike the control-field KDF (dispatched by `mode`, giving PS4 its own variant), the stream
key schedule (the engine's `derive_direction`) is a plain SP800-108 block with no console-family or mode input. Only the
curve is version-dependent, and `clientVersion 17` selects P-521 (`curve_for_version`,
`engine/ripcord-proto/src/takion/negotiator.rs`). No PS4-specific stream algorithm exists. Handshake
structure is `[W]` (parsed from the capture). From the capture alone the key-schedule identity was only `[C]`:
a passive capture has neither ECDH private key, so the derived A/V keys can't be reproduced from it. It is
`[V]` since the validation below, which also rules out any separate engine-module re-dispatch.

**Validated on PS4 hardware + statically (2026-08-03), two independent ways:**
- **handshakeKey + ecdhSignature `[V]`.** Live Frida dumps of the client's stream-enable path (`FUN_1008b4b0`) gave the session
  handshakeKey for two sessions, and each console `SESSION_REPLY` satisfies
  `ecdhSignature == HMAC-SHA256(handshakeKey, ecdhPublicKey)` byte-for-byte.
- **`derive_direction` `[V]`, by static proof.** The per-direction KDF is
  `FUN_1012d9e0` in the vendor control DLL (the clean v1 binary PS4 aligns with). It builds
  `info = 01 ‖ dir ‖ 00 ‖ handshakeKey ‖ 01 00`, `out = HMAC-SHA256(ECDH_secret, info)`, `key = out[0:16]`,
  `IV = out[16:32]`, byte-identical to the engine's `derive_direction` (it even confirms the `01 00`
  length field). It has no internal version/family branch and exactly two call sites, both in the single
  ECDH key-agreement routine (`dir=2` / `dir=3`), gated only by ECDH success: no dispatcher, unlike the
  control KDF. Since this function's output was live-validated against PS5 hardware (2026-07-22) and PS4 provably
  runs the identical unconditional code, `derive_direction` is `[V]` for every PS4 session.

*Evidence:* `cap53`, `cap54`, `cap56`, `cap57`, `dll-5.5`.
