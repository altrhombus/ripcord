# Xbox SmartGlass LAN companion protocol — the connect/session phase

The authenticated session that follows discovery ([`xbox-smartglass-lan.md`](xbox-smartglass-lan.md)). Discovery is
plaintext and cloud-free; **the session is not** — it is gated by Xbox Live authentication, and its payloads are
encrypted and signed. This document is the framing, the connect handshake and the cryptography, derived from our own
installed copy of the companion app's native core.

Scope and the independent-implementation discipline are as in
[`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md). Everything below is derived from our own static
analysis; nothing comes from any third-party implementation. Nothing here is legal advice, and Ripcord makes no
claim about how any law applies to it.

**Status.** Findings are **`[C]`** (derived by our own static analysis of our own installed copy of the companion
app's native core). **Nothing here is `[W]` or `[V]`:** no connect has been driven on the wire or by a finished
Ripcord client, so every layout is the serializer's, not yet an observed packet. Vendor internals are cited by
image-relative RVA (`FUN_<rva>`); vendor symbol names are not reproduced. `[X]` marks a value still to pin.

## The authentication gate `[C]`

Unlike discovery, the connect phase requires **Xbox Live authentication**. The core carries an XSTS WS-Trust
request to `activeauth.xboxlive.com` (Bearer token, SAML 2.0), an auth-ticket holder, and failure states
`SG_E_AUTHREQUIRED`, `Failure - User authentication failed`, `Failure - Anonymous connections disabled`,
`Auth ticket error`/`changed`. The connect request carries that token (see below). So a LAN session needs Xbox Live
sign-in even though no cloud is in the media path; an anonymous mode may exist but can be refused by the console.
This matches Remote Play, whose session is likewise authorized by a channel-bound XSTS token, not a protocol secret.

*Evidence:* the `sg-core-static` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).

## Connection message framing `[C]`

A session message is **not** the 6-byte discovery frame. It is an 8-byte header, then two payload regions, then a
signature:

```
[ header (8 bytes) ] [ unprotected payload ] [ protected payload (encrypted) ] [ signature ]
```

**Header (8 bytes, big-endian, serializer at rva 0xf1380, each field via the u16-BE writer at rva 0x7ffa0):**

| Offset | Size | Field |
|---|---|---|
| 0 | u16 | message type |
| 2 | u16 | unprotected payload length |
| 4 | u16 | protected payload length |
| 6 | u16 | version |

**The serialize pipeline (rva 0xf7220)** runs these stages in order (named by the core's own error strings):

1. Generate a **fresh random IV** for this message.
2. Write the 8-byte header.
3. Write the **unprotected payload** (plaintext).
4. Write the **protected payload**, then pad it to a 16-byte boundary (`len + 0xf & ~0xf`, so the block cipher is
   16-byte-block AES).
5. **Encrypt** the protected payload. This requires a key + MAC pair ("key hash pair"); without the session keys the
   serialize fails.
6. **Compute and append a signature** over the whole message.

So the protected region is confidentiality-protected (AES) and the whole message is integrity-protected (the
trailing signature). The per-message IV means each message is independently encrypted.

*Evidence:* the `sg-core-static` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).

## The connect handshake `[C]`

### Connect request

The first session message. Its own serializers name every field (unprotected at rva 0xf32a0, protected at
rva 0xf36f0):

**Unprotected payload (plaintext, so the console can key the session before decrypting):**

| Field | Notes |
|---|---|
| client device id | a uuid (writer at rva 0x81cc0) |
| client public key | the client's ephemeral ECDH public key (writer at rva 0xf1ea0) |
| initialization vector | 16 bytes, written raw |

**Protected payload (encrypted):**

| Field | Notes |
|---|---|
| user hash | length-prefixed string (the signed-in user's hash) |
| authorization | length-prefixed string: the **XSTS token** |
| sequence number | u32 big-endian, only when header version > 1 |
| sequence begin | u32 big-endian, only when header version > 1 |
| sequence end | u32 big-endian, only when header version > 1 |

Then the appended signature.

**Why the protected payload can be encrypted in the very first message:** the session key is derived by ECDH between
the client's ephemeral private key and the **console's public key, taken from the certificate in the discovery
response**. The console re-derives the same secret from its certificate's private key and the client public key
carried in the (plaintext) unprotected payload. This is why discovery hands back the certificate: it is the
console's half of the key agreement.

### Connect response `[C]`

The console's reply, same framing (serializers at rva 0xf5180 unprotected, rva 0xf5310 protected):

**Unprotected payload:** the initialization vector (as in the request).

**Protected payload (encrypted):**

| Field | Notes |
|---|---|
| connect result | the status of the connect attempt |
| pairing state | the console's pairing/authorization state for this client |
| participant id | the session id the console assigns the client; later messages carry it (a connect with none fails) |

The response path builds its own crypto object and reads the IV, i.e. the console derives the shared key the same
way (ECDH against the client public key from the request) to decrypt and verify. A `pairing state` field means the
protocol has a notion of pairing/authorization beyond the per-session token; its values are `[X]`.

*Evidence:* the `sg-core-static` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).

## Cryptography `[C]` (specifics `[X]`)

The crypto is one class (impl of an `ICrypto` interface; vtable at rva 0x413938) over an in-house crypto library,
not Windows CNG by name: the core carries no `BCrypt*`/`NCrypt*` or `ChainingMode*` strings, only the library's own
`xCrypt*` vocabulary (e.g. `xCryptLibParamCurveName`, `xCryptLibParamKDFHashFunction`, `xCryptLibParamKDFSecretPrepend`
/ `...Append`, `xCryptHashNameSHA256/384/512` and the `HMAC` variants) and a bundled `MinCert` certificate verifier
(its diagnostics name `MINASN1` ASN.1 structures and `cbCoordinate` EC fields, i.e. a MinCrypt/SymCrypt-style portable
library). The algorithm choices are the library's parameters, not named CNG handles. Derived:

- **Key agreement: ECDH over NIST P-256.** The curve is set through the curve-name parameter; the value passed is the
  literal `"NIST P256 Curve"` `[C]` (the library also carries `"NIST P384 Curve"` and `"NIST P521 Curve"`, unused here).
  This matches the EC P-256 discovery certificate the agreement runs against.
- **Signatures: ECDSA**, with certificate/signature verification through the bundled `MinCert` verifier. The
  discovery-response signature check uses the same machinery.
- **Key derivation:** a hash-based KDF over the ECDH shared secret (the derive routine at rva 0x20fa50). A caller-supplied
  selector chooses the hash: `0` to SHA-256 (32-byte output), `1` to SHA-384 (48), `2` to SHA-512 (64) `[C]`. When an
  HMAC key is supplied the KDF uses the **HMAC-SHA** variant of that hash as its hash function (an HMAC-based KDF),
  otherwise the plain hash. It also takes optional secret-prepend and secret-append byte strings. Which selector and
  which prepend/append/HMAC-key bytes the connect handshake passes are set at the call site and are `[X]`.
- **Record protection:** AES on a 16-byte block (the encrypt-a-chunk routine at rva 0x221d70 rounds the plaintext length
  up to a 16-byte boundary before enciphering). The symmetric-key import (rva 0x1863a0) takes a key-size selector: `0`
  to 16 bytes (AES-128), `1` to 24 (AES-192), `2` to 32 (AES-256) `[C]`; which the handshake uses is a call-site choice
  and `[X]`. Encrypt runs the data through a cipher sub-object and a separate MAC sub-object. The exact AES **mode (CBC
  vs CFB)** sits behind the cipher sub-object's own vtable (further indirect hops into the library, no mode string to
  read) and is `[X]`. (The 360-generation companion uses AES-CBC, a lineage hint only, not evidence for this console.)
- **Record integrity: a symmetric MAC**, not a signature. The verify path's failure is "chunk signature doesn't match
  the data" (a MAC comparison), the MAC runs as the encrypt routine's second sub-object, and the KDF emits an HMAC key
  alongside the AES key (the "key hash pair") — so the trailing "signature" is an **HMAC** `[C]`, keyed by the derived
  MAC key. The exact HMAC hash and the byte range it covers are `[X]`.
- A **random secret** is also generated during setup; its role (vs the ECDH secret) is `[X]`.
- Some **RSA-OAEP** (label/salt parameters) is present; its role is `[X]`.

*Evidence:* the `sg-core-static` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).

## Channels and session messages `[C]`

After connect, a channel manager opens typed service channels (start/stop channel messages, acknowledge, disconnect,
a reconnect policy) and the connection carries a state machine
(disconnected/connecting/connected/disconnecting/reconnecting). The session message surface seen in the core:
gamepad input, device sensors (accelerometer/gyrometer/compass), console status and active-title / active-surface
state, a GameDVR record message, and a separate auxiliary stream with its own crypto processor (a media side-channel
distinct from this control session).

**Two-layer typing.** Every standard session message constructor sets two fields, read back by two separate getters:

- A shared constant **`0xD00D`** (one getter returns it directly). It is the same for every standard message, so it is
  the connection-level category (what marks a frame as "a standard typed message", as opposed to the connect messages
  above). `[C]`
- A 16-bit **message-type word** at a fixed offset, read through a getter that masks it: `& 0x0fff` is a **12-bit type
  code**, and the top bits are flags (`>> 0x0c & 1` and `>> 0x0d & 1`, two one-bit flags). `[C]` The flags' meaning is
  `[X]`.

The 12-bit type codes recovered from the message constructors:

| Message | Type code (12-bit) |
|---|---|
| ConsoleStatus | `0x01e` |
| StartChannelRequest | `0x026` |
| StartChannelResponse | `0x027` |
| StopChannel | `0x028` |
| Disconnect | `0x02a` |
| Gamepad | `0xf0a` |

`AcknowledgeMessage` carries the same `0xD00D` constant but is laid out differently from the others, and its type code
is `[X]`. The per-message body layouts (the fields after the type word) and the full message set beyond this list are
`[X]`. Which getter feeds the connection header's `type` field (the `0xD00D` category vs the 12-bit code) is not yet
pinned to a vtable slot and is `[X]`.

*Evidence:* the `sg-core-static` row (2026-12-29) in [`../protocol-research-log.md`](../protocol-research-log.md).

## What this means for Lanyard

- **The LAN session is authenticated, not open.** A Lanyard SmartGlass session would need the full Xbox Live
  sign-in / XSTS flow — the same dependency Remote Play has. Only discovery is cloud-free.
- **The crypto is standard and derivable:** ECDH over the console's discovery certificate, a hash KDF, AES for
  payloads and an HMAC for integrity — all standard primitives, all derivable from our own binary with no third-party
  description. The handshake needs no vendor secret, only the Xbox Live token the user already holds.
- **The remaining work is layout, not architecture:** the per-message body layouts (the type codes are derived), the
  two message-type flag bits, and the last crypto specifics (the AES mode, and the KDF selector / secret bytes chosen at
  the handshake's call site). These are the
  next derivations.
