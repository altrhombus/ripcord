# PS5 Remote Play — local discovery (UDP 9302 SRCH) and the TCP control-channel path

Status: draft, from one capture session (see provenance log): a connection to a previously-known
console made entirely on the LAN **with the console's own internet access blocked** (the client
device itself still had internet). This isolates what a connection looks like when nothing on the
console side can reach PSN cloud services, and reveals a full discovery protocol and an alternate,
TCP-based control-channel path not seen in any earlier capture.

Source: own packet capture of network traffic on the author's own LAN. Capture and this document
written 2026-07-10. The sources are set out in [`NOTICE`](../../NOTICE); each source is recorded in
`docs/protocol-research-log.md`.

**Redaction note**: the console's discovery response contains a hardware identifier (structurally
a MAC address) and a user-assigned device nickname - neither is reproduced here, only their field
names/formats. No IP addresses are reproduced - see the general redaction policy in
`ps5-network-architecture.md`.

## Why this capture looks different

Every earlier capture involved a client that either already had the console in its PSN-cloud
"known console" list (populated via account sign-in, itself requiring the console to have been
cloud-reachable at some point) or discovered it via mDNS. With the console's internet access
blocked for this session, neither cloud-derived path was available for this connection attempt,
and the client fell back to local mechanisms: a UDP broadcast discovery protocol and, unlike every
prior capture, a plain TCP control channel instead of the RUDP-wrapped UDP control channel
documented in `ps5-session-transport.md`.

The client kept normal internet access throughout (TLS SNI to PSN cloud hosts appears elsewhere in
the capture, none of it reaching the console). Only the console was cut off.

## UDP 9302 — `SRCH` discovery broadcast

A single request/response pair was observed on UDP port 9302, matching the port public
router-configuration documentation already cited in the research log names as part of the
discovery/handshake range.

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
  rediscovered, not remembered. That is how the vendor survives a DHCP lease change: it has nothing to go
  stale. It also agrees with the note above: `host-id` is 12 hex digits structurally consistent with a MAC,
  so the value we key on is the value the vendor calls `Mac`, arrived at independently.

  **`[C]` on the field names, `[X]` on the interpretation.** The strings are certain; that they are a
  persisted record is inferred from their `key: value` shape, from being distinct from the wire header
  (`RP-Registkey: %s`, different capitalisation and prefix), and from the field set being exactly what a
  client would need to keep. Not corroborated against real stored data: the vendor client is not
  installed on the machine this was done on, so its actual store was never located or read.

  Ripcord differs deliberately: it keeps the last address as a *cache* and rediscovers by `host-id` only
  when a probe at that address fails. Faster in the common case, identical in outcome, at the cost of the
  stored address being briefly wrong where the vendor's simply does not exist.
- `host-request-port: 997` differs from the port 987 cited in the public router-configuration
  documentation referenced in the research log for "remote wakeup." Resolved by our own PS4 capture
  (2026-08-03): the difference is PS4 versus PS5. 987 is a PS4's discovery/wake port; a PS5 discovers
  and wakes on 9302; and the advertised `host-request-port:997` is not where wake goes on either (see
  the LAN wake and PS4-family sections below). This capture did not exercise the announced port.
- `system-version` is an 8-digit numeric firmware version string. The firmware version is therefore
  discoverable up front, before any session is established, which serves the version-detection
  mitigation noted against the "console firmware updates silently change wire format" risk.
- In the vendor control DLL the discovery, search and wake sockets are one family at about RVA
  `0x1ee000`-`0x220000` (2026-09-03): `SRCH` to 9302 from source port 9303 with `00030010`/`00020020`,
  and the `SRC3`/`SRC2` probe.

No further use of the discovered `host-request-port` was observed in this capture. The client
proceeded directly to the TCP control channel below, using the console's already-known LAN address
and control port, most plausibly cached from a prior session, since this is a "known console". Wake
does not use the announced port either: see the LAN wake and PS4-family sections below.

*Evidence:* `cap53`, `dll-5.5`.

## The alternate control channel: plain TCP

Where every earlier capture's session-establishment exchange (`ps5-v2-control-plane.md`) rode
on RUDP-wrapped UDP port 9303, this capture's equivalent exchange happened over a plain TCP
connection to port 9295 (the low end of the same 9295-9297 port pool documented in
`ps5-session-transport.md`; see that document's note on port selection being pool-based, not
fixed).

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
- **`POST /sie/ps5/rp/sess/rgst` was never sent.** The client went straight from SRCH discovery to
  `/sess/init`, presenting a registration key that was still accepted. The string `rgst` appears
  nowhere in the capture.
- The registration key presented was the same value observed in every other capture of this
  console+account pair (LAN reconnect, WAN, and the online-first-pairing capture). It is a stable,
  transport-independent, account+console-scoped identifier, not something re-issued per transport
  or per network path.
- The request/response headers (`RP-Registkey`, `RP-Pubkey`, `RP-Hmac`, `RP-Nonce`, `RP-DevACha`,
  `RP-DevAChaTag`, `RP-Data`, `RP-Tag`) are otherwise identical in name and apparent structure to
  the UDP/9303 exchange. Only the transport differs, not the application-layer protocol.
- `User-Agent` on this capture's requests was `remoteplay OSX` (see the platform-varies note
  already in `ps5-v2-control-plane.md`).

**Read as**: the console (or the client, or both, adaptively) chooses between two equivalent
control-channel transports: RUDP-over-UDP/9303 for cloud/relay-mediated connections, and plain
TCP on a pool port for connections to a directly-reachable LAN console. Both carry the identical
`RPCS` binary frame protocol once established.

**Update (2026-07-12): the TCP path is not offline-specific.** A later home-LAN capture (console
fully online, normal cloud sign-in completed) also used plain TCP on a pool port (9295) for
control, with the UDP stream on 9296/9297. So the TCP control channel is the normal path for a
directly-reachable LAN console, regardless of the console's own internet state, not a fallback for
offline consoles. The RUDP/UDP-9303 path was seen on the cloud-relay WAN case. Current best
reading: LAN-direct → TCP control; relay/WAN → RUDP-over-UDP control. The `/sess/rgst`-skip
question below is therefore better framed as "does the LAN-direct/TCP path skip `rgst`": still not
fully isolated, but no longer plausibly explained by the console being offline, since the
online-console LAN case behaved the same way.

## The stream

The high-volume A/V+input stream in this capture ran on UDP port 9296 (not 9297: pool selection
again, not a fixed port), and its packet structure (channel byte, size classes: ~1459/1466 B
video fragments, 310 B audio, 70/71 B control) is identical to the 9297 stream documented in
`ps5-av-stream.md`. No differences were found beyond the port number itself.

## What this changes for the plan

- **A LAN-only implementation must support two control-channel transports**, not just the
  RUDP/UDP-9303 one documented first: a plain-TCP alternative on a pool port, which now looks like
  the primary path for a directly-reachable LAN console (seen in both the offline-console case
  and a fully-online home-LAN case, see the update above). Prioritize TCP control for Phase 1's LAN
  target accordingly.
- **`/sess/rgst` is not always required.** A client presenting a valid, previously-obtained
  registration key can sometimes skip straight to `/sess/init`. The online-pairing capture did
  carry `/sess/rgst`, which suggests its presence correlates with the transport/path chosen (or
  with whether the key needs cloud re-validation), not with "first connection ever."
- **UDP 9302 SRCH discovery is now fully specified** and ready to implement for Phase 1's LAN
  discovery.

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

## PS4 — same protocol, family-parameterised  **[W]** from our own capture (2026-08-03)

A PS4 remote-play session (account/PIN login, then LAN reconnects) captured on the same LAN shows the PS4
speaks the same Remote Play protocol as the PS5 documented above: the discovery/wake exchange, the TCP
9295 HTTP-like control channel with an encrypted body, and the UDP 9296/9297 Takion four-way handshake all
match. Only five wire values differ, and each is a straightforward console-family parameter:

| Parameter | PS4 (our own capture) | PS5 (our own captures) |
|---|---|---|
| Discovery + wake UDP port (`SRCH`/`WAKEUP`) | **987** | **9302** |
| `device-discovery-protocol-version` (SRCH + WAKEUP) | **`00020020`** | **`00030010`** |
| Control-listener-arming probe (UDP 9295, **from** UDP 9295) | **`SRC2`** → reply **`RES2`** | **`SRC3`** → reply **`RES3`** `[V]` (to the vendor's probes); what earns a reply is `[X]`, see below |
| `/sess/*` URL family segment | **`/sie/ps4/rp/sess/…`** | `/sie/ps5/rp/sess/…` |
| `RP-Version` header on `/sess/rgst` | **`10.0`** | `1.0` |

All five were already in our code as PS4 groundwork (`HalyardConsolePlatform.Ps4`,
`HalyardRegistrationMessage.EndpointPath`/`RpVersion`, `HalyardControlSearch`); this capture is their first
on-wire confirmation. There are two distinct probes, exactly as on PS5: the 4-byte binary `SRC2`/`RES2`
sent before the TCP 9295 control connect (whether the console needs it is `[X]`, see below; in the capture,
client→`.255:9295` `SRC2`, then console→client `RES2 01 05 00`), and the HTTP-like `SRCH * HTTP/1.1`
discovery/wake broadcast on 987. Do not conflate them.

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
which pins the field as a signed 32-bit decimal (a detail the positive PS5 sample left ambiguous). The
`/sie/ps4/…` path had been noted in `ps5-remoteplay-v1-spec.md` §2.0 only as DLL-present; this is its first
on-wire confirmation.

**That 987 wakes a PS4 is settled `[V]` (four further captures, 2026-08-03).** The first capture's wake drew
zero replies because that console still had network-wake disabled; once re-enabled, all four show the console
answering `SRCH` with `620 Server Standby` (resting), then, after a `WAKEUP` to `:987`, `200 Ok`
(awake) ~20 s later, followed by a stream. The `WAKEUP` is the only stimulus in between, so the PS4 LAN wake
path is fully `[V]`, mechanism and failure mode both.

### PS4 session control-field crypto — derived and validated **[V]** (2026-08-03)

Not the PS5 control-field KDF: a full parameter sweep with it (input order, output roles, the four context
keys, counters 0-2, three plaintext shapes) failed to reproduce the fields. The KDF
variant differs: the dispatcher `FUN_101ede80` selects one of ~15 variants by a mode at `[struct+4]` (protocol/
version discriminator; PS5 = 1, PS4 = 0) and then by RP-KeyType at `[struct+0]` (1/2/3/4/6). PS5 is (mode 1, keytype 2) →
`FUN_1fe340` (our existing `HalyardControlKdf`); PS4 is (mode 0, keytype 2) → `FUN_1fdd80`, reversed
statically from our own DLL:

```
material[i] = ((nonce[i] + 0x36 + i) & 0xff) ^ Tb[i]                        # Tb @ RVA 0x2fc86d, idx nonce[0]>>3
key[j]      = (((Ta[j] ^ companion[j]) + 0x21 + j) & 0xff) ^ nonce[j]       # Ta @ RVA 0x2fba45, idx nonce[7]>>3
```

Same role convention as PS5 (companion-derived = AES key, nonce-derived = IV material) and the same
field-IV/CFB machinery; only the context key differs, and it follows from the mode: `select_context_key(sel1=0)`
→ `B_eq_0` (PS5's mode 1 → `B_eq_1`). Validated three ways against our own capture: all three sessions' on-wire
`RP-Auth` reproduce byte-for-byte, `RP-OSType` decrypts to the readable ASCII `Win11.0\0`, and
`RP-Did`/`RP-StartBitrate` decrypt to structured/zero values. Implementation
needs PS4's two KDF tables added to the bundled interop constants (widening the committed-constants exception →
amend `NOTICE`) and the KDF/context selection keyed on console family.

*Evidence:* `cap53`, `dll-5.5`.

### PS4 A/V stream key schedule — same as PS5, **[V]** (2026-08-03)

The Takion `SESSION_REPLY` in our own PS4 capture parses as the identical PS5-v17 protobuf: `clientVersion = 17`,
`ecdhPublicKey` = 133-byte P-521, `ecdhSignature` = 32-byte HMAC-SHA256, empty `serverVersionString` (a
SESSION_REPLY has no `encryptedKey`; corrected 2026-09-26, `cap53` and `cap54` re-read). So the PS4 this project targets
negotiates the modern P-521/v17 stream handshake, not a P-256 "older protocol" (an early high-uncertainty
note, now corrected). Unlike the control-field KDF (dispatched by `mode`, giving PS4 its own variant), the stream
key schedule `DeriveDirection` is a plain SP800-108 block with no console-family or mode input. Only the
curve is version-dependent, and `clientVersion 17` selects P-521 through the existing `CurveForVersion`. So
`HalyardStreamKeySchedule` already covers PS4; no PS4-specific stream algorithm exists to derive. Handshake
structure is `[W]` (parsed from the capture). From the capture alone the key-schedule identity was only `[C]`:
a passive capture has neither ECDH private key, so the derived A/V keys can't be reproduced from it. It is
`[V]` since the validation below, which also rules out any separate engine-module re-dispatch.

**Validated on PS4 hardware + statically (2026-08-03), two independent ways:**
- **handshakeKey + ecdhSignature `[V]`.** Live Frida dumps of the client's stream-enable path (`FUN_1008b4b0`) gave the session
  handshakeKey for two sessions, and each console `SESSION_REPLY` satisfies
  `ecdhSignature == HMAC-SHA256(handshakeKey, ecdhPublicKey)` byte-for-byte.
- **`DeriveDirection` `[V]`: static proof, stronger than a dump.** The per-direction KDF is
  `FUN_1012d9e0` in the vendor control DLL (the clean v1 binary PS4 aligns with). It builds
  `info = 01 ‖ dir ‖ 00 ‖ handshakeKey ‖ 01 00`, `out = HMAC-SHA256(ECDH_secret, info)`, `key = out[0:16]`,
  `IV = out[16:32]`, byte-identical to `HalyardStreamKeySchedule.DeriveDirection` (the store
  `mov word[buf+0x13],1` confirms the `01 00` length field). It has no internal version/family branch and
  exactly two call sites, both in the single ECDH key-agreement routine (`FUN_0cb7cc`, `dir=2`; `FUN_0cb877`,
  `dir=3`; each passes the shared secret at `+0x388` and the HMAC function pointer at `+0x374`), gated only by
  ECDH success: no dispatcher, unlike the
  control KDF. Since this function's output was live-validated against PS5 hardware (2026-07-22) and PS4 provably
  runs the identical unconditional code, `DeriveDirection` is `[V]` for every PS4 session. A heap search for the
  raw key found nothing: two dumps of every rw- range hold no key‖IV window that verifies the capture's A/V
  (it isn't resident contiguously at dump time); the static proof supersedes it.

**Nothing open for PS4.** The 987 wake is now `[V]` (four captures show 620→WAKEUP→200), and the crypto path is
complete, every layer `[V]`/`[W]`.

*Evidence:* `cap53`, `cap54`, `cap56`, `cap57`, `dll-5.5`.

## What's still needed

- ~~Resolve the `host-request-port` 997-vs-987 discrepancy~~ / ~~determine what runs on the advertised
  `host-request-port`~~ — **resolved.** Wake does not use the advertised port at all: a PS5 wakes on 9302,
  a PS4 on 987. The 987-vs-997 split was a PS4-vs-PS5 difference. See the LAN wake and PS4-family sections
  above.
- A capture of local discovery + `/sess/rgst` actually occurring over the TCP path, to see whether
  `/sess/rgst` uses the same TCP transport or falls back to something else when it does occur.
