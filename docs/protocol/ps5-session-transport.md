# PS5 Remote Play — session transport (RUDP framing)

Status: draft. The opening sections and the `RPCS` section rest on one capture session (see provenance log),
a **reconnect to an already-registered console**. Registration was captured later: the account route's
`/sess/rgst` cycle is under "The account-route control transport" below, and the PIN route is in
`ps5-v2-control-plane.md` §1.

Source: our own packet capture, on our own LAN, of traffic between a real PS5 and a connected client, at
IP/port level only, 2026-07-10.

**Redaction note**: no keys, nonces, HMACs, session identifiers or captured cryptographic values are
reproduced here — only field names, offsets, sizes and structure, which is what a from-scratch
implementation needs. Addresses that identify real hardware are redacted on the same policy as
`../protocol-research-log.md`: public IPv4 appears as [RFC 5737](https://www.rfc-editor.org/rfc/rfc5737)
documentation space, and client-side addresses are described rather than printed.

## Scope of this document

The low-level reliable-UDP-style framing layer carrying both the HTTP-style session-establishment
exchange (`ps5-v2-control-plane.md`) and the binary `RPCS` control frames described below.
Video/audio streaming (a separate UDP flow, different port) and controller-input framing are not
covered here — see `ps5-av-stream.md`.

## Transport overview

| | |
|---|---|
| Protocol | UDP |
| Observed control port | 9303 (destination on the console side for this exchange) |
| Client port | ephemeral, one per session |
| Framing | Custom reliable-UDP-style layer, not a standard protocol Wireshark recognizes |

A separate, much higher-volume UDP flow was observed on port 9297 immediately after this exchange
completes — the multiplexed audio/video/input stream, documented in `ps5-av-stream.md`.
For where both of these fit in the overall client→PSN→console picture (cloud auth, the persistent
WebRTC signaling channel, and this direct LAN link), see `ps5-network-architecture.md`.

## RUDP header (observed on every packet in this flow)

**Superseded.** Both shapes below are the capture-only reading. "Phase 1" has the bootstrap layout and
"Phase 2 — the chunk layer" the main one: the `0xC0` at offset 0 is a 2-bit word count (3) beside the high
bits of an 11-bit length, not a flags byte; the length is that 11-bit field, not a byte of its own; and
`24 4F 24 4F` is a pair of 16-bit port words (9295, the control port), not a fixed 4-byte magic.

**Bootstrap sub-phase**: 88-byte datagrams, their count not fixed ("Phase 1"). The 20-byte values are the two sides'
`localHashedId` values from signaling, each known to the other in advance, not a cookie the console echoes.

**Main sub-phase** (all subsequent packets):

| Offset | Size | Field | Notes |
|---|---|---|---|
| 0 | 1 byte | Flags | Constant `0xC0` in every packet checked across every capture. |
| 1 | 1 byte | Payload length | Exactly equals the length of the rest of the UDP payload (wire length minus the 42-byte Ethernet/IPv4/UDP prefix), in every packet checked. |
| 2 | 4 bytes | Fixed magic constant | `24 4F 24 4F` in every capture checked, across four independently-established sessions, so not a per-session connection ID. |
| 6 | 4 bytes | Unknown, varies per packet | Sequence/ack-like field, not decoded here. |
| 10+ | rest | Payload | Either an HTTP/1.1 request/response line (see `ps5-v2-control-plane.md`), the 4-byte ASCII magic `RPCS` marking a binary control frame (below), or a short frame with no visible payload beyond the header (22 or 30 bytes observed) - very likely a pure ACK for the RUDP layer, interleaved between the larger frames in both directions throughout the exchange. |

Every application-level frame (HTTP request/response or `RPCS` frame) was observed to be followed
shortly after by one of these short ACK-like frames from the receiving side, consistent with a
per-frame ACK.

## The account-route control transport (UDP 9303) — derived 2026-09-03 **[C]**

> **Provenance.** Derived from our own capture (our own client, console and account; `cap64`,
> 2026-09-03). The account route's `/sess/rgst`, `/sess/init` and `/sess/ctrl` all
> run over this transport; a PIN-route console uses plain TCP 9295 for the same HTTP shapes instead.
>
> **The capture is a WAN pair.** The client sat on a phone hotspot with the console off that network, so
> every exchange below went to the console's reflexive address on 9303. The LAN candidate was probed and
> never answered. **[X] Whether a same-LAN client may skip straight to the chunk layer is untested**; the
> engine performs the prelude either way.

*Evidence:* `cap64`.

### Phase 1 — the 88-byte INIT/COOKIE prelude (types 6 and 7)

Datagrams of exactly **88 bytes**, sent before any chunk traffic. Their count is not fixed: the opener repeats
its `Init` until it is echoed, and three captures hold 6, 17 and 19 `[W]`. Layout (all fixed-size,
little-endian for the leading type):

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | Type, LE32: **6** = INIT (both directions), **7** = COOKIE-ECHO |
| 4 | 20 | **Sender's `localHashedId`** — the same 20-byte value that side published in its signaling OFFER |
| 24 | 12 | Zero |
| 36 | 20 | **Peer's `localHashedId`** — known in advance from the peer's OFFER |
| 56 | 12 | Zero |
| 68 | 4 | Two BE16 fields, `(a, b)`: the **tag pair**. The opener sends `(0x0001, X)`; the answering side replies with them **swapped**, and keeps that form for the rest of the association. This is how to tell which side opened: in a same-LAN vendor capture the client sent `0001dee0` and the console answered `dee00001`, i.e. the console *responded* |
| 72 | 4 | **A counter, not a LAN/WAN discriminator** `[C]`. Zero in the console's `Init`; in a client's it is a small value that grows over the client's lifetime: across every 9303 capture we hold it takes `0x00`, `0x03`, `0x17`, `0x19`, `0x1c`, `0x1e`, `0x3f`, `0x145`, `0x146`, rising within each capture series. Not `0x19` for WAN and `0x40` for same-LAN: the same-LAN no-PIN capture sends `0x145`, and `0x40` appears in no capture of the vendor client. **Ripcord sends a fixed `0x40` when it opens and zero when it answers `[X]`**; a PS4 completed the prelude and paired with it. It travels with the field below: an echo mirrors the pair `(this, the offset-76 value)` from the `Init` it answers |
| 76 | 4 | **The sender's own value in an `Init`, returned verbatim by the peer's echo.** In an `Init` it is the *sender's own* (the two sides announce different values); in the client's type-7 it is the *console's*. The console's is a microsecond timestamp, near-certainly: a live console's value rose by ~500,190 between `Init`s sent half a second apart, every time. So the exchange is a periodic RTT probe rather than a one-shot handshake: the peer probes for as long as the association lives (every 0.5s while opening, every 10s once established) and **each probe must be echoed**. A client that echoes once and goes quiet is dropped after about ten seconds. Not zero in the client's `Init`. What a client should put in its own `Init` is `[X]`: the engine sends a fixed random value |
| 80 | 8 | **The sender's obfuscated view of the peer's own address and port** `[C]`. Zero in an `Init`; in a `CookieEcho`, `peerIPv4 XOR tagPair` (4 bytes) then `peerPort XOR tagPair >> 16` (2 bytes) then two zero bytes — the tag pair being the one in that same datagram. STUN's `XOR-MAPPED-ADDRESS` trick with the tag pair standing in for the magic cookie, and it does the same job: each side tells the other which address it is actually reached on. Confirmed on all six bytes against every echo in every capture we hold, both directions, LAN and WAN |

**This is the join between the cloud signaling and the direct transport [C].** The 20-byte blobs are the
`localHashedId` values from the two OFFERs. A client therefore cannot open this transport without having
completed the candidate exchange; the console's `localHashedId` arrives only in its OFFER.

*Evidence:* `app-startup-connect-and-pair-online-first-time-no-pin`, `cap64`, `cap65`, `cap124`, `cap131`.

### Phase 2 — the chunk layer

Every subsequent datagram is one or more **chunks**, concatenated with no padding:

| Offset | Size | Field |
|---|---|---|
| 0 | 2 | BE16 header. Bits 15..14 are a **count of 16-bit words in the prefix, this word included** — so 1, 2 or 3, and `count - 1` port words follow. Bits 13..11 are **reserved and masked away by the receiver**. Bits 10..0 are the chunk's **total length including this word** `[C]` |
| 2 | 2 | Present when the count is 3: the first port word. `0x244F` = 9295, **the control port** `[C]`. The receiver does not key its lookup on this one, so which of the pair is "source" is `[X]` |
| 4 | 2 | Present when the count is 3: the second port word, likewise `0x244F`. **This is the one the receiver demultiplexes on** `[C]` |
| 6 | 1 | Chunk type (below) — offset 6 for a count of 3, 4 for a count of 2, 2 for a count of 1 |
| 7 | 1 | Flags: `0x30` on nearly all chunks, `0x2F` on a few, `0x00` on the server's cookie/close |
| 8 | .. | Type-dependent |

**The word count, and two superseded readings of it `[C]`.** Read from the vendor library's own receive loop
(`FUN_22c100`), which does:

```c
word  = read_be16();
len   = word & 0x7ff;                    // 11 bits, not 14
count = (word >> 8) >> 6;                // 1..3; zero abandons the datagram
if (len < count * 2) break;              // must cover the prefix it claims
body  = len - count * 2;                 // count includes the header word
```

then reads `count - 1` further words and dispatches on `count - 1`:

- **count 3** (every chunk this protocol sends): two port words, and the connection is looked up by the
  *second* one.
- **count 2**: one port word, which the receiver requires to equal **both** the local and the peer port
  (`ctx+0x206` and `ctx+0x22a`) of the connection it selects.
- **count 1**: no port words; the receiver matches on the peer address record alone.

The `0x244F` pair is not fixed structure: it is what a count of 3 means, and a peer may send either shorter
shape, for which a parser assuming an 8-byte prefix puts the type and flags two bytes out of place. The
length is 11 bits, not 14: a 14-bit parser reads a chunk with anything set in bits 13..11 as thousands of
bytes long and abandons the datagram. The 11-bit field caps a chunk at 2047 bytes total, so a sender with
more to say must fragment; the 744-byte `rgst` POST fits. The engine's reader is `read_chunk` in
`engine/ripcord-proto/src/dgram/wire.rs`.

`0xC0…`/`0xC1…` are just the high bits of that length, not distinct message types — a datagram of 286 bytes
begins `C1 1E` (0x11E = 286). Concatenation is real and must be handled: the `rgst` POST arrives as a
12-byte type-`0x20` chunk immediately followed by a 744-byte type-`0x02` chunk in one 756-byte datagram.
That is a PS5 request from the vendor's Windows client, which sends neither `RP-Hmac` nor `RP-SupportCmd`; the
newer client's request with both is 12 + 819 = 831 bytes (`ps5-remoteplay-v1-spec.md` §2.0.1) `[W]`. The ack
may also travel in a datagram of its own, ahead of the data `[W]`.

*Evidence:* `app-startup-connect-and-pair-online-first-time-no-pin`, `cap64`, `cap65`.

#### The type byte is a flags bitmap `[C]`

Read from the vendor library: its header codec guards with a **mask** (`(type & 0x24) == 0x24`) and its
connection engine branches on a single cookie-present bit. The bits, so far as they are evidenced:
`0x02` carries data · `0x20` carries an acknowledgement · `0x04` carries the extra 16-bit field · `0x80` is
connection control · `0x10` carries a cookie. So `0x24` means *ack **and** extra*, which is why
only that combination has a trailing field, and `0x80`/`0x90`/`0xD0` are hello / hello-with-cookie /
cookie-offer. The table below therefore lists **observed combinations**, not an enumeration.

#### The responder role exists, and how it works `[C]`

The client library implements the *listening* side, which no capture of ours can show:

- A **bare hello** is copied into a 36-byte record and pushed onto a ring buffer (a listen/accept queue).
- A **cookie issuer** dequeues it, takes `now/1000` as a network-order timestamp, mixes `rand()`, and runs
  **SHA-256** — confirmed by both the 104-byte context seeded with 32 bytes of initial state and the presence
  of SHA-256's initial constants in the module, with SHA-1's absent.
- A **hello carrying a cookie** takes the other branch: SHA-256 is recomputed over
  `(client_timestamp ‖ 4 bytes ‖ a stored value)`, its **first 24 bytes** compared against the received
  cookie — the same 24-byte cookie region the captures show — and rejected if older than a staleness window.

So the responder position is a **supported protocol role**, not a gap. Two consequences for an
implementation: a cookie is opaque to the peer, so issuing 24 bytes of anything works *provided the issuer
does not later validate them*; and a faithful implementation must recompute rather than remember, because
that is what the vendor does.

The console never opens a chunk connection in any capture. The client always does, being the side with a
request to send, and the console only answers.

#### Chunk types

| Type | Direction | Body after the prefix (8 bytes for the word-count-3 shape this protocol sends) |
|---|---|---|
| `0x80` | client | `seq`(2) · `0B 01 01 00 01 00` · **connection tag**(4, random per connection) · `05 82` |
| `0xD0` | console | no seq · `00 00 00 02` · zero(4) · `81 20 00 96` · `84 D0 00 00 00 00` · **24-byte cookie** |
| `0x90` | client | exactly the `0x80` body, then the console's cookie region echoed verbatim |
| `0xA0` | console | `seq`(2) · `ack`(2) · `0B 01 01 00 01 00` · console tag(4) · `05 82` |
| `0x20` | either | `seq`(2) · `ack`(2) — a pure ack, typically prepended to a data chunk in the same datagram |
| `0x02` | either | `seq`(2) · **payload** — HTTP/1.1 text, or a binary control frame |
| `0x12` | console | `seq`(2) · 6 further bytes · **payload**: a data chunk the console repeats while it is unacknowledged, same `seq` and payload `[W]`. The six read `8A 04`, an attempt count (`01 00`, `02 00`), then a 16-bit value that grows with the wait `[I]`; what they mean is `[X]`, and bit `0x10` is no 24-byte cookie here. The engine skips them and acknowledges |
| `0x24` | either | `seq`(2) · `ack`(2) · 2 further bytes, **[X] unexplained** (values 0x21–0xD2, no checksum or window relation found) |
| `0x26` | console | `seq`(2) · `ack`(2) · 2 further bytes as in `0x24` · **payload**: an 8-byte control frame the console otherwise sends as a `0x24` and a `0x02`, seen once, and the client's next ack counted it as data `[W]`. Reading it as the `0x24` and `0x02` bits in one chunk is `[X]`. The engine reports an unknown type and neither delivers nor acknowledges it |
| `0xC0` | either | no seq · zero(4) · the sender's connection tag: the teardown. The console sends it after each response it serves; no vendor client sends one in our captures `[W]`. Ripcord sends one with its own tag, in the console's shape `[X]`, when it ends a connection the console has not closed (`failure-signatures.md`, "Rendezvous route") |

`05 82` = 1410 decimal, constant across every connection in the capture, in the position an MTU or receive
window would occupy — **[X] read as MTU, unconfirmed.** `0B 01 01 00 01 00` is likewise constant and reads
as a version/capability block.

**Sequence numbers are BE16.** Each side picks a random initial value and increments by one per data chunk
sent (an ack chunk carries the current value and spends none); the `ack` field carries the peer's next
expected value.

*Evidence:* `cap64`, `cap65`, `cap66`, `cap124`.

#### The library this framing belongs to `[C]`, 2026-09-03

This framing is not account-route-specific. A leftover assert path in the vendor control library places this code in
a reliable-UDP component with its own networker, this header codec, **a chunk aggregator** (chunk
concatenation, as in the 756-byte datagram above that splits into a 12-byte ack and a 744-byte data chunk)
and a socket layer. So this is the vendor's **reliable-UDP library**, multiplexing
logical streams by the port pair: Takion's A/V on one, the 9295 control stream on another. That is the
structural reason `rgst`/`init`/`ctrl` are byte-identical over 9303 and TCP 9295 — same stream, different
wrapper — and the reason the `0x24` acknowledgement and the `0xD0` cookie are
**control messages of that library** rather than anything the account route invented. In the 5.5 control DLL the transport sits at about `0x225000` to
`0x23e000`: socket wrappers `FUN_233460` and `FUN_233430`, a select-based receive pump `FUN_23d390`, five
send paths, and the hello's `0x0582` four times there and nowhere else.

#### Who opens it, and why it matters `[C]`

Every capture we hold has the client winning the prelude race, including four same-LAN pairings, and in each
the console answers the client's hello with a cookie. The race can go the other way: the console begins
probing the instant the client's signaling `ACCEPT` reaches it, and ignores an `Init` sent before it has
received the client's `OFFER` over the push channel, leaving the client the prelude's responder. That does
not matter: the client opens the chunk connection in either prelude role, so complete the prelude in
whichever role the console leaves and then open the connection.

The client's first hello frequently goes unanswered and its second, about a second later, is the one the
console replies to — so a single attempt proves nothing.

*Evidence:* `cap91`, `cap94`.

#### The handshake, and one connection per request

    client  0x80  hello (tag, mtu)
    console 0xD0  cookie
    client  0x90  hello + cookie echoed
    console 0xA0  accept (its seq, acking ours)
    client  0x20  ack  +  0x02  data: "POST /sie/ps5/rp/sess/rgst HTTP/1.1 …"
    console 0x02  data: "HTTP/1.1 200 OK … " + the encrypted pairing record
    console 0xC0  close

**Each HTTP request opens its own chunk-layer connection** and is torn down after the response — the
requests carry `Connection: close`, and the capture shows the full `0x80…0xC0` cycle three times over, once each
for `rgst`, `init` and `ctrl`, with a fresh connection tag and fresh initial sequence numbers each time.
So **registration needs exactly one cycle** and never touches the `0x24` ack chunks, whose trailing field is
`[X]`.

#### What rides inside a `0x02` chunk

Either HTTP/1.1 request/response text, or — once `ctrl` has completed — the **same binary control frames
the PIN route carries over TCP 9295**: `[u32 payload_len][u16 type][u16 flags][payload]`. The capture shows
`0x8004` (the encrypted login passcode), `0x0033` (session ready) and the `0x00FE` heartbeats inside these
chunks, byte-identical in shape to the TCP path. The control-frame codec is therefore transport-independent.

#### Control-frame payloads are readable — the counter model `[V]` (2026-09-04)

A payload-carrying control frame is encrypted with the **§2.1 control-field cipher**, on a counter that is
**per-connection and shared across the whole direction**: the console's `/sess/ctrl` *response* spends
counter 0, and every payload-carrying frame after it takes the next one, in arrival order. Heartbeats carry
no payload and spend nothing. Each direction has its own counter starting at 0, which is why the client's
first frame is counter 5: its five `/sess/ctrl` request fields spent 0–4. That is a PS5; a PS4's
`/sess/ctrl` request spends four, so its first frame is counter 4 `[C]` (`ps5-remoteplay-v1-spec.md` §2.1). The passcode's payload is its four
ASCII digits under the same context key as `RP-Auth` `[V]` (`cap50`, 2026-08-03). In the client the encrypt
and decrypt counters are `conn+0xe48` and `conn+0xe50`, over the same key and material (2026-09-05).

Confirmed with a **known-plaintext oracle**: the session-id frame decrypts at counter 2 to a
length-prefixed ASCII `"InvalidSessionId"`, and at no other counter in 0–31 to anything at all. Every
subsequent frame in the same session then lands on structured plaintext at the counter the model predicts:

| Type | Dir | Counter | Payload plaintext | Reading |
|---|---|---|---|---|
| `0x0005` | ← | 1 | `00` / `01` | **login result: `00` accepted, `01` rejected** — see below |
| `0x0033` | ← | 2 | `10` ‖ `"InvalidSessionId"` | session id, length-prefixed — literally the same string the `SESSION_REQUEST` carries |
| `0x0017` | ← | 3 | `02 00 04 02 24 00 55 12 34` | a counted list — see below |
| `0x0016` | ← | 4 | `01 FF` | one 16-bit value — see below |

This does not bear on the "high entropy, no plaintext structure visible" note in the `RPCS` section further
down: that describes the v2 control plane's frame, which is sealed differently (`ps5-v2-control-plane.md`
§9). Anything still marked `[X]` above is unknown *content*, not unknown encoding.

A `0x0003` frame (4 bytes) arrived after a rest-mode ack (`0x8050`, itself a 4-byte opaque payload,
2026-08-03); its meaning is `[X]`.

#### Frame shapes from the client's own receive dispatcher (2026-09-05)

`FUN_102089b0` is the client's control-frame handler — the receive counterpart of the sender, reached from
`FUN_10209b00` once a frame has been decrypted. It switches on the frame type, and each case states the
length it demands, which is a decode even where the meaning is not:

| Type | Length | Shape | Then |
|---|---|---|---|
| `0x0016` | exactly 2 | one 16-bit value | raises internal event `0x26` |
| `0x0017` | `count * 4 + 1` | a **count byte**, then `count` entries of two big-endian `uint16` | raises internal event `0x27` with the count |
| `0x0041` | exactly 8 | eight bytes, copied verbatim and not interpreted here | raises internal event `0x21` |

A frame whose length does not match is dropped silently: these are not variable-length payloads to be parsed
loosely.

`0x0017`'s live payload decodes exactly: `02 | 0004 0224 | 0055 1234` is count 2 followed by the pairs
(4, 548) and (85, 4660). **[X]** what the pairs mean — 548 is the size of the bandwidth probe's datagrams,
which may be nothing. `0x0016`'s byte order is **not** determinable from one sample: the surrounding protocol
is big-endian, but this field is loaded natively where its neighbours are assembled byte by byte, and `01 FF`
is unremarkable read either way. Nothing depends on any of the three.

#### `0x0005` is a status byte, and the old note about it was an artefact `[C]` (2026-09-05)

`00` means the passcode was accepted, `01` means it was wrong. Established by controlled experiment against
one console, one variable changed: the right passcode drew `00`, a deliberately wrong one drew `01`,
repeatedly. Values other than these two have not been seen. After a wrong one the console takes another
`0x8004` on the same connection: six in a row drew no lockout (2026-08-03).

The prompt is a `0x0004` frame with no payload, and no header announces it: a locked console's `/sess/ctrl`
response carried `RP-ReqMoreInfo: 0` (`cap50`, 2026-08-03).

A client that does not read this byte cannot tell a wrong passcode from a right one: both look like "no
session-ready before the timeout". On the rendezvous route session-ready is slow: the console answers the
login in ~0.2 s and then renegotiates the connection, running a second candidate exchange over the cloud
before declaring the session ready at ~5.0 s (measured), so a short timeout reports a correct passcode as
rejected. On the LAN the result came about 20 ms after the submit and session-ready about 2.3 s after a
correct one (2026-08-03).

One run sat for twenty-five seconds with nothing after the passcode, on a console locked by idling rather
than woken from standby; `[X]`, unexplained.

*Evidence:* `cap50`, `cap51`.

#### The client's frame senders, from first-party static RE (2026-09-05)

From our own installed client's control DLL, analysed independently. Everything is cited by RVA.

`FUN_1020a0a0(type, payload, length)` is **the** client→console control-frame sender: it encrypts `payload`
with the §2.1 field cipher (it is one of only seven callers of the field-encrypt `FUN_101f8cc0`) and emits
the 8-byte frame. It has 27 wrapper functions, one per frame type, which between them give the client's
whole vocabulary and each frame's payload length:

| Type | Len | Type | Len | Type | Len |
|---|---|---|---|---|---|
| `0x08` | 2 | `0x09` | 1 | `0x0d` | 16 |
| `0x0e` | 24 | `0x11` | 16 | `0x13` | var |
| `0x14` | 16 | `0x18` | var | `0x19` | 16 |
| `0x20` | 1 | `0x23` | var | `0x25` | 4 |
| `0x30`/`0x31` | 2 | `0x36` | 4 | `0x40` | 2 |
| `0x50` | 0 | `0x68` | 16 | `0x106` | 1 |
| `0x505` | 16 | `0x50a` | 12 | `0x902` | 12 |
| `0x910`/`0x911` | 4 | `0x8004` | 4 | `0x8064` | 8 |

Five of its entries are independently confirmed by our own captures: `0x50`/0 (rest mode), `0x8004`/4 (login
passcode), `0x36`/4, `0x910`/4, `0x0e`/24, all matching the lengths observed on the wire. The table holds 26 types against the 27 wrappers counted; which one it lacks is open. `0x0e`
is sent near teardown, with or without rest mode and after failed logins (2026-08-03); what it means is
`[X]`.

`0x0d` and `0x0e` are emitted as `0x50d`/`0x50f` instead when `FUN_101dec40` returns non-zero, which happens
for four values of an internal mode word. The captures of both console families carry the low forms (the frame
type and length sit in the clear in the 8-byte header; only the payload is encrypted), so `0x0d` is the form
to send.

#### `0x000d`'s structure — solved; its field meanings are not (2026-09-05)

`FUN_1020c1c0` builds it. The payload is **four `uint32` in network byte order** — each of the four goes
through `FUN_101ee560`, a thunk onto `FUN_101fee50`, which is a bare `htonl` — read from a four-slot object
at `+4`, `+8`, `+0xc`, `+0x10` and emitted in **that** order. `FUN_1021dc10` refuses to produce the payload
at all unless **all four slots differ from `-1`**, which is their initial value: the frame is not sent until
every slot has been measured. It goes out a second or two after the bandwidth probe finishes, on both routes,
and the console answers `0x0010` (8 bytes).

What the four are is **`[X]`**, and is not guessed at here. What the binary does say:

- The slots are written by exactly four setters (`FUN_1021dce0`→`+4`, `FUN_1021dcc0`→`+8`,
  `FUN_1021dcd0`→`+0xc`, `FUN_1021dc70`→`+0x10`), each reached through one thunk, and **all four are fed
  from a single event dispatcher, `FUN_101f2710`**, from its cases 4, 6, 7 and 8.
- Case 6 sets `+4` alone, case 7 sets `+8` alone, and case 8 sets `+0xc` and `+0x10` **together** — so the
  four slots are three independent measurements, the last being a pair. The dispatcher records the same
  three as mask bits 1, 2 and 4 alongside.
- **`+0x10` is a time in milliseconds.** Case 4 writes it as `value / 1000` where case 8 writes the same
  quantity raw, which is a µs→ms conversion and nothing else.
- The client's probe module reports its results in exactly two log lines, one carrying rtt as an integer and
  one carrying mtu and bw as integers and loss as a float, so the probe yields **exactly four quantities:
  rtt, mtu, bw and loss**, which is the number of slots.

**Where that leaves it (2026-09-05).** `+0x10` is **rtt**, derived: it is the millisecond slot above, and rtt
is the only time among the four. The remaining three (`+4`, `+8`, `+0xc`) are **mtu, bw and loss in an order
that is still `[X]`**. Three further constraints:

- `+8` is written **only** by dispatcher case 7, and is the one slot the combined case-4 event does not
  carry. The other three arrive together there.
- `+0xc` is written **together with** `+0x10` (rtt) by case 8, so whatever it is, it is measured by the same
  test as the round trip rather than by the mtu or bandwidth tests.
- `loss` is a float in the logs and a `uint32` on the wire, so it is scaled somehow, which is itself a hint
  as to which slot it is, since a scaled loss and a raw mtu look nothing alike in a capture.

**The ordering does not appear to matter `[V]` (2026-09-05).** Three live sessions identical in every other
respect sent `[10000, 1454, 0, 0]` (our own figures, in a guessed slot order), `[500, 500, 500, 500]` and
`[0, 0, 0, 0]`, and streamed indistinguishably. **The console requires the frame and does not read it**, at
least not in any way that reaches the stream. Send real values anyway (`probe_report_plaintext` in
`engine/ripcord-proto/src/sess/ctrl.rs`).

Settling the ordering would need the event producers traced back through the pump (`FUN_101f0560` is the
dispatcher's only caller; events arrive on a queue as category `0x1a`, subtypes 4/6/7/8) or dynamic
analysis.

#### SOLVED — both "route-specific" refusals were one bug of ours, and neither was crypto (2026-09-05)

A payload chunk's sequence must **advance per payload**. A sender that reuses the sequence the console hands
out in its accept has its first payload on each connection taken and every later one discarded as a
duplicate; the console's acknowledgements keep asking for the next sequence. Request/response never shows
it: `rgst`, `init` and `ctrl` each open a fresh connection and send exactly one payload. The casualty is the
persistent control channel that follows, with two symptoms that look route-specific:

- the login passcode is ignored, and
- `SESSION_REPLY` carries no ECDH material, because the console will not arm its stream service until the
  client reports its probe results (`0x000d`), and that report is among the dropped frames.

With the sequence advancing, the rendezvous route completes: probe report → `0x0034` stream-ready → the
console serves the session.

`0x0910` is the one client frame with a guaranteed reply (`0x8910`), so it separates "our encryption is
wrong" from "the console is not reading us at all".

## `RPCS` binary control frame format

> **Scope:** this is the frame of the v2 control plane, which the captured client was speaking;
> [`ps5-v2-control-plane.md`](ps5-v2-control-plane.md) §9 has its full layout. The v1 control plane's frame
> carries no `RPCS` magic: it is the 8-byte header under "What rides inside a `0x02` chunk" above.

Observed structure, present in every `RPCS`-prefixed packet in the capture:

| Offset | Size | Field | Notes |
|---|---|---|---|
| 0 | 4 bytes | Magic | ASCII `RPCS` (`52 50 43 53`) |
| 4 | 4 bytes | Length | Big-endian; observed values (32, 33, 36, 37, 40...) matched the actual byte count of the field below exactly in every packet checked |
| 8 | *Length* bytes | Payload | High entropy (consistent with encrypted content) in every frame observed; no plaintext structure visible |

`RPCS` frames appeared in both directions (client→console and console→client) after the HTTP
exchange completed, at irregular intervals - consistent with an ongoing encrypted control channel
used for session keepalive/parameter negotiation once the initial handshake finishes, rather than
a one-time exchange.

**Transport-agnostic, confirmed**: the identical `RPCS` magic-plus-length-plus-payload framing was
later observed carried directly over a plain TCP byte stream (no RUDP wrapper at all) in a capture
where the console was reached via local discovery rather than the cloud/RUDP path - see
`ps5-local-discovery.md`. The `RPCS` frame format itself is independent of which underlying
transport carries it.

**Redundant transmission observed**: in one instance, the identical `RPCS` frame (same length,
same payload bytes) was sent three times in quick succession, each wrapped in an RUDP header
carrying what looks like a small attempt counter (1, 2, 3). Read as forward redundancy rather than
fragmentation, since all three payloads were byte-for-byte identical. Tentative.
