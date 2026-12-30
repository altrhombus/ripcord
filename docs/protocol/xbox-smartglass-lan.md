# Xbox SmartGlass LAN companion protocol — discovery and wake

A second LAN path to an Xbox console, separate from Remote Play. Remote Play
([`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md)) is cloud-brokered WebRTC with no LAN discovery;
this is the legacy SmartGlass companion protocol, which *does* run on the LAN: a console announces itself over it,
and a later, Xbox Live-authenticated phase opens an encrypted session (see The connect/session phase, specified in
[`xbox-smartglass-session.md`](xbox-smartglass-session.md)). There is also a LAN wake message, but this console does
not honor it (see Wake), so wake stays cloud-mediated as in Remote Play. **Discovery is the cloud-free part** — it
finds and identifies a console by address alone, with its certificate; the session itself needs Xbox Live sign-in.
It matters to Lanyard even though it is not the Remote Play stream.

Scope and the independent-implementation discipline are as in
[`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md). Everything below is derived from our own analysis
and our own wire; nothing comes from any third-party implementation. Nothing here is legal advice, and Ripcord
makes no claim about how any law applies to it.

**Status.** Findings are **`[C]`** (derived by our own static analysis of our own installed copy of the companion
app's native core) or **`[W]`** (observed on our own wire, against our own console). **Nothing is `[V]`:** no
finding has been reproduced by a finished Ripcord client. The discovery exchange is confirmed `[W]` on hardware; the
wake message's format is derived `[C]`, but the console was observed `[W]` not to honor it (it does not power on);
the connect/crypto phase is `[X]` (not yet derived). Vendor internals are cited by
image-relative RVA (`FUN_<rva>`) in the native core, per the naming rules; the message classes' own symbol names
are not reproduced.

## Transport

- **UDP, port 5050 `[C]/[W]`.** One datagram socket carries all three message kinds below. Port 5050 is a literal
  in the native core (rva 0x2c8f80, used by the socket setup at rva 0x13ec50 / 0x1560d0 / 0x13d8d0).
- **Addressing `[C]/[W]`.** The client sends discovery to IPv4 multicast `239.255.255.250:5050` or directed
  unicast to a console at `<console-ip>:5050`; wake is sent as a broadcast. In our own run the console answered a
  **unicast** probe to `<console-ip>:5050` but did **not** answer the multicast group, and it did not advertise
  the `_xboxda._tcp.local` mDNS service while reachable this way, so a client should keep a known address (or find
  the console by other means) rather than rely on multicast or mDNS for presence.
- **Byte order: big-endian.** Every multi-byte integer is written most-significant-byte first (the u16 and u32
  writers at rva 0x7ffa0 and 0x7fee0).
- **No cryptography on discovery or wake.** These messages are plaintext; the IV, protected-payload and trailer
  steps of the generic serializer are all no-ops for them (rva 0xf9430, 0xfe190, 0xbce0 return empty/zero).

*Evidence:* the `sg-core-static` and `sg-lan-discovery-wake` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

## Message framing `[C]`

Every message is a fixed **6-byte header** followed by a body. Header (big-endian, serializer at rva 0xf98c0):

| Offset | Size | Field | Notes |
|---|---|---|---|
| 0 | u16 | type | `0xDD00` discovery request, `0xDD01` discovery response, `0xDD02` wake request |
| 2 | u16 | payloadLength | length of the body in bytes |
| 4 | u16 | version | 0 on the messages below |

The type codes are dispatched by the message factory at rva 0xfce00.

**String encoding ("SG-string") `[C]/[W]`.** A string field is a u16 big-endian length (counting the bytes, not
the terminator), then the UTF-8 bytes, then one `0x00` (writer at rva 0xdd480: "write string length" then "write
string"; confirmed on the wire by a four-character console name coming back as `00 04` then the four name bytes
then `00`).

*Evidence:* the `sg-core-static` and `sg-lan-discovery-wake` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

## Discovery

### Discovery request (type `0xDD00`) `[C]/[W]`

Body is 10 bytes, big-endian (serializer at rva 0xfa160; body size 10 at rva 0xfa150):

| Offset | Size | Field | Default |
|---|---|---|---|
| 0 | u32 | flags | 0 |
| 4 | u16 | deviceType | client's device type (see note) |
| 6 | u16 | minVersion | 0 |
| 8 | u16 | maxVersion | 2 |

So a probe with the default fields is exactly 16 bytes:
`DD00 000A 0000` `00000000 0000 0000 0002`. The constructor (rva 0x1002a0) sets type `0xDD00`, version 0,
flags 0, deviceType 0 and maxVersion 2; the caller fills deviceType with its own device type (the companion app's
device-type vocabulary numbers desktop/store/phone clients from 1 upward `[C]`). The console answered the
default-field probe, so deviceType 0 is accepted `[W]`.

*Evidence:* the `sg-core-static` and `sg-lan-discovery-wake` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

### Discovery response (type `0xDD01`) `[C]/[W]`

The console replies to the sender on UDP 5050 with a body of, in order:

| Field | Type | Notes |
|---|---|---|
| flags | u32 | observed `0x00000006` `[W]` |
| deviceType | u16 | observed `1` (a console) `[W]` |
| name | SG-string | the console's friendly name, `<hostname>` |
| deviceId | SG-string | the console's unique id, `<duid>` (see wake) |
| certificate | X.509 (DER) | the console's SmartGlass certificate |

The certificate is an EC P-256 certificate whose subject common name is the console's device id (`<duid>`), issued
by a Microsoft SmartGlass issuing CA and short-lived (about a month in our capture). It is the console's end of
the key agreement used by the later connect phase.

*Evidence:* the `sg-core-static` and `sg-lan-discovery-wake` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

## Wake (type `0xDD02`) — format `[C]`, not honored `[W]`

The wake request's body is a single SG-string: the **target console's device id** (constructor at rva 0x1003f0
sets type `0xDD02`, version 0; the body serializer at rva 0xfcab0 writes just the device id). The packet for an id
of length n is `DD02` `len(2+n+1)` `0000` then the SG-string. The id the companion app passes is
`console.ConsoleId`, which equals the discovered `PrimaryDevice.Id` (managed: `GetXboxConsole` sets
`ConsoleId = primaryDevice.Id`; `PowerOn(console.ConsoleId)`). Which field of the discovery response becomes
`PrimaryDevice.Id` — the response's id string or the certificate CN — is not yet pinned `[X]`.

**This console does not honor the wake `[W]`.** A console in standby (Instant-on) keeps the UDP 5050 listener open
and is reachable (it answers ping) but does not answer discovery. Controlled cold-standby tests (console powered
down fully, then left resting, no physical interaction) did **not** wake it: repeated broadcast and unicast wake
requests on UDP 5050, tried with both id fields from the discovery response (the id string and the certificate CN),
produced no power-on over the poll window, while the console stayed otherwise reachable. The device id was verified
unchanged across the power-down (the certificate is reissued but its CN is stable), so a stale id is ruled out; the
packet matches the serializer above; and the console receives the traffic. An earlier apparent success coincided
with physical handling of the console and is discarded. The wake message is also provably self-contained: it is
built by the same `DiscoveryMessageFactory` (rva 0xfce00) as discovery, and the serializer writes only the device
id (no client identity, no account binding, no token, nonce, timestamp or signature), so there is no further field a
client could add to it. So the message is complete and well-formed but the console declines to act on it: the legacy
unauthenticated LAN wake is not available here, consistent with Remote Play's wake being cloud-mediated (see
[`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md)). A wake this console would honor must be a different,
authenticated mechanism, not this message. Which discovery-response field
would be the id if the wake were honored (id string vs certificate CN) is therefore moot and stays `[X]`.

*Evidence:* the `sg-core-static` and `sg-lan-discovery-wake` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).

## The connect/session phase

Beyond discovery and wake the protocol opens an authenticated, encrypted session, specified separately in
[`xbox-smartglass-session.md`](xbox-smartglass-session.md): an 8-byte connection header, AES-encrypted protected
payloads with an appended signature, and a connect handshake whose key agreement uses the certificate from the
discovery response. Unlike discovery it is **Xbox Live (XSTS) authenticated**, so it is not cloud-free. Its
architecture is derived `[C]`; several byte layouts are still `[X]`.

## What this means for Lanyard

- A console can be **found and addressed on the LAN with no cloud dependency**, unlike Remote Play, and the
  discovery response hands back the console's certificate, which the connect phase needs. Discovery is small,
  plaintext and confirmed; a Lanyard LAN-presence feature could be built on it now.
- **LAN wake does not work on this console.** The wake message is derived and well-formed, but the console was
  observed not to honor it (above); like Remote Play, waking this console is cloud-mediated, not a LAN packet. A
  Lanyard LAN feature cannot assume it can wake the console; it can only find one that is already awake.
- Whether this path can carry a full Remote Play *stream* (versus only companion control) is unknown and depends
  on the connect phase and what channels it exposes.

*Evidence:* the `sg-core-static` and `sg-lan-discovery-wake` rows (2026-12-29) in
[`../protocol-research-log.md`](../protocol-research-log.md).
