//! The v2 control plane's derivations (`docs/protocol/ps5-v2-control-plane.md`, cited here as §n): the
//! PIN registration `RP-Hmac`, the session token and its roll, the control key schedule (`sk_p`) and the
//! AES-GCM envelope with its IV rule. Ported from this repository's .NET implementation
//! (`Ripcord.Protocol.Halyard.Common/Crypto/V2`), which stays the second implementation:
//! `protocol-lab vectors` writes `v2-control.kat` from both, and CI requires the two files to be identical.
//!
//! `v2` names the control-plane scheme, not a console generation or an application version. A PS4 is v1
//! only; a PS5 speaks either (§1).
//!
//! **Nothing here has streamed on hardware.** The derivations are byte-exact against our own captures of
//! the vendor client (the spec's [V] items, and the capture-backed tests below); the engine's own v2
//! session has never met a console.

use aes::Aes128;
use aes_gcm::aead::consts::U16;
use aes_gcm::{AeadInOut, AesGcm, KeyInit};
use hmac::{Hmac, Mac};
use sha2::Sha256;

use super::constants as c;
use super::control;
use crate::crypto::ecdh::{Curve, Ecdh};
use crate::stream::key_schedule::{self, DirectionKeys};

/// The info-string purpose byte of the client-to-console control key (§4) [V].
pub const PURPOSE_CLIENT_TO_CONSOLE: u8 = 0x09;
/// The console-to-client control key's purpose byte (§4) [V].
pub const PURPOSE_CONSOLE_TO_CLIENT: u8 = 0x08;
/// The session token, `K16`, `K16_reg` and `RP-VerifyKey` are all this long.
pub const TOKEN_LENGTH: usize = 16;
/// The full GCM tag, appended to every envelope.
pub const GCM_TAG_LENGTH: usize = 16;
/// The uncompressed P-521 point both `RP-Hmac` and the control ECDH read. A console's `RP-Pubkey` can
/// decode to more (135 bytes on the wire [W]); only the first 133 count.
pub const CONTROL_POINT_LENGTH: usize = 133;
/// The control ECDH is always P-521 (§4).
pub const CONTROL_CURVE: Curve = Curve::P521;
/// The `RP-Application-Reason` a console gives a v2 `/sess/init` whose token it does not share; a client
/// retries as v1 (§3, [C]).
pub const TOKEN_DESYNC_REASON: &str = "80108d6c";

type HmacSha256 = Hmac<Sha256>;
/// AES-128-GCM with the 16-byte IV the envelope uses (GCM's GHASH-derived J0, not the 12-byte path).
type Gcm = AesGcm<Aes128, U16>;

fn hmac(key: &[u8], parts: &[&[u8]]) -> [u8; 32] {
    let mut mac = <HmacSha256 as KeyInit>::new_from_slice(key).expect("HMAC takes any key length");
    for p in parts {
        mac.update(p);
    }
    mac.finalize().into_bytes().into()
}

/// `K16_reg`, the bundled PS5 registration-authentication key (`registAuthKey`; NOTICE, "Interoperability
/// constants"). `None` in an engine built without the constants. The other family's value is [X] and is
/// not bundled (§1).
pub fn registration_auth_key() -> Option<&'static [u8; 16]> {
    c::REGIST_AUTH_KEY.as_ref()
}

/// `N16`, the key of the envelope's IV HMAC: the bundled `contextKeys.selectorOne` (§4) [V], not the
/// session's `RP-Nonce`.
pub fn iv_key() -> Option<&'static [u8; 16]> {
    c::CTX_SELECTOR_ONE.as_ref()
}

// ---- §1: PIN registration ----

/// The v2 PIN registration's `RP-Hmac`: `HMAC-SHA256(K16_reg, PIN as u32 little-endian)` (§1) [V].
pub fn registration_hmac(k16_reg: &[u8; 16], pin: u32) -> [u8; 32] {
    hmac(k16_reg, &[&pin.to_le_bytes()])
}

/// The registration PIN as the HMAC reads it: plain decimal digits that fit a u32 (no sign, no
/// whitespace). `None` otherwise, and a caller registers as v1 rather than fail, as .NET does.
pub fn parse_pin(pin: &str) -> Option<u32> {
    if pin.is_empty() || !pin.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    pin.parse().ok()
}

// ---- §2, §3: the token and the init choice ----

/// This session's `K16`: the pairing's rolled token when it holds one, else the bootstrap `K16_reg`
/// (the first session after pairing, §2) [W]. `None` when neither is available.
pub fn resolve_k16(rolled_token: Option<&[u8; 16]>, bootstrap: Option<&[u8; 16]>) -> Option<[u8; 16]> {
    rolled_token.or(bootstrap).copied()
}

/// Which `/sess/init` a session opens with (§3).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum InitFlavor {
    V1,
    V2,
}

/// v2 when a rolled token is held or the console advertised `RP-SupportGcm` at registration, v1
/// otherwise, and always v1 once a v2 attempt was refused for its token (§3). A PS4 pairing never holds
/// a token and never saw the advertisement, so it gets v1.
pub fn select_init(token_held: bool, console_supports_gcm: bool, v2_refused: bool) -> InitFlavor {
    if !v2_refused && (token_held || console_supports_gcm) { InitFlavor::V2 } else { InitFlavor::V1 }
}

// ---- §4: the control key schedule and the envelope ----

/// `RP-Hmac` over a control public key: `HMAC-SHA256(K16, publicKey[0:133])` (§4) [V]. It authenticates our
/// `RP-Pubkey` on `/sess/init`, and the console's on the reply. `None` for a key shorter than a point.
pub fn rp_hmac(k16: &[u8; 16], public_key: &[u8]) -> Option<[u8; 32]> {
    Some(hmac(k16, &[public_key.get(..CONTROL_POINT_LENGTH)?]))
}

/// `sk_p = HMAC-SHA256(Z, 01 || p || 00 || K16 || 01 || 00)` (§4) [V]: the stream key schedule's form with
/// `K16` in the handshake key's place. `aes_key` is `sk_p[0:16]` and `base_iv` is `sk_p[16:32]`.
pub fn control_key(z: &[u8], k16: &[u8; 16], purpose: u8) -> DirectionKeys {
    key_schedule::derive_direction(z, k16, purpose)
}

/// The envelope's IV: `HMAC-SHA256(N16, sk_p[16:32] || be64(counter))[0:16]` (§4) [V]. The same
/// construction as a v1 field IV, with `N16` as the context key and `sk_p[16:32]` as the material.
pub fn envelope_iv(n16: &[u8; 16], base_iv: &[u8; 16], counter: u64) -> [u8; 16] {
    control::field_iv(n16, base_iv, counter)
}

/// AES-128-GCM with a 16-byte IV: `ciphertext || tag16`.
pub fn gcm_seal(key: &[u8; 16], iv: &[u8; 16], aad: &[u8], plaintext: &[u8]) -> Vec<u8> {
    let mut out = plaintext.to_vec();
    let tag = Gcm::new(&(*key).into())
        .encrypt_inout_detached(&(*iv).into(), aad, (&mut out[..]).into())
        .expect("a control message is within GCM's limits");
    out.extend_from_slice(&tag);
    out
}

/// The inverse of [`gcm_seal`]: `None` if the tag does not verify or the input is shorter than one.
pub fn gcm_open(key: &[u8; 16], iv: &[u8; 16], aad: &[u8], sealed: &[u8]) -> Option<Vec<u8>> {
    let split = sealed.len().checked_sub(GCM_TAG_LENGTH)?;
    let (ciphertext, tag) = sealed.split_at(split);
    let tag: [u8; GCM_TAG_LENGTH] = tag.try_into().ok()?;
    let mut out = ciphertext.to_vec();
    Gcm::new(&(*key).into())
        .decrypt_inout_detached(&(*iv).into(), aad, (&mut out[..]).into(), &tag.into())
        .ok()?;
    Some(out)
}

/// Which end of the control plane an [`Envelope`] serves. A client seals under `0x09` and opens `0x08`; a
/// console (the scripted one, and the vector checker) the reverse.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Role {
    Client,
    Console,
}

/// The two control keys of one session and the envelope over them (§4).
///
/// **The counter is the caller's.** It restarts at 0 on every HTTP connection [W]: `init2` and the `ctrl`
/// request are each sealed at 0, under the same key and IV, because the console requires it. RPCS then
/// continues from 1 on the connection that carried `ctrl` (§9).
#[derive(Clone)]
pub struct Envelope {
    send: DirectionKeys,
    receive: DirectionKeys,
    n16: [u8; 16],
}

impl Envelope {
    /// From the ECDH shared secret `Z` and the session's `K16`. `None` in an engine built without the
    /// constants (`N16` is bundled).
    pub fn from_secret(z: &[u8], k16: &[u8; 16], role: Role) -> Option<Self> {
        let n16 = *iv_key()?;
        let c2s = control_key(z, k16, PURPOSE_CLIENT_TO_CONSOLE);
        let s2c = control_key(z, k16, PURPOSE_CONSOLE_TO_CLIENT);
        let (send, receive) = match role {
            Role::Client => (c2s, s2c),
            Role::Console => (s2c, c2s),
        };
        Some(Self { send, receive, n16 })
    }

    /// The control ECDH, then [`Envelope::from_secret`]: our P-521 private scalar against the peer's
    /// public point (its first 133 bytes). `None` if the point is unusable or the constants are absent.
    pub fn establish(
        ecdh: &dyn Ecdh,
        private_key: &[u8],
        peer_public_key: &[u8],
        k16: &[u8; 16],
        role: Role,
    ) -> Option<Self> {
        let point = peer_public_key.get(..CONTROL_POINT_LENGTH)?;
        let z = ecdh.shared_secret(CONTROL_CURVE, private_key, point)?;
        Self::from_secret(&z, k16, role)
    }

    /// This end's sending key, `sk_9` for a client.
    pub fn send_keys(&self) -> &DirectionKeys {
        &self.send
    }

    /// This end's receiving key, `sk_8` for a client.
    pub fn receive_keys(&self) -> &DirectionKeys {
        &self.receive
    }

    /// Seals an outgoing message at `counter` over `aad`: `ciphertext || tag16`.
    pub fn seal(&self, plaintext: &[u8], aad: &[u8], counter: u64) -> Vec<u8> {
        let iv = envelope_iv(&self.n16, &self.send.base_iv, counter);
        gcm_seal(&self.send.aes_key, &iv, aad, plaintext)
    }

    /// Opens an incoming message at `counter` over `aad`; `None` if it does not authenticate.
    pub fn open(&self, sealed: &[u8], aad: &[u8], counter: u64) -> Option<Vec<u8>> {
        let iv = envelope_iv(&self.n16, &self.receive.base_iv, counter);
        gcm_open(&self.receive.aes_key, &iv, aad, sealed)
    }
}

impl std::fmt::Debug for Envelope {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Envelope { .. }")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::crypto::ecdh::RustCryptoEcdh;

    fn rng(seed: u8) -> impl FnMut(&mut [u8]) {
        let mut n = seed;
        move |b: &mut [u8]| {
            for x in b {
                n = n.wrapping_mul(29).wrapping_add(7);
                *x = n;
            }
        }
    }

    #[test]
    fn pins_parse_as_the_hmac_reads_them() {
        assert_eq!(parse_pin("12345678"), Some(12_345_678));
        assert_eq!(parse_pin("00000001"), Some(1));
        assert_eq!(parse_pin("4294967295"), Some(u32::MAX));
        for bad in ["", "-1", "+1", " 1", "1 ", "12a", "4294967296"] {
            assert_eq!(parse_pin(bad), None, "{bad:?}");
        }
        // Little-endian, as the HMAC reads it: a big-endian write gives a different code.
        let key = [7u8; 16];
        assert_eq!(registration_hmac(&key, 1), hmac(&key, &[&[1, 0, 0, 0]]));
    }

    #[test]
    fn the_token_rolls_and_the_choice_follows_it() {
        let (rolled, bootstrap) = ([1u8; 16], [2u8; 16]);
        assert_eq!(resolve_k16(Some(&rolled), Some(&bootstrap)), Some(rolled));
        assert_eq!(resolve_k16(None, Some(&bootstrap)), Some(bootstrap));
        assert_eq!(resolve_k16(None, None), None);
        assert_eq!(select_init(true, false, false), InitFlavor::V2);
        assert_eq!(select_init(false, true, false), InitFlavor::V2);
        assert_eq!(select_init(false, false, false), InitFlavor::V1);
        assert_eq!(select_init(true, true, true), InitFlavor::V1, "a refused token falls back");
    }

    #[test]
    fn rp_hmac_reads_only_the_point() {
        let k16 = [3u8; 16];
        let mut key = vec![0x04u8; 135];
        let full = rp_hmac(&k16, &key).unwrap();
        key[134] ^= 0xff;
        assert_eq!(rp_hmac(&k16, &key), Some(full), "bytes past the point are not read");
        assert_eq!(rp_hmac(&k16, &key[..132]), None);
    }

    #[cfg(feature = "interop-constants")]
    #[test]
    fn both_ends_agree_and_each_direction_has_its_own_key() {
        let (a_priv, a_pub) = RustCryptoEcdh.generate(CONTROL_CURVE, &mut rng(1)).unwrap();
        let (b_priv, b_pub) = RustCryptoEcdh.generate(CONTROL_CURVE, &mut rng(2)).unwrap();
        let k16 = [9u8; 16];
        let client = Envelope::establish(&RustCryptoEcdh, &a_priv, &b_pub, &k16, Role::Client).unwrap();
        let console = Envelope::establish(&RustCryptoEcdh, &b_priv, &a_pub, &k16, Role::Console).unwrap();

        let sealed = client.seal(b"RP-VerifyKey: x\r\n", b"Host: h\r\n", 0);
        assert_eq!(console.open(&sealed, b"Host: h\r\n", 0).as_deref(), Some(&b"RP-VerifyKey: x\r\n"[..]));
        assert_eq!(console.open(&sealed, b"Host: x\r\n", 0), None, "the AAD is authenticated");
        assert_eq!(console.open(&sealed, b"Host: h\r\n", 1), None, "the counter keys the IV");
        assert_eq!(client.open(&sealed, b"Host: h\r\n", 0), None, "a client cannot open its own direction");
        let back = console.seal(b"RP-Prohibit: 0\r\n", b"", 0);
        assert_eq!(client.open(&back, b"", 0).as_deref(), Some(&b"RP-Prohibit: 0\r\n"[..]));
        assert_ne!(client.send_keys(), client.receive_keys());
        assert_eq!(client.open(&back[..15], b"", 0), None, "shorter than a tag");

        let other = Envelope::establish(&RustCryptoEcdh, &a_priv, &b_pub, &[8; 16], Role::Client).unwrap();
        assert_ne!(other.seal(b"x", b"", 0), client.seal(b"x", b"", 0), "K16 keys the schedule");
    }

    /// The captured ground truth (`v2_control_key_vectors.json`, private): the schedule reproduces the
    /// console's control keys, and the bundled `N16` opens the console's own `/sess/ctrl` envelopes. Skips
    /// when the captures are absent.
    #[cfg(feature = "interop-constants")]
    #[test]
    fn captured_control_keys_and_envelopes_reproduce() {
        let Some(fixture) = crate::testing::captures::json("v2_control_key_vectors.json") else { return };
        let hex = crate::testing::captures::hex;
        let mut checked = 0;
        for v in &crate::testing::captures::array(&fixture, "control") {
            let (z, k16) = (hex(v, "z"), hex(v, "k16"));
            let k16: [u8; 16] = k16.try_into().unwrap();
            for (purpose, field) in [
                (PURPOSE_CLIENT_TO_CONSOLE, "skClientToConsole"),
                (PURPOSE_CONSOLE_TO_CLIENT, "skConsoleToClient"),
            ] {
                let keys = control_key(&z, &k16, purpose);
                assert_eq!([keys.aes_key, keys.base_iv].concat(), hex(v, field), "{field}");
                checked += 1;
            }
        }
        let n16 = iv_key().unwrap();
        for e in &crate::testing::captures::array(&fixture, "ctrlEnvelopes") {
            let sk = hex(e, "sk");
            let (key, base_iv): ([u8; 16], [u8; 16]) =
                (sk[..16].try_into().unwrap(), sk[16..].try_into().unwrap());
            let counter = crate::testing::captures::number(e, "counter");
            let iv = envelope_iv(n16, &base_iv, counter);
            let sealed = [hex(e, "ct"), hex(e, "tag")].concat();
            assert!(gcm_open(&key, &iv, &hex(e, "aad"), &sealed).is_some(), "a captured ctrl envelope opens");
            checked += 1;
        }
        eprintln!("v2 control: {checked} captured values reproduced");
        assert!(checked > 0);
    }

    /// The v2 stream plane's key agreement is v1's (§7): the captured sessions' per-direction stream keys
    /// and the console's public-key signatures reproduce with the engine's v1 schedule. Skips without
    /// captures.
    #[test]
    fn captured_v2_stream_keys_and_signatures_reproduce() {
        use crate::stream::key_schedule::{DIRECTION_CLIENT_TO_SERVER, DIRECTION_SERVER_TO_CLIENT};
        use crate::testing::captures;
        let Some(fixture) = captures::json("v2_control_key_vectors.json") else { return };
        let mut checked = 0;
        for v in &captures::array(&fixture, "stream") {
            let (z, x): (Vec<u8>, [u8; 16]) =
                (captures::hex(v, "z"), captures::hex(v, "x").try_into().unwrap());
            for (direction, field) in [
                (DIRECTION_CLIENT_TO_SERVER, "skClientToConsole"),
                (DIRECTION_SERVER_TO_CLIENT, "skConsoleToClient"),
            ] {
                let keys = key_schedule::derive_direction(&z, &x, direction);
                assert_eq!([keys.aes_key, keys.base_iv].concat(), captures::hex(v, field), "{field}");
                checked += 1;
            }
        }
        for v in &captures::array(&fixture, "ecdhSignatures") {
            let x: [u8; 16] = captures::hex(v, "x").try_into().unwrap();
            let signature = crate::crypto::ecdh::public_key_signature(&x, &captures::hex(v, "publicKey"));
            assert_eq!(signature.to_vec(), captures::hex(v, "signature"));
            checked += 1;
        }
        eprintln!("v2 stream keys: {checked} captured values reproduced");
        assert!(checked > 0);
    }
}
