//! The control-plane crypto: session KDF, context-key selection, per-field IV, and the field (CFB128)
//! and streaminfo (OFB) ciphers.

use hmac::{Hmac, KeyInit, Mac};
use sha2::Sha256;

use super::{KEY_LENGTH, VERSION_SELECTOR_PS4, constants as c, entry};
use crate::crypto::modes;

/// The control AES key and the IV material, from the console's per-connect nonce (RP-Nonce) and the
/// stored per-pairing companion (RP-Key).
///
/// **The roles are not interchangeable.** `key` comes from the companion and is the AES-128 key;
/// `material` comes from the nonce and feeds [`field_iv`]. Swapped, they pass every primitive test and
/// fail against a console.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ControlKeys {
    pub key: [u8; KEY_LENGTH],
    pub material: [u8; KEY_LENGTH],
}

/// `None` if the family's tables are not bundled. Anything but the PS4 selector takes the PS5 variant.
pub fn kdf(nonce: &[u8; 16], companion: &[u8; 16], version_selector: i32) -> Option<ControlKeys> {
    let mut keys = ControlKeys { key: [0; 16], material: [0; 16] };
    // Two different nonce bytes select the two tables: table 1 by nonce[7], table 2 by nonce[0].
    let (i1, i2) = (usize::from(nonce[7] >> 3), usize::from(nonce[0] >> 3));
    if version_selector == VERSION_SELECTOR_PS4 {
        let (t1, t2) = (c::PS4_KDF_TABLE1.as_ref()?, c::PS4_KDF_TABLE2.as_ref()?);
        let (e1, e2) = (entry(t1, i1), entry(t2, i2));
        for i in 0..16 {
            // PS4 XORs the table into the companion, then adds.
            keys.key[i] = (e1[i] ^ companion[i]).wrapping_add(0x21 + i as u8) ^ nonce[i];
            keys.material[i] = nonce[i].wrapping_add(0x36 + i as u8) ^ e2[i];
        }
    } else {
        let (e1, e2) = (entry(c::KDF_TABLE1.as_ref()?, i1), entry(c::KDF_TABLE2.as_ref()?, i2));
        for i in 0..16 {
            // PS5 adds to the companion, then XORs the table.
            keys.key[i] = companion[i].wrapping_add(0x18 + i as u8) ^ e1[i] ^ nonce[i];
            keys.material[i] = nonce[i].wrapping_sub(i as u8).wrapping_sub(0x2d) ^ e2[i];
        }
    }
    Some(keys)
}

/// The field context key from the two negotiated selectors. The high-band codec cases (8, 9) win
/// regardless of the version selector. `None` in an engine built without the constants.
pub fn context_key(codec_selector: i32, version_selector: i32) -> Option<&'static [u8; 16]> {
    match (codec_selector, version_selector) {
        (8 | 9, _) => c::CTX_CODEC_IN_HIGH.as_ref(),
        (_, 1) => c::CTX_SELECTOR_ONE.as_ref(),
        (_, 0) => c::CTX_SELECTOR_ZERO.as_ref(),
        _ => c::CTX_FALLBACK_ZERO.as_ref(),
    }
}

/// `IV = HMAC-SHA256(context_key, material || big-endian u64 counter)[0:16]`. The counter is the field's
/// position in the connection's sequence. Big-endian and 64-bit: a little-endian or 32-bit write passes
/// every small-counter test and fails on a long session.
pub fn field_iv(context_key: &[u8; 16], material: &[u8; 16], counter: u64) -> [u8; 16] {
    let mut mac = <Hmac<Sha256> as KeyInit>::new_from_slice(context_key).expect("HMAC takes any key length");
    mac.update(material);
    mac.update(&counter.to_be_bytes());
    let full = mac.finalize().into_bytes();
    full[..16].try_into().expect("16 of 32 bytes")
}

/// The field crypto for one control session, or for a registration exchange (which fills the same three
/// inputs differently; see [`super::registration`]).
#[derive(Clone, Copy, Debug)]
pub struct ControlField {
    pub key: [u8; 16],
    pub material: [u8; 16],
    pub context_key: [u8; 16],
}

impl ControlField {
    /// A session's field crypto: the KDF, then the context key. `None` if the family's tables are absent.
    pub fn new(
        nonce: &[u8; 16],
        companion: &[u8; 16],
        codec_selector: i32,
        version_selector: i32,
    ) -> Option<Self> {
        let keys = kdf(nonce, companion, version_selector)?;
        Some(Self {
            key: keys.key,
            material: keys.material,
            context_key: *context_key(codec_selector, version_selector)?,
        })
    }

    fn iv(&self, counter: u64) -> [u8; 16] {
        field_iv(&self.context_key, &self.material, counter)
    }

    /// Encrypt one control header field in place (AES-128-CFB128).
    pub fn encrypt(&self, counter: u64, data: &mut [u8]) {
        modes::cfb128(&self.key, &self.iv(counter), data, true);
    }

    pub fn decrypt(&self, counter: u64, data: &mut [u8]) {
        modes::cfb128(&self.key, &self.iv(counter), data, false);
    }

    /// The streaminfo / launchSpec cipher (AES-128-OFB): the same IV derivation, a different mode, and one
    /// call for both directions.
    pub fn streaminfo_crypt(&self, counter: u64, data: &mut [u8]) {
        modes::ofb(&self.key, &self.iv(counter), data);
    }
}

/// Captured ground truth (a gitignored fixture; each test skips without it).
#[cfg(test)]
mod tests {
    #[cfg(feature = "interop-constants")]
    use super::super::VERSION_SELECTOR_PS5;
    use super::*;
    use crate::testing::captures;

    /// The bundled KDF tables are the captured ones, and the KDF reproduces the captured key and
    /// material, each in its role.
    #[cfg(feature = "interop-constants")]
    #[test]
    fn captured_kdf_outputs_reproduce() {
        let Some(fixture) = captures::json("control_crypto_vectors.json") else { return };
        assert!(c::KDF_TABLE1.as_ref().unwrap().to_vec() == captures::hex(&fixture, "kdfTable1"));
        assert!(c::KDF_TABLE2.as_ref().unwrap().to_vec() == captures::hex(&fixture, "kdfTable2"));
        let vectors = captures::array(&fixture, "kdfVectors");
        assert!(!vectors.is_empty());
        for v in &vectors {
            let (nonce, companion) = (captures::block(v, "nonce"), captures::block(v, "companion"));
            let keys = kdf(&nonce, &companion, VERSION_SELECTOR_PS5).unwrap();
            assert!(keys.key == captures::block(v, "key"), "the key comes from the companion");
            assert!(keys.material == captures::block(v, "material"), "the material comes from the nonce");
        }
    }

    /// A captured session's nonce and companion open every captured `/sess/ctrl` field: the KDF's role
    /// assignment, the context-key selection, the field IV and CFB128 together.
    #[cfg(feature = "interop-constants")]
    #[test]
    fn captured_ctrl_fields_decrypt_from_the_handshake() {
        let Some(fixture) = captures::json("control_crypto_vectors.json") else { return };
        let Some(h) = fixture.get("ctrlHandshake") else {
            captures::skip("the fixture has no ctrlHandshake section");
            return;
        };
        let (nonce, companion) = (captures::block(h, "nonce"), captures::block(h, "companion"));
        let field = ControlField::new(&nonce, &companion, 0, VERSION_SELECTOR_PS5).unwrap();
        assert!(field.context_key == captures::block(h, "contextKey"));
        let fields = captures::array(h, "fields");
        assert!(!fields.is_empty());
        for f in &fields {
            let mut data = crate::base64::decode(captures::string(f, "wireBase64").as_bytes()).unwrap();
            field.decrypt(captures::number(f, "counter"), &mut data);
            assert!(data == captures::hex(f, "plaintext"), "{}", captures::string(f, "name"));
        }
    }

    #[test]
    fn captured_field_ivs_reproduce() {
        let Some(fixture) = captures::json("control_crypto_vectors.json") else { return };
        let vectors = captures::array(&fixture, "fieldIvVectors");
        assert!(!vectors.is_empty());
        for v in &vectors {
            let iv = field_iv(
                &captures::block(v, "contextKey"),
                &captures::block(v, "material"),
                captures::number(v, "counter"),
            );
            assert!(iv == captures::block(v, "iv"));
        }
    }

    /// The field cipher reproduces captured ciphertext, and decrypts it back.
    #[test]
    fn captured_field_ciphertext_reproduces() {
        let Some(fixture) = captures::json("control_crypto_vectors.json") else { return };
        let vectors = captures::array(&fixture, "fieldVectors");
        assert!(!vectors.is_empty());
        for v in &vectors {
            let field = ControlField {
                key: captures::block(v, "key"),
                material: captures::block(v, "material"),
                context_key: captures::block(v, "contextKey"),
            };
            let counter = captures::number(v, "counter");
            let mut data = captures::hex(v, "plaintext");
            field.encrypt(counter, &mut data);
            assert!(data == captures::hex(v, "ciphertext"));
            field.decrypt(counter, &mut data);
            assert!(data == captures::hex(v, "plaintext"));
        }
    }
}
