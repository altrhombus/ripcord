//! The crypto files: control-crypto, stream-crypto, registration-crypto, account-pairing and
//! session-crypto. Ported from `LabVectors.cs`; each emitter draws its inputs in the order .NET does, since
//! a reordered draw shifts every later byte.

use ripcord_proto::base64;
use ripcord_proto::crypto::ecdh::{self, Curve, Ecdh, RustCryptoEcdh};
use ripcord_proto::crypto::modes;
use ripcord_proto::halyard::{self, account_seed, control, registration};
use ripcord_proto::sess::regist;
use ripcord_proto::stream::{key_schedule, packet_crypto};

use super::{DOMAIN, DerivedBytes, Kat, VectorFile, hex};

const DIRECTIONS: [u8; 2] =
    [key_schedule::DIRECTION_CLIENT_TO_SERVER, key_schedule::DIRECTION_SERVER_TO_CLIENT];

fn absent(what: &str) -> String {
    format!("{what}: the tables are absent from this build")
}

// ---- control-crypto.kat ----

pub(super) fn control_crypto() -> Result<VectorFile, String> {
    let mut s = DerivedBytes::new(DOMAIN);
    let mut k = Kat::new();
    let ps4 = halyard::has_ps4_tables();

    k.line("# ripcord-3ds v1 control-crypto known-answer vectors");
    k.generated_by();
    k.line(format!("# inputs are SHA-256(\"{DOMAIN}\" || counter); constants are the committed bundle."));
    k.line("# DO NOT EDIT - regenerate. A diff here is a change in the crypto.");
    k.line("version 1");
    k.line(format!("ps4tables {}", u8::from(ps4)));
    k.blank();

    let kdf = emit_kdf(&mut k, &mut s, ps4)?;
    let ctx = emit_context_keys(&mut k)?;
    let iv = emit_field_iv(&mut k, &mut s);
    let mode = emit_cipher_modes(&mut k, &mut s);
    let field = emit_end_to_end(&mut k, &mut s)?;

    let summary = format!(
        "  kdf={kdf} ctxkey={ctx} iv={iv} mode={mode} field={field}  (ps4 tables {})",
        if ps4 { "present" } else { "absent" }
    );
    Ok(k.finish("control-crypto.kat", summary))
}

fn emit_kdf(k: &mut Kat, s: &mut DerivedBytes, ps4: bool) -> Result<usize, String> {
    k.line("# kdf <family> <nonce16> <companion16> <key16> <material16>");
    let mut count = 0;
    let mut row = |k: &mut Kat, nonce: &[u8; 16], companion: &[u8; 16]| -> Result<(), String> {
        let families: &[(&str, i32)] = if ps4 {
            &[("ps5", halyard::VERSION_SELECTOR_PS5), ("ps4", halyard::VERSION_SELECTOR_PS4)]
        } else {
            &[("ps5", halyard::VERSION_SELECTOR_PS5)]
        };
        for &(family, selector) in families {
            let keys = control::kdf(nonce, companion, selector).ok_or_else(|| absent("kdf"))?;
            k.line(format!(
                "kdf {family} {} {} {} {}",
                hex(nonce),
                hex(companion),
                hex(&keys.key),
                hex(&keys.material)
            ));
            count += 1;
        }
        Ok(())
    };

    // Both selector bytes (nonce[0] >> 3 and nonce[7] >> 3) swept across all 32 entries.
    for index in 0..32u8 {
        let mut nonce = s.next16();
        let companion = s.next16();
        nonce[0] = (index << 3) | (nonce[0] & 0x07);
        nonce[7] = (index << 3) | (nonce[7] & 0x07);
        row(k, &nonce, &companion)?;
    }
    // And the two selectors differing, so one index used for both tables fails.
    for i in 0..8u8 {
        let mut nonce = s.next16();
        let companion = s.next16();
        nonce[0] = i << 3;
        nonce[7] = (31 - i) << 3;
        row(k, &nonce, &companion)?;
    }
    k.blank();
    Ok(count)
}

fn emit_context_keys(k: &mut Kat) -> Result<usize, String> {
    k.line("# ctxkey <codecSelector> <versionSelector> <key16>");
    let mut count = 0;
    for codec in [0, 1, 7, 8, 9, 10, 255] {
        for version in [0, 1, 2] {
            let key = control::context_key(codec, version).ok_or_else(|| absent("ctxkey"))?;
            k.line(format!("ctxkey {codec} {version} {}", hex(key)));
            count += 1;
        }
    }
    k.blank();
    Ok(count)
}

fn emit_field_iv(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line("# iv <contextKey16> <material16> <counter> <iv16>");
    let counters: [u64; 13] =
        [0, 1, 2, 3, 4, 255, 256, 65535, 65536, 0x7FFF_FFFF, 0xFFFF_FFFF, 0x1_0000_0000, u64::MAX];
    for counter in counters {
        let context_key = s.next16();
        let material = s.next16();
        let iv = control::field_iv(&context_key, &material, counter);
        k.line(format!("iv {} {} {counter} {}", hex(&context_key), hex(&material), hex(&iv)));
    }
    k.blank();
    counters.len()
}

fn emit_cipher_modes(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line("# cfbenc/cfbdec/ofb <key16> <iv16> <input> <output>");
    let lengths = [1, 2, 15, 16, 17, 31, 32, 33, 47, 64, 100];
    for length in lengths {
        let key = s.next16();
        let iv = s.next16();
        let plaintext = s.next(length);

        let mut ciphertext = plaintext.clone();
        modes::cfb128(&key, &iv, &mut ciphertext, true);
        k.line(format!("cfbenc {} {} {} {}", hex(&key), hex(&iv), hex(&plaintext), hex(&ciphertext)));

        let mut recovered = ciphertext.clone();
        modes::cfb128(&key, &iv, &mut recovered, false);
        k.line(format!("cfbdec {} {} {} {}", hex(&key), hex(&iv), hex(&ciphertext), hex(&recovered)));

        let mut ofb = plaintext.clone();
        modes::ofb(&key, &iv, &mut ofb);
        k.line(format!("ofb {} {} {} {}", hex(&key), hex(&iv), hex(&plaintext), hex(&ofb)));
    }
    k.blank();
    lengths.len() * 3
}

fn emit_end_to_end(k: &mut Kat, s: &mut DerivedBytes) -> Result<usize, String> {
    k.line("# field <nonce16> <companion16> <codecSel> <verSel> <counter> <plaintext> <ciphertextBase64>");
    k.line("# the full chain: kdf -> context-key select -> field iv -> aes-128-cfb -> base64");
    let mut count = 0;
    // Counters 0..4 are the real field order; the int fields (3 and 4) are 4 bytes.
    for codec in [0, 8] {
        for counter in 0..5u64 {
            let nonce = s.next16();
            let companion = s.next16();
            let plaintext = s.next(if counter == 3 || counter == 4 { 4 } else { 16 });
            let field =
                control::ControlField::new(&nonce, &companion, codec, 1).ok_or_else(|| absent("field"))?;
            let mut data = plaintext.clone();
            field.encrypt(counter, &mut data);
            k.line(format!(
                "field {} {} {codec} 1 {counter} {} {}",
                hex(&nonce),
                hex(&companion),
                hex(&plaintext),
                base64::encode(&data)
            ));
            count += 1;
        }
    }

    // The streaminfo path: the same IV derivation, OFB.
    k.line("# streaminfo <nonce16> <companion16> <codecSel> <verSel> <counter> <input> <output>");
    for i in 0..4u64 {
        let nonce = s.next16();
        let companion = s.next16();
        let data = s.next(48 + i as usize * 7);
        let field =
            control::ControlField::new(&nonce, &companion, 0, 1).ok_or_else(|| absent("streaminfo"))?;
        let mut output = data.clone();
        field.streaminfo_crypt(i, &mut output);
        k.line(format!(
            "streaminfo {} {} 0 1 {i} {} {}",
            hex(&nonce),
            hex(&companion),
            hex(&data),
            hex(&output)
        ));
        count += 1;
    }
    k.blank();
    Ok(count)
}

// ---- stream-crypto.kat ----

pub(super) fn stream_crypto() -> VectorFile {
    let domain = format!("{DOMAIN}/stream");
    let mut s = DerivedBytes::new(&domain);
    let mut k = Kat::new();

    k.line("# ripcord-3ds v1 stream-plane crypto known-answer vectors");
    k.generated_by();
    k.line(format!("# inputs are SHA-256(\"{domain}\" || counter). DO NOT EDIT - regenerate."));
    k.line("version 1");
    k.blank();

    // gmac: AAD lengths bracketing the GHASH block, and empty ("-").
    k.line("# gmac <key16> <iv16> <aad_hex> <tag16>");
    let lengths = [0, 1, 15, 16, 17, 31, 32, 33, 100];
    for length in lengths {
        let key = s.next16();
        let iv = s.next16();
        let aad = s.next(length);
        let tag = packet_crypto::gmac(&key, &iv, &aad);
        k.line(format!("gmac {} {} {} {}", hex(&key), hex(&iv), super::hex_or_dash(&aad), hex(&tag)));
    }
    k.blank();

    // streamkdf: both curves' shared-secret lengths, both directions.
    k.line("# streamkdf <sharedSecretHex> <handshakeKey16> <direction> <aesKey16> <baseIv16>");
    let mut kdf_count = 0;
    for secret_length in [32, 66] {
        for direction in DIRECTIONS {
            let shared = s.next(secret_length);
            let handshake_key = s.next16();
            let keys = key_schedule::derive_direction(&shared, &handshake_key, direction);
            k.line(format!(
                "streamkdf {} {} {direction} {} {}",
                hex(&shared),
                hex(&handshake_key),
                hex(&keys.aes_key),
                hex(&keys.base_iv)
            ));
            kdf_count += 1;
        }
    }
    k.blank();

    // packetnonce: block boundaries, either side of a rotation window, and the 32- and 64-bit edges.
    k.line("# packetnonce <aesKey16> <baseIv16> <keystreamOffset> <gmacNonce16> <ctrNonce16> <gmacKey16>");
    let offsets: [u64; 12] = [
        0,
        1,
        15,
        16,
        17,
        45000 * 16 - 16,
        45000 * 16,
        45000 * 16 + 16,
        90000 * 16,
        0xFFFF_FFFF,
        0x1_0000_0000,
        u64::MAX - 16,
    ];
    for offset in offsets {
        let aes_key = s.next16();
        let base_iv = s.next16();
        let c = packet_crypto::PacketCrypto::new(&aes_key, &base_iv);
        k.line(format!(
            "packetnonce {} {} {offset} {} {} {}",
            hex(&aes_key),
            hex(&base_iv),
            hex(&c.gmac_nonce(offset)),
            hex(&c.ctr_nonce(offset)),
            hex(&c.gmac_key(offset))
        ));
    }
    k.blank();

    // packettag: A/V, input, control and loss-report packets, which zero different AAD fields.
    k.line(
        "# packettag <aesKey16> <baseIv16> <keystreamOffset> <zeroKeystreamOffset> <tagOffset> <packet_hex> <tag4>",
    );
    let classes = [
        (packet_crypto::AV_TAG_OFFSET, false),
        (packet_crypto::INPUT_TAG_OFFSET, false),
        (5, true),
        (7, true),
    ];
    let mut tag_count = 0;
    for (tag_offset, zero_offset) in classes {
        for offset in [0u64, 16, 45000 * 16 + 32] {
            let aes_key = s.next16();
            let base_iv = s.next16();
            let packet = s.next(tag_offset + 4 + 20);
            let mut c = packet_crypto::PacketCrypto::new(&aes_key, &base_iv);
            let tag = c
                .compute_tag(offset, &packet, tag_offset, zero_offset)
                .expect("a packet long enough for its tag");
            k.line(format!(
                "packettag {} {} {offset} {} {tag_offset} {} {}",
                hex(&aes_key),
                hex(&base_iv),
                u8::from(zero_offset),
                hex(&packet),
                hex(&tag)
            ));
            tag_count += 1;
        }
    }
    k.blank();

    let summary = format!(
        "  gmac={} streamkdf={kdf_count} packetnonce={} packettag={tag_count}",
        lengths.len(),
        offsets.len()
    );
    k.finish("stream-crypto.kat", summary)
}

// ---- registration-crypto.kat ----

pub(super) fn registration_crypto() -> Result<VectorFile, String> {
    let domain = format!("{DOMAIN}/registration");
    let mut s = DerivedBytes::new(&domain);
    let mut k = Kat::new();
    let ps4 = halyard::has_ps4_registration();
    let selector_offset = registration::selector_offset().ok_or_else(|| absent("registration"))?;

    k.line("# ripcord v1 PIN-registration known-answer vectors");
    k.generated_by();
    k.line(format!("# inputs are SHA-256(\"{domain}\" || counter). DO NOT EDIT - regenerate."));
    k.line("version 1");
    k.line(format!("ps4tables {}", u8::from(ps4)));
    k.blank();

    // Long enough for the selector and the scatter offsets.
    let context_length = (selector_offset + 1).max(registration::WRAPPED_LOW + 8);
    let mut count = 0;
    for i in 0..24 {
        let context = s.next(context_length);
        let material = s.next16();
        // Eight digits, as the console shows.
        let passcode = u32::from_be_bytes(s.next(4).try_into().expect("4 bytes")) % 100_000_000;
        let is_ps5 = i % 2 == 0 || !ps4;

        let key =
            registration::derive_key(is_ps5, &context, passcode).ok_or_else(|| absent("registration"))?;
        let wrapped =
            registration::wrap_material(is_ps5, &material, &context).ok_or_else(|| absent("registration"))?;
        if registration::unwrap_material(is_ps5, &wrapped, &context) != Some(material) {
            return Err("wrap/unwrap round trip failed on the engine side".to_owned());
        }
        k.line(format!(
            "registration {} {} {passcode} {} {} {}",
            u8::from(is_ps5),
            hex(&context),
            hex(&material),
            hex(&key),
            hex(&wrapped)
        ));
        count += 1;
    }
    k.blank();
    k.line(format!("# selectorOffset {selector_offset}"));
    k.line(format!("# wrappedOffsets {} {}", registration::WRAPPED_LOW, registration::WRAPPED_HIGH));

    Ok(k.finish("registration-crypto.kat", format!("  registration={count}")))
}

// ---- account-pairing.kat ----

pub(super) fn account_pairing() -> Result<VectorFile, String> {
    let domain = format!("{DOMAIN}/account");
    let mut s = DerivedBytes::new(&domain);
    let mut k = Kat::new();
    let ps4 = halyard::has_ps4_registration();

    k.line("# ripcord v1 account (no-PIN) pairing known-answer vectors");
    k.generated_by();
    k.line(format!(
        "# inputs are SHA-256(\"{domain}\" || counter), all synthetic. DO NOT EDIT - regenerate."
    ));
    k.line("#");
    k.line("# seed <ps5> <data1> <data2> <seed> <ciphertext> <customData1>");
    k.line("# accountwrap <ps5> <context> <material> <wrapped>");
    k.line("# accountrgst <ps5> <accountId> <randomContext> <material> <seed> <key> <body>");
    k.line("#             <replyPlain> <replyCipher> <registKey> <companion> <keyType>");
    k.line("version 1");
    k.line(format!("ps4tables {}", u8::from(ps4)));
    k.blank();

    let families: &[bool] = if ps4 { &[true, false] } else { &[true] };
    let family = |i: usize| families[i % families.len()];

    // Seed delivery: customData1 -> seed. Half the ciphertexts carry the 17th byte every observed one
    // has, which recovery must ignore; the other half are the 16-byte seal.
    let mut seed_count = 0;
    for i in 0..16 {
        let is_ps5 = family(i);
        let data1 = s.next16();
        let data2 = s.next16();
        let seed = s.next16();
        let ciphertext = if (i / families.len()).is_multiple_of(2) {
            account_seed::seal(is_ps5, &data1, &data2, &seed).ok_or_else(|| absent("seed"))?.to_vec()
        } else {
            let mut plain = [seed.to_vec(), s.next(1)].concat();
            account_seed::seed_field(is_ps5, &data1, &data2)
                .ok_or_else(|| absent("seed"))?
                .encrypt(registration::FIELD_COUNTER, &mut plain);
            plain
        };
        let custom_data1 = account_seed::encode_custom_data1(&ciphertext);
        if account_seed::recover_custom_data1(is_ps5, &data1, &data2, custom_data1.as_bytes()) != Some(seed) {
            return Err("seed round trip failed on the engine side".to_owned());
        }
        k.line(format!(
            "seed {} {} {} {} {} {custom_data1}",
            u8::from(is_ps5),
            hex(&data1),
            hex(&data2),
            hex(&seed),
            hex(&ciphertext)
        ));
        seed_count += 1;
    }
    k.blank();

    // The account route's material wrap.
    let mut wrap_count = 0;
    for i in 0..16 {
        let is_ps5 = family(i);
        let context = s.next(registration::CONTEXT_LENGTH);
        let material = s.next16();
        let wrapped = registration::wrap_account_material(is_ps5, &material, &context)
            .ok_or_else(|| absent("accountwrap"))?;
        if registration::unwrap_account_material(is_ps5, &wrapped, &context) != Some(material) {
            return Err("account wrap round trip failed on the engine side".to_owned());
        }
        k.line(format!(
            "accountwrap {} {} {} {}",
            u8::from(is_ps5),
            hex(&context),
            hex(&material),
            hex(&wrapped)
        ));
        wrap_count += 1;
    }
    k.blank();

    // Whole /sess/rgst exchanges: the request from the engine's own exchange, a record-shaped reply
    // sealed under the same transport key, and the record the exchange opens it into.
    let mut rgst_count = 0;
    for i in 0..8 {
        let is_ps5 = family(i);
        // A synthetic numeric id on most lines; a non-numeric one, base64'd as its own bytes, on the last pair.
        let account_id = if i < 6 {
            (u64::from_be_bytes(s.next(8).try_into().expect("8 bytes")) >> 1).to_string()
        } else {
            format!("synthetic-account-{i}")
        };
        let random_context: [u8; registration::CONTEXT_LENGTH] =
            s.next(registration::CONTEXT_LENGTH).try_into().expect("context length");
        let material = s.next16();
        let seed = s.next16();

        let (exchange, request) =
            regist::Exchange::account(is_ps5, &seed, &account_id, "192.0.2.1", &random_context, &material)
                .map_err(|e| format!("account exchange refused: {e:?}"))?;
        let field_length = regist::field_plaintext(&account_id).ok_or("empty account id")?.len();
        let body = &request[request.len() - (registration::CONTEXT_LENGTH + field_length)..];
        let context = &body[..registration::CONTEXT_LENGTH];

        let regist_key = hex(&s.next(4)).into_bytes();
        let companion = s.next16();
        let key_type = 1 + (i % 3);
        let reply_plain = format!(
            "{}-RegistKey: {}\r\nRP-Key: {}\r\nRP-KeyType: {key_type}\r\n",
            if is_ps5 { "PS5" } else { "PS4" },
            hex(&regist_key),
            hex(&companion)
        )
        .into_bytes();
        let mut reply_cipher = reply_plain.clone();
        registration::account_field(is_ps5, context, &seed, &material)
            .ok_or_else(|| absent("accountrgst"))?
            .encrypt(registration::FIELD_COUNTER, &mut reply_cipher);

        let response = [b"HTTP/1.1 200 OK\r\n\r\n".as_slice(), &reply_cipher].concat();
        let record = exchange.open(&response).map_err(|e| format!("account reply refused: {e:?}"))?;
        if record.registration_key != regist_key || record.companion != companion {
            return Err("account reply did not parse on the engine side".to_owned());
        }
        k.line(format!(
            "accountrgst {} {account_id} {} {} {} {} {} {} {} {} {} {}",
            u8::from(is_ps5),
            hex(&random_context),
            hex(&material),
            hex(&seed),
            hex(&exchange.transport_key()),
            hex(body),
            hex(&reply_plain),
            hex(&reply_cipher),
            hex(&record.registration_key),
            hex(&record.companion),
            record.key_type
        ));
        rgst_count += 1;
    }

    let summary = format!("  seed={seed_count} accountwrap={wrap_count} accountrgst={rgst_count}");
    Ok(k.finish("account-pairing.kat", summary))
}

// ---- session-crypto.kat ----

const CURVES: [Curve; 2] = [Curve::P256, Curve::P521];

fn curve_name(curve: Curve) -> &'static str {
    match curve {
        Curve::P256 => "p256",
        Curve::P521 => "p521",
    }
}

/// A fixed key pair, from the next scalar the engine accepts. P-521's top byte is masked to its one
/// meaningful bit first; an out-of-range scalar is skipped and the next drawn, as .NET does.
pub(super) fn derive_key_pair(curve: Curve, s: &mut DerivedBytes) -> Result<(Vec<u8>, Vec<u8>), String> {
    for _ in 0..64 {
        let mut d = s.next(curve.private_key_length());
        if curve == Curve::P521 {
            d[0] &= 0x01;
        }
        if let Some(public) = RustCryptoEcdh.public_key(curve, &d) {
            return Ok((d, public));
        }
    }
    Err(format!("could not derive a valid {} scalar in 64 attempts", curve_name(curve)))
}

pub(super) fn session_crypto() -> Result<VectorFile, String> {
    let domain = format!("{DOMAIN}/session");
    let mut s = DerivedBytes::new(&domain);
    let mut k = Kat::new();

    k.line("# ripcord-3ds v1 stream key-agreement known-answer vectors (ECDH -> per-direction keys)");
    k.generated_by();
    k.line(format!("# inputs are SHA-256(\"{domain}\" || counter). DO NOT EDIT - regenerate."));
    k.line("#");
    k.line("# Curve names are p256/p521. Private scalars are fixed, NOT generated - a known-answer");
    k.line("# vector for a key agreement is impossible otherwise, which is why the C side exposes an");
    k.line("# explicit rc_ecdh_keypair_from_private() rather than a test-only back door.");
    k.line("version 1");
    k.blank();

    k.line("# ecdhpub <curve> <privHex> <pubHex>");
    let mut pub_count = 0;
    for curve in CURVES {
        for _ in 0..3 {
            let (d, public) = derive_key_pair(curve, &mut s)?;
            k.line(format!("ecdhpub {} {} {}", curve_name(curve), hex(&d), hex(&public)));
            pub_count += 1;
        }
    }
    k.blank();

    // Several draws per curve: a shared X written without its leading zeros agrees on most inputs only.
    k.line("# ecdhshared <curve> <localPrivHex> <peerPubHex> <sharedHex>");
    let mut shared_count = 0;
    for curve in CURVES {
        for _ in 0..4 {
            let (local, _) = derive_key_pair(curve, &mut s)?;
            let (_, peer) = derive_key_pair(curve, &mut s)?;
            let shared = RustCryptoEcdh.shared_secret(curve, &local, &peer).ok_or("shared_secret refused")?;
            k.line(format!(
                "ecdhshared {} {} {} {}",
                curve_name(curve),
                hex(&local),
                hex(&peer),
                hex(&shared)
            ));
            shared_count += 1;
        }
    }
    k.blank();

    k.line("# ecdhsig <handshakeKey16> <pubHex> <sigHex>");
    let mut sig_count = 0;
    for length in [65, 133] {
        for _ in 0..2 {
            let handshake_key = s.next16();
            let mut public = s.next(length);
            public[0] = 0x04;
            let signature = ecdh::public_key_signature(&handshake_key, &public);
            k.line(format!("ecdhsig {} {} {}", hex(&handshake_key), hex(&public), hex(&signature)));
            sig_count += 1;
        }
    }
    k.blank();

    // The whole chain to per-direction keys; the shared secret is deliberately not in the line.
    k.line(
        "# streamkeys <curve> <localPrivHex> <peerPubHex> <handshakeKey16> <direction> <aesKey16> <baseIv16>",
    );
    let mut keys_count = 0;
    for curve in CURVES {
        for _ in 0..2 {
            let (local, _) = derive_key_pair(curve, &mut s)?;
            let (_, peer) = derive_key_pair(curve, &mut s)?;
            let handshake_key = s.next16();
            for direction in DIRECTIONS {
                let keys =
                    ecdh::stream_keys(&RustCryptoEcdh, curve, &local, &peer, &handshake_key, direction)
                        .ok_or("key agreement refused")?;
                k.line(format!(
                    "streamkeys {} {} {} {} {direction} {} {}",
                    curve_name(curve),
                    hex(&local),
                    hex(&peer),
                    hex(&handshake_key),
                    hex(&keys.aes_key),
                    hex(&keys.base_iv)
                ));
                keys_count += 1;
            }
        }
    }
    k.blank();

    let summary = format!(
        "  ecdhpub={pub_count} ecdhshared={shared_count} ecdhsig={sig_count} streamkeys={keys_count}"
    );
    Ok(k.finish("session-crypto.kat", summary))
}
