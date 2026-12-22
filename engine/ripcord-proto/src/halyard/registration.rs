//! v1 registration (PIN pairing), and the account (no-PIN) route beside it.
//!
//! One 16-byte transport key protects the request field and the reply carrying the pairing record:
//!
//! ```text
//! K = registration_table[context[selector_offset] & 0x1f]
//! K[12..16] ^= big-endian u32(passcode)
//! ```
//!
//! The per-pairing material travels inside the request context, wrapped through a second table and
//! scattered to two offsets. The two families differ only in their tables and one bias.

use super::{constants as c, control::ControlField, entry};

pub const CONTEXT_LENGTH: usize = 0x1e0;
pub const FIELD_COUNTER: u64 = 0;
/// The console reads wrapped bytes 0..8 from one offset and 8..16 from another; the split is the
/// vendor's.
pub const WRAPPED_LOW: usize = 0x191;
pub const WRAPPED_HIGH: usize = 0x0c7;

const PS5_WRAP_BIAS: u8 = 0x2d; // subtracted
const PS4_WRAP_BIAS: u8 = 0x29; // added
const ACCOUNT_WRAP_BIAS: u8 = 0x2b;
/// context[0] >> 3 selects the wrap entry.
const MATERIAL_SELECTOR_OFFSET: usize = 0;

fn key_table(is_ps5: bool) -> Option<&'static [u8; 512]> {
    if is_ps5 { c::REGISTRATION_TABLE.as_ref() } else { c::PS4_REGISTRATION_TABLE.as_ref() }
}

fn wrap_entry(is_ps5: bool, context: &[u8]) -> Option<&'static [u8; 16]> {
    let table =
        if is_ps5 { c::MATERIAL_WRAP_TABLE.as_ref()? } else { c::PS4_MATERIAL_WRAP_TABLE.as_ref()? };
    Some(entry(table, usize::from(*context.get(MATERIAL_SELECTOR_OFFSET)? >> 3)))
}

/// Where in the context the transport key's table selector sits: the context must be longer than this.
/// `None` in an engine built without the constants.
pub fn selector_offset() -> Option<usize> {
    c::SELECTOR_OFFSET
}

/// The transport key from the transmitted context and the 8-digit PIN. `None` if the family's tables are
/// absent or the context is too short to hold the selector.
pub fn derive_key(is_ps5: bool, context: &[u8], passcode: u32) -> Option<[u8; 16]> {
    let index = usize::from(*context.get(c::SELECTOR_OFFSET?)? & 0x1f);
    let mut key = *entry(key_table(is_ps5)?, index);
    // Big-endian into the last four bytes: the other order is a key wrong in four bytes and
    // indistinguishable from a mistyped PIN.
    for (k, p) in key[12..].iter_mut().zip(passcode.to_be_bytes()) {
        *k ^= p;
    }
    Some(key)
}

/// `wrapped[i] = ((material[i] ^ table[i]) + bias + i)`, bias -0x2d on PS5 and +0x29 on PS4.
pub fn wrap_material(is_ps5: bool, material: &[u8; 16], context: &[u8]) -> Option<[u8; 16]> {
    let t = wrap_entry(is_ps5, context)?;
    Some(std::array::from_fn(|i| {
        let x = material[i] ^ t[i];
        let biased = if is_ps5 { x.wrapping_sub(PS5_WRAP_BIAS) } else { x.wrapping_add(PS4_WRAP_BIAS) };
        biased.wrapping_add(i as u8)
    }))
}

pub fn unwrap_material(is_ps5: bool, wrapped: &[u8; 16], context: &[u8]) -> Option<[u8; 16]> {
    let t = wrap_entry(is_ps5, context)?;
    Some(std::array::from_fn(|i| {
        let x = wrapped[i].wrapping_sub(i as u8);
        let unbiased = if is_ps5 { x.wrapping_add(PS5_WRAP_BIAS) } else { x.wrapping_sub(PS4_WRAP_BIAS) };
        unbiased ^ t[i]
    }))
}

/// Writes the wrapped bytes into the context at the two offsets. `false` if the context is too short.
pub fn scatter(wrapped: &[u8; 16], context: &mut [u8]) -> bool {
    if context.len() < WRAPPED_LOW + 8 {
        return false;
    }
    context[WRAPPED_LOW..WRAPPED_LOW + 8].copy_from_slice(&wrapped[..8]);
    context[WRAPPED_HIGH..WRAPPED_HIGH + 8].copy_from_slice(&wrapped[8..]);
    true
}

pub fn gather(context: &[u8]) -> Option<[u8; 16]> {
    if context.len() < WRAPPED_LOW + 8 {
        return None;
    }
    let mut out = [0u8; 16];
    out[..8].copy_from_slice(&context[WRAPPED_LOW..WRAPPED_LOW + 8]);
    out[8..].copy_from_slice(&context[WRAPPED_HIGH..WRAPPED_HIGH + 8]);
    Some(out)
}

/// Registration's field-cipher context key is not a fifth key: it is the control plane's selector-one
/// key for a PS5 and selector-zero for a PS4.
fn family_context_key(is_ps5: bool) -> Option<[u8; 16]> {
    if is_ps5 { c::CTX_SELECTOR_ONE } else { c::CTX_SELECTOR_ZERO }
}

/// The field crypto for a PIN registration exchange: the PIN-derived key, the caller's material (the
/// same bytes it wrapped into the context), and the family's context key.
pub fn field(is_ps5: bool, context: &[u8], passcode: u32, material: &[u8; 16]) -> Option<ControlField> {
    Some(ControlField {
        key: derive_key(is_ps5, context, passcode)?,
        material: *material,
        context_key: family_context_key(is_ps5)?,
    })
}

// ---- The account ("web"/no-PIN) route ----
//
// Both families' account wraps scramble the material arithmetic-first, then XOR the table: the opposite
// order from the PIN route's `wrap_material` (`(material ^ table) + bias + i`). The two do not interchange.
//
// PS4: `wrapped[i] = ((material[i] - i) - 0x29) ^ table[i]`; the console's inverse recomputes the field-IV
// material as `((wire[i] ^ table[i]) + 0x29 + i)`. [V] on the wire against the vendor's own account
// registration: its field IV is `HMAC(ctxKey, ((wire ^ table) + 0x29 + i) || be64(0))`, a full 16-byte
// match. `(in ^ table) + 0x29 + i` (the console context builder `FUN_1801c2b80`) is the console's unwrap,
// not the client's wrap: sending it draws 403/80108b09.
//
// PS5: `wrapped[i] = ((material[i] - i) + 0x2b) ^ table[i]`, [V] against a console.

pub fn wrap_account_material(is_ps5: bool, material: &[u8; 16], context: &[u8]) -> Option<[u8; 16]> {
    let t = wrap_entry(is_ps5, context)?;
    let bias = if is_ps5 { ACCOUNT_WRAP_BIAS } else { PS4_WRAP_BIAS };
    // PS5 adds the bias, PS4 subtracts it; both XOR the table last.
    Some(std::array::from_fn(|i| {
        let arith = if is_ps5 {
            material[i].wrapping_sub(i as u8).wrapping_add(bias)
        } else {
            material[i].wrapping_sub(i as u8).wrapping_sub(bias)
        };
        arith ^ t[i]
    }))
}

pub fn unwrap_account_material(is_ps5: bool, wrapped: &[u8; 16], context: &[u8]) -> Option<[u8; 16]> {
    let t = wrap_entry(is_ps5, context)?;
    let bias = if is_ps5 { ACCOUNT_WRAP_BIAS } else { PS4_WRAP_BIAS };
    Some(std::array::from_fn(|i| {
        let unxored = wrapped[i] ^ t[i];
        // Invert the family's arithmetic: PS5 subtracts the bias, PS4 adds it back; both re-add i.
        if is_ps5 {
            unxored.wrapping_sub(bias).wrapping_add(i as u8)
        } else {
            unxored.wrapping_add(bias).wrapping_add(i as u8)
        }
    }))
}

/// The account route's transport key: the raw table entry (a zero PIN folds nothing) XOR the seed.
pub fn derive_account_key(is_ps5: bool, context: &[u8], seed: &[u8; 16]) -> Option<[u8; 16]> {
    let raw = derive_key(is_ps5, context, 0)?;
    Some(std::array::from_fn(|i| raw[i] ^ seed[i]))
}

pub fn account_field(
    is_ps5: bool,
    context: &[u8],
    seed: &[u8; 16],
    material: &[u8; 16],
) -> Option<ControlField> {
    Some(ControlField {
        key: derive_account_key(is_ps5, context, seed)?,
        material: *material,
        context_key: family_context_key(is_ps5)?,
    })
}

/// The context key the console seals the account seed under: the family's registration context key.
pub(crate) fn seed_context_key(is_ps5: bool) -> Option<[u8; 16]> {
    family_context_key(is_ps5)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(feature = "interop-constants")]
    #[test]
    fn wraps_invert_and_scatter_round_trips() {
        let context: Vec<u8> = (0..CONTEXT_LENGTH).map(|i| (i * 7) as u8).collect();
        let material: [u8; 16] = std::array::from_fn(|i| (i * 13) as u8);
        for is_ps5 in [true, false] {
            if !is_ps5 && !super::super::has_ps4_registration() {
                continue;
            }
            let w = wrap_material(is_ps5, &material, &context).unwrap();
            assert_eq!(unwrap_material(is_ps5, &w, &context), Some(material));
            let a = wrap_account_material(is_ps5, &material, &context).unwrap();
            // Neither family's account wrap equals the PIN-route wrap.
            assert_ne!(a, w, "the account wrap is a different transform from the PIN route");
            assert_eq!(unwrap_account_material(is_ps5, &a, &context), Some(material));
            let mut scattered = context.clone();
            assert!(scatter(&w, &mut scattered));
            assert_eq!(gather(&scattered), Some(w));
        }
    }

    #[test]
    fn short_contexts_are_refused() {
        assert_eq!(derive_key(true, &[0; 10], 1234), None);
        assert_eq!(wrap_material(true, &[0; 16], &[]), None);
        assert!(!scatter(&[0; 16], &mut [0; 100]));
        assert_eq!(gather(&[0; 100]), None);
    }

    /// Captured ground truth (gitignored fixtures; each test skips without them). A mismatch is reported by
    /// field name only, never by value.
    #[cfg(feature = "interop-constants")]
    mod captured {
        use aes::Aes128;
        use aes::cipher::BlockCipherEncrypt;
        use hmac::{Hmac, KeyInit, Mac};
        use serde_json::Value;
        use sha2::{Digest, Sha256};

        use super::super::*;
        use crate::halyard::account_seed;
        use crate::halyard::control::field_iv;
        use crate::sess::regist::parse_pairing_record;
        use crate::testing::captures;

        fn key16(v: &Value, key: &str) -> [u8; 16] {
            captures::hex(v, key).try_into().unwrap_or_else(|_| panic!("{key} is not 16 bytes"))
        }

        fn base64_16(v: &Value, key: &str) -> [u8; 16] {
            let raw = crate::base64::decode(captures::string(v, key).as_bytes());
            raw.and_then(|b| b.try_into().ok()).unwrap_or_else(|| panic!("{key} is not 16 base64 bytes"))
        }

        /// Whether `key` opens a captured reply to a pairing record. Every CFB block after the first
        /// decrypts from the key alone and the record's key lines sit in those blocks, so the IV inputs
        /// stay zero.
        fn opens_record(key: [u8; 16], reply: &[u8]) -> bool {
            let mut plain = reply.to_vec();
            ControlField { key, material: [0; 16], context_key: [0; 16] }.decrypt(FIELD_COUNTER, &mut plain);
            parse_pairing_record(&plain).is_some()
        }

        /// The bundled tables are the captured ones, the transport key reproduces from the wire context
        /// and the PIN, and the PIN-route unwrap recovers the material the captured client used.
        #[test]
        fn captured_pin_keys_and_material_reproduce() {
            let Some(fixture) = captures::json("registration_crypto_vectors.json") else { return };
            let hex = captures::hex;
            assert!(hex(&fixture, "RegistrationTable") == key_table(true).unwrap(), "RegistrationTable");
            assert!(
                hex(&fixture, "MaterialWrapTable") == c::MATERIAL_WRAP_TABLE.as_ref().unwrap(),
                "MaterialWrapTable"
            );
            assert!(hex(&fixture, "ContextKey") == family_context_key(true).unwrap(), "ContextKey");
            assert_eq!(Some(captures::number(&fixture, "SelectorOffset") as usize), selector_offset());

            let mut checked = 0;
            for v in &captures::array(&fixture, "KeyVectors") {
                let passcode = captures::number(v, "Passcode") as u32;
                assert!(derive_key(true, &hex(v, "Context"), passcode) == Some(key16(v, "Key")), "Key");
                checked += 1;
            }
            for v in &captures::array(&fixture, "ResponseVectors") {
                let context = hex(v, "Context");
                let material = unwrap_material(true, &gather(&context).unwrap(), &context);
                assert!(material == Some(key16(v, "Material")), "Material");
                checked += 1;
            }
            eprintln!("PIN registration: {checked} captured values reproduced");
            assert!(checked > 0);
        }

        /// The account route end to end on captured sessions: the seed from the console's customData1
        /// keys the same session's request field, the account unwrap yields the field IV the sender
        /// used, and the two routes' unwraps disagree on the same context.
        #[test]
        fn captured_account_requests_open_under_the_seed_key() {
            let Some(fixture) = captures::json("account_key_path_vectors.json") else { return };
            let vectors = captures::array(&fixture, "vectors");
            assert_eq!(vectors.len(), 3);
            for v in &vectors {
                let context = captures::hex(v, "context");
                let wrapped = gather(&context).unwrap();
                let material = unwrap_account_material(true, &wrapped, &context).unwrap();
                assert!(unwrap_material(true, &wrapped, &context) != Some(material), "the routes' unwraps");

                let seed = account_seed::recover_custom_data1(
                    true,
                    &base64_16(v, "data1"),
                    &base64_16(v, "data2"),
                    captures::string(v, "customData1").as_bytes(),
                )
                .unwrap();
                let mut field = captures::hex(v, "requestField");
                account_field(true, &context, &seed, &material).unwrap().decrypt(FIELD_COUNTER, &mut field);
                // The first block checks the IV, the rest the key.
                let head = format!("Client-Type: {}\r\n", c::CLIENT_TYPE_HEX);
                assert!(field.starts_with(head.as_bytes()), "the field's first line");
                assert!(field.windows(14).any(|w| w == b"Np-AccountId: "), "the field's second line");
                assert!(field.ends_with(b"\r\n"), "the field's end");

                if v.get("solvedFieldIv").and_then(Value::as_str).is_some_and(|s| !s.is_empty()) {
                    let iv = field_iv(&family_context_key(true).unwrap(), &material, FIELD_COUNTER);
                    assert!(iv == key16(v, "solvedFieldIv"), "solvedFieldIv");
                }
            }
        }

        /// The account route is not the PIN route with no passcode: none of the 32 raw table entries
        /// opens a captured account-route reply, for either family.
        #[test]
        fn no_raw_table_entry_opens_a_captured_account_reply() {
            let Some(fixture) = captures::json("nopin_registration_vectors.json") else { return };
            let mut checked = 0;
            for v in &captures::array(&fixture, "vectors") {
                let is_ps5 = captures::string(v, "platform").eq_ignore_ascii_case("ps5");
                let Some(table) = key_table(is_ps5) else { continue };
                if v.get("expectRegistKey").and_then(Value::as_str).is_none_or(str::is_empty) {
                    continue;
                }
                let (context, reply) = (captures::hex(v, "context"), captures::hex(v, "responseBody"));
                let material = unwrap_material(is_ps5, &gather(&context).unwrap(), &context).unwrap();
                let context_key = family_context_key(is_ps5).unwrap();
                for index in 0..32 {
                    let mut plain = reply.clone();
                    ControlField { key: *entry(table, index), material, context_key }
                        .decrypt(FIELD_COUNTER, &mut plain);
                    assert!(parse_pairing_record(&plain).is_none(), "table entry {index} opened the reply");
                    assert!(!opens_record(*entry(table, index), &reply), "table entry {index}, IV-free");
                }
                checked += 1;
            }
            eprintln!("account replies: {checked} captured replies resisted the raw table");
            assert!(checked > 0);
        }

        fn hmac16(key: &[u8], message: &[u8]) -> [u8; 16] {
            let mut mac = <Hmac<Sha256> as KeyInit>::new_from_slice(key).expect("HMAC takes any key length");
            mac.update(message);
            mac.finalize().into_bytes()[..16].try_into().unwrap()
        }

        fn sha16(first: &[u8], second: &[u8]) -> [u8; 16] {
            Sha256::new().chain_update(first).chain_update(second).finalize()[..16].try_into().unwrap()
        }

        fn xor(a: &[u8; 16], b: &[u8; 16]) -> [u8; 16] {
            std::array::from_fn(|i| a[i] ^ b[i])
        }

        /// The PIN fold's shape with four bytes of `data` in the passcode's place.
        fn fold4(table_entry: &[u8; 16], data: &[u8; 16]) -> [u8; 16] {
            let mut key = *table_entry;
            for (k, d) in key[12..].iter_mut().zip(data) {
                *k ^= d;
            }
            key
        }

        fn reversed(a: &[u8; 16]) -> [u8; 16] {
            std::array::from_fn(|i| a[15 - i])
        }

        fn aes_block(key: &[u8; 16], block: [u8; 16]) -> [u8; 16] {
            let mut block = aes::Block::from(block);
            Aes128::new(&(*key).into()).encrypt_block(&mut block);
            block.into()
        }

        /// The first 16 bytes of `data`, zero-padded.
        fn head16(data: &[u8]) -> [u8; 16] {
            std::array::from_fn(|i| data.get(i).copied().unwrap_or(0))
        }

        /// AES-CMAC (RFC 4493).
        fn cmac(key: &[u8; 16], message: &[u8]) -> [u8; 16] {
            let double = |v: [u8; 16]| {
                let mut out = (u128::from_be_bytes(v) << 1).to_be_bytes();
                if v[0] & 0x80 != 0 {
                    out[15] ^= 0x87;
                }
                out
            };
            let k1 = double(aes_block(key, [0; 16]));
            let k2 = double(k1);
            let complete = !message.is_empty() && message.len().is_multiple_of(16);
            let (head, tail) =
                message.split_at(if complete { message.len() - 16 } else { message.len() / 16 * 16 });
            let mut last = head16(tail);
            if !complete {
                last[tail.len()] = 0x80;
            }
            let last = xor(&last, if complete { &k1 } else { &k2 });
            let mut x = [0u8; 16];
            for block in head.chunks(16) {
                x = aes_block(key, xor(&x, &head16(block)));
            }
            aes_block(key, xor(&x, &last))
        }

        /// The transport key is no single-stage function of the cloud commands data or of the companion:
        /// none of the candidates opens the captured account-route reply. The check is proven first on a
        /// PIN reply under its known key.
        #[test]
        fn no_function_of_the_commands_data_or_the_companion_opens_a_captured_account_reply() {
            let Some(pin) = captures::json("registration_crypto_vectors.json") else { return };
            let Some(fixture) = captures::json("nopin_correlation_ps5.json") else { return };
            let known = captures::array(&pin, "ResponseVectors");
            assert!(!known.is_empty());
            for v in &known {
                let passcode = captures::number(v, "Passcode") as u32;
                let key = derive_key(true, &captures::hex(v, "Context"), passcode).unwrap();
                assert!(
                    opens_record(key, &captures::hex(v, "ResponseBody")),
                    "the known key opens its reply"
                );
            }
            // RFC 4493's empty-message example.
            let rfc_key = 0x2b7e1516_28aed2a6_abf71588_09cf4f3c_u128.to_be_bytes();
            assert_eq!(cmac(&rfc_key, b""), 0xbb1d6929_e9593728_7fa37d12_9b756746_u128.to_be_bytes());

            let (context, reply) =
                (captures::hex(&fixture, "context"), captures::hex(&fixture, "responseBody"));
            let table_entry = derive_key(true, &context, 0).unwrap();
            let context_key = family_context_key(true).unwrap();
            let mut candidates: Vec<(String, [u8; 16])> = Vec::new();

            let data = fixture.get("data").expect("the commands data");
            let (d1, d2) = (key16(data, "data1"), key16(data, "data2"));
            for (n, d) in [("data1", d1), ("data2", d2)] {
                candidates.extend([
                    (n.to_owned(), d),
                    (format!("{n}-reversed"), reversed(&d)),
                    (format!("tableEntry^{n}"), xor(&table_entry, &d)),
                    (format!("tableEntry-fold4-{n}"), fold4(&table_entry, &d)),
                    (format!("sha256({n})"), sha16(&d, b"")),
                    (format!("hmac({n}, tableEntry)"), hmac16(&d, &table_entry)),
                    (format!("hmac(tableEntry, {n})"), hmac16(&table_entry, &d)),
                    (format!("hmac(contextKey, {n})"), hmac16(&context_key, &d)),
                    (format!("hmac({n}, contextKey)"), hmac16(&d, &context_key)),
                ]);
            }
            candidates.extend([
                ("data1^data2".to_owned(), xor(&d1, &d2)),
                ("sha256(data1||data2)".to_owned(), sha16(&d1, &d2)),
                ("sha256(data2||data1)".to_owned(), sha16(&d2, &d1)),
                ("hmac(data1, data2)".to_owned(), hmac16(&d1, &d2)),
                ("hmac(data2, data1)".to_owned(), hmac16(&d2, &d1)),
            ]);

            let material = unwrap_material(true, &gather(&context).unwrap(), &context).unwrap();
            let inputs: [(&str, Vec<u8>); 7] = [
                ("context", context.clone()),
                ("contextHead16", context[..16].to_vec()),
                ("material", material.to_vec()),
                ("registkey", captures::hex(&fixture, "expectRegistKey")),
                ("accountId", captures::string(&fixture, "accountId").as_bytes().to_vec()),
                ("tableEntry", table_entry.to_vec()),
                ("empty", Vec::new()),
            ];
            let companion = key16(&fixture, "companion");
            let companion2 =
                if fixture.get("companion2").is_some() { key16(&fixture, "companion2") } else { companion };
            for (n, k) in [("companion", companion), ("companion2", companion2)] {
                candidates.extend([
                    (n.to_owned(), k),
                    (format!("{n}-reversed"), reversed(&k)),
                    (format!("tableEntry^{n}"), xor(&table_entry, &k)),
                    (format!("tableEntry+fold4({n})"), fold4(&table_entry, &k)),
                ]);
                for (m, v) in &inputs {
                    candidates.extend([
                        (format!("hmac256({n},{m})"), hmac16(&k, v)),
                        (format!("hmac256({m},{n})"), hmac16(v, &k)),
                        (format!("sha256({n}+{m})"), sha16(&k, v)),
                        (format!("sha256({m}+{n})"), sha16(v, &k)),
                        (format!("aesEcb({n},{m}[0:16])"), aes_block(&k, head16(v))),
                        (format!("cmac({n},{m})"), cmac(&k, v)),
                    ]);
                }
            }

            let hits: Vec<&str> = candidates
                .iter()
                .filter(|(_, key)| opens_record(*key, &reply))
                .map(|(l, _)| &l[..])
                .collect();
            eprintln!("account reply: {} candidate keys tried", candidates.len());
            assert!(hits.is_empty(), "opened the captured account-route reply: {hits:?}");
        }
    }
}
