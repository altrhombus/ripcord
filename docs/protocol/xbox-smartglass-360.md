# Xbox 360 SmartGlass (Xbox Companion) LAN companion protocol

The companion protocol of the previous console generation, derived as a reference point for the current-generation
SmartGlass work ([`xbox-smartglass-lan.md`](xbox-smartglass-lan.md),
[`xbox-smartglass-session.md`](xbox-smartglass-session.md)). It is a different protocol generation, not the same wire
format; its value here is the lineage it shows (see "Cross-generation" below), not reuse.

Everything in this document is `[C]` (derived from static analysis of our own copy of the app). **Nothing is `[W]` or
`[V]`:** there is no Xbox 360 on hand to test against. Byte-level gaps are marked `[X]` in place.

The app is a WinJS/HTML shell over a native WinRT core; the HTML layer is UI, media and sign-in, and the wire protocol
and cryptography live in the native core. Vendor internals are cited by `FUN_<rva>` into that core.

## Authentication

The session is Xbox Live authenticated, the same service lineage as the current generation but an older token type: an
XSTS WS-Trust exchange (SOAP to `activeauth.xboxlive.com/XSts`) issues a **SAML v2.0** token. As with the current
generation, **only discovery is cloud-free; the session itself is cloud-authenticated.**

## Transport and discovery

A local transport over **UDP port 5000** (`FUN_503bc`) runs alongside a cloud transport. Discovery is a multicast to
**`239.255.255.250`** (the same group the current generation uses). The discovery port and the on-wire presence /
announce bytes are `[X]`.

## Message framing

A fixed header, all **big-endian `u32`** fields (writer `FUN_78e98`; the reader validates the magic in `FUN_7f438`):

| Offset | Field |
|---|---|
| `0x00` | magic `0xBEDABEDA` |
| `0x04` | length (total minus 4) |
| `0x08` | `u32` `[X]` (channel / sequence) |
| `0x0c` | version, constant `1` |
| `0x10` | `u32` `[X]` (channel / sequence) |
| `0x14` | `u32` `[X]` |
| `0x18` | format selector: `== 2` selects the extended 40-byte header |
| `0x1c` | message-type code (see below) |
| `0x20`, `0x24` | present only in the 40-byte extended header `[X]` |

The header is 32 bytes (40 in the extended form), then the message content, then the content is encrypted (next
section). String fields are **fixed-length UTF-8** (not length-prefixed, unlike the current generation's SG-strings);
scalars are 4-byte big-endian.

**Message-type codes.** An internal message enum is mapped to the on-wire `0x1c` code by `FUN_785f4`: enum `1` to
`0x80000001`, `2` to `0x80000002`, `3` to `1`, `4` to `4`, `5` to `2`, `6` to `3`, `7` to `0xb`, `8` to `0x400`; the
table continues past enum `8` `[X]`.

**Example body.** The presence-connected message (`FUN_79440`): content is a `u32` code (an enumerated value 1..7), a
`u32`, and a 64-byte UTF-8 string (device id / name). Each message type parses its own content after the shared header.

The message set seen in the core: presence (connected / disconnected), input, media state, keyboard, title (launch /
info / id), streaming, and console settings / join-session.

## Cryptography

Message content is protected with **AES-128-CBC** (cipher setup `FUN_92410`, key install `FUN_91af4`; the
serialize-and-encrypt path is `FUN_7f128`, decrypt `FUN_7f3e4`). The key blob is 16 bytes (key only) or 32 bytes (key
plus an IV or second key).

The AES key is **cloud-provisioned**, not derived on the LAN: it reaches the cipher setup from the cloud session setup
(`FUN_2f6c0`). The precise SAML-token to session-key derivation is `[X]` and will not close from static analysis of
this binary alone, because the key arrives from the cloud layer.

## Cross-generation

This generation and the current one are one lineage, two generations:

| | Xbox 360 (this doc) | Current generation ([`xbox-smartglass-session.md`](xbox-smartglass-session.md)) |
|---|---|---|
| Auth | XSTS to a SAML v2.0 token | XSTS token |
| Session key | cloud-provisioned | ECDH off the discovery certificate, hash KDF |
| Record crypto | AES-128-CBC | AES (16-byte block) + HMAC-SHA2 |
| Framing | `0xBEDABEDA`, 32/40-byte big-endian header | 8-byte connection header |
| Strings | fixed-length UTF-8 | length-prefixed SG-string |

The constant across both: **only discovery is cloud-free; the session is always cloud-authenticated.** The older,
simpler, more plainly named structure corroborates the shape derived for the current generation's connect phase: an
authenticated session, symmetric message cryptography, and a typed message set carried over channels.

## Open questions `[X]`

- The labels for the non-type header `u32`s (`0x08` / `0x10` / `0x14`, and the extended `0x20` / `0x24`): channel,
  sequence, fragment.
- The full `FUN_785f4` message-type table past enum `8`.
- The discovery multicast port and the on-wire presence / announce bytes.
- The SAML-token to session-key derivation (partly off this binary).

*Evidence:* the `sg-360-static` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).
