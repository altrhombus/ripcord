//! v2-control.kat: the v2 control plane (`docs/protocol/ps5-v2-control-plane.md`). The registration
//! `RP-Hmac`, the token roll and the init choice, `RP-Hmac` over a control key, the control key schedule
//! and the GCM envelope in both directions, RPCS messages and frames, the init, init2 and ctrl requests,
//! and the v2 A/V and client-to-console packet sealing. Ported line for line by `LabV2Vectors.cs`, which
//! answers each through the .NET v2 code; the C core has no v2 and never reads this file.

use ripcord_proto::crypto::ecdh::{Curve, RustCryptoEcdh};
use ripcord_proto::halyard::rpcs::{self, Channel, Message};
use ripcord_proto::halyard::v2::{self, Envelope, InitFlavor, Role};
use ripcord_proto::sess::requests::{Addressing, ConnectionPath, CtrlFields};
use ripcord_proto::sess::v2 as sess_v2;
use ripcord_proto::stream::header::StreamHeader;
use ripcord_proto::stream::layout::PacketLayout;
use ripcord_proto::stream::packet_crypto::PacketCrypto;
use ripcord_proto::takion::sealer::Sealer;

use super::crypto::derive_key_pair;
use super::{DOMAIN, DerivedBytes, Kat, VectorFile, hex, hex_or_dash};

/// Two Host values in the padded form the requests send; documentation addresses, so nothing real.
const HOSTS: [&str; 2] = ["192.  0.  2.104:9295", "198. 51.100. 23:9303"];
const V2_INPUT_PAYLOAD: usize = 20;

fn absent() -> String {
    "v2-control: the bundled constants are absent from this build".to_owned()
}

struct Pair {
    client_private: Vec<u8>,
    console_private: Vec<u8>,
    client: Envelope,
    console: Envelope,
}

/// Two P-521 key pairs from the stream, then the session's K16: the client's and the console's ends.
fn pair(s: &mut DerivedBytes) -> Result<(Pair, [u8; 16]), String> {
    let (client_private, client_public) = derive_key_pair(Curve::P521, s)?;
    let (console_private, console_public) = derive_key_pair(Curve::P521, s)?;
    let k16 = s.next16();
    let client = Envelope::establish(&RustCryptoEcdh, &client_private, &console_public, &k16, Role::Client)
        .ok_or_else(absent)?;
    let console = Envelope::establish(&RustCryptoEcdh, &console_private, &client_public, &k16, Role::Console)
        .ok_or_else(absent)?;
    Ok((Pair { client_private, console_private, client, console }, k16))
}

pub(super) fn v2_control() -> Result<VectorFile, String> {
    let domain = format!("{DOMAIN}/v2");
    let mut s = DerivedBytes::new(&domain);
    let mut k = Kat::new();

    k.line("# ripcord v2 control-plane known-answer vectors (docs/protocol/ps5-v2-control-plane.md)");
    k.generated_by();
    k.line(format!("# inputs are SHA-256(\"{domain}\" || counter); constants are the committed bundle."));
    k.line("# DO NOT EDIT - regenerate. The C core has no v2 and does not read this file.");
    k.line("version 1");
    k.blank();

    // In the order the sections are written: each draws from the one stream.
    let counts = [
        ("regist", registration(&mut k, &mut s)?),
        ("rphmac", rp_hmac(&mut k, &mut s)),
        ("ctrlkey", control_keys(&mut k, &mut s)),
        ("envelope", envelopes(&mut k, &mut s)?),
        ("token", token(&mut k, &mut s)?),
        ("rpcs", rpcs_lines(&mut k, &mut s)?),
        ("requests", requests(&mut k, &mut s)?),
        ("av", av_packets(&mut k, &mut s)),
        ("seal", sealing(&mut k, &mut s)),
    ];

    let summary = counts.iter().map(|(n, c)| format!("{n}={c}")).collect::<Vec<_>>().join(" ");
    Ok(k.finish("v2-control.kat", format!("  {summary}")))
}

fn registration(k: &mut Kat, s: &mut DerivedBytes) -> Result<usize, String> {
    k.line("# registhmac <k16reg> <pin> <hmac>");
    let pins = [0u32, 1, 12_345_678, 99_999_999, u32::MAX];
    for pin in pins {
        let key = s.next16();
        k.line(format!("registhmac {} {pin} {}", hex(&key), hex(&v2::registration_hmac(&key, pin))));
    }
    k.blank();
    k.line("# registauth <pin> <hmac>   (keyed by the bundled registAuthKey, K16_reg)");
    let bundled = v2::registration_auth_key().ok_or_else(absent)?;
    for _ in 0..3 {
        let pin = u32::from_be_bytes(s.next(4).try_into().expect("4 bytes")) % 100_000_000;
        k.line(format!("registauth {pin} {}", hex(&v2::registration_hmac(bundled, pin))));
    }
    k.blank();
    Ok(pins.len() + 3)
}

fn rp_hmac(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line("# rphmac <k16> <publicKeyHex> <hmac>   (over the first 133 bytes)");
    let mut count = 0;
    for length in [133, 135] {
        for _ in 0..2 {
            let k16 = s.next16();
            let mut public = s.next(length);
            public[0] = 0x04;
            let mac = v2::rp_hmac(&k16, &public).expect("at least a point");
            k.line(format!("rphmac {} {} {}", hex(&k16), hex(&public), hex(&mac)));
            count += 1;
        }
    }
    k.blank();
    count
}

fn control_keys(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line("# ctrlkey <zHex> <k16> <purpose> <aesKey16> <baseIv16>");
    let mut count = 0;
    for _ in 0..4 {
        let z = s.next(66);
        let k16 = s.next16();
        for purpose in [v2::PURPOSE_CLIENT_TO_CONSOLE, v2::PURPOSE_CONSOLE_TO_CLIENT] {
            let keys = v2::control_key(&z, &k16, purpose);
            k.line(format!(
                "ctrlkey {} {} {purpose} {} {}",
                hex(&z),
                hex(&k16),
                hex(&keys.aes_key),
                hex(&keys.base_iv)
            ));
            count += 1;
        }
    }
    k.blank();
    count
}

fn envelopes(k: &mut Kat, s: &mut DerivedBytes) -> Result<usize, String> {
    k.line(
        "# envelope <clientPriv> <consolePriv> <k16> <counter> <aadHex|-> <plaintextHex> <clientSealed> <consoleSealed>",
    );
    // (counter, AAD length, plaintext length): counter 0 as init2 and ctrl use it, RPCS's continuation,
    // and one past 32 bits, where a narrow counter write would show.
    let cases: [(u64, usize, usize); 5] = [(0, 0, 33), (0, 60, 41), (1, 8, 16), (7, 0, 100), (1 << 32, 8, 1)];
    for (counter, aad_length, length) in cases {
        let (p, k16) = pair(s)?;
        let aad = s.next(aad_length);
        let plaintext = s.next(length);
        k.line(format!(
            "envelope {} {} {} {counter} {} {} {} {}",
            hex(&p.client_private),
            hex(&p.console_private),
            hex(&k16),
            hex_or_dash(&aad),
            hex(&plaintext),
            hex(&p.client.seal(&plaintext, &aad, counter)),
            hex(&p.console.seal(&plaintext, &aad, counter))
        ));
    }
    k.blank();
    Ok(cases.len())
}

fn token(k: &mut Kat, s: &mut DerivedBytes) -> Result<usize, String> {
    k.line("# token <rolledTokenHex|-> <k16>   ('-': the first session after pairing, keyed by K16_reg)");
    let bootstrap = v2::registration_auth_key().ok_or_else(absent)?;
    let rolled = s.next16();
    for held in [Some(&rolled), None] {
        let k16 = v2::resolve_k16(held, Some(bootstrap)).ok_or_else(absent)?;
        k.line(format!("token {} {}", held.map_or("-".to_owned(), |t| hex(t)), hex(&k16)));
    }
    k.line("# initselect <tokenHeld> <consoleSupportsGcm> <refused> <v1|v2>");
    for bits in 0..8u8 {
        let (held, gcm, refused) = (bits & 4 != 0, bits & 2 != 0, bits & 1 != 0);
        let flavor = match v2::select_init(held, gcm, refused) {
            InitFlavor::V1 => "v1",
            InitFlavor::V2 => "v2",
        };
        k.line(format!("initselect {} {} {} {flavor}", u8::from(held), u8::from(gcm), u8::from(refused)));
    }
    k.blank();
    Ok(2 + 8)
}

fn rpcs_lines(k: &mut Kat, s: &mut DerivedBytes) -> Result<usize, String> {
    k.line("# rpcsmsg <seq> <command> <flags> <payloadHex|-> <innerHex>");
    let messages = [
        (1u64, rpcs::KEEPALIVE, 0u16, rpcs::KEEPALIVE_PAYLOAD.to_vec()),
        (2, rpcs::PROBE_REPORT, 0, rpcs::probe_report_payload(rpcs::DEFAULT_MTU).to_vec()),
        (3, rpcs::ECHO_REQUEST, 0, rpcs::ECHO_PAYLOAD.to_vec()),
        (9, rpcs::ECHO_REPLY, 0, rpcs::ECHO_PAYLOAD.to_vec()),
        (4, rpcs::TEARDOWN, 0, Vec::new()),
        (0x0102_0304_0506_0708, rpcs::SESSION_ID, 1, s.next(19)),
    ];
    for (seq, command, flags, payload) in &messages {
        let inner =
            Message { seq: *seq, command: *command, flags: *flags, payload: payload.clone() }.encode();
        k.line(format!("rpcsmsg {seq} {command} {flags} {} {}", hex_or_dash(payload), hex(&inner)));
    }
    k.line("# rpcsprobe <mtu> <payloadHex>");
    let mtus = [1454u16, 1200, 576];
    for mtu in mtus {
        k.line(format!("rpcsprobe {mtu} {}", hex(&rpcs::probe_report_payload(mtu))));
    }
    k.line("# rpcsframe <clientPriv> <consolePriv> <k16> <sendCounter> <innerHex> <frameHex>");
    let counters = [1u64, 2, 300];
    for counter in counters {
        let (p, k16) = pair(s)?;
        let inner = Message { seq: counter, command: rpcs::KEEPALIVE, flags: 0, payload: s.next(4) }.encode();
        let frame = Channel::with_counters(p.client.clone(), counter, 1).seal(&inner);
        k.line(format!(
            "rpcsframe {} {} {} {counter} {} {}",
            hex(&p.client_private),
            hex(&p.console_private),
            hex(&k16),
            hex(&inner),
            hex(&frame)
        ));
    }
    k.blank();
    Ok(messages.len() + mtus.len() + counters.len())
}

fn addressing(host: &str, path: ConnectionPath) -> Addressing {
    Addressing { host_header: host.to_owned(), init_version_header: "Rp-Version", connection_path: path }
}

fn requests(k: &mut Kat, s: &mut DerivedBytes) -> Result<usize, String> {
    k.line("# v2init <hostHex> <registKeyHex|-> <k16> <publicKeyHex> <requestHex>");
    for (i, host) in HOSTS.iter().enumerate() {
        let registration_key = if i == 0 { s.next(4) } else { Vec::new() };
        let k16 = s.next16();
        let mut public = s.next(133);
        public[0] = 0x04;
        let mac = v2::rp_hmac(&k16, &public).expect("a point");
        let request =
            sess_v2::init(true, &addressing(host, ConnectionPath::Local), &registration_key, &public, &mac);
        k.line(format!(
            "v2init {} {} {} {} {}",
            hex(host.as_bytes()),
            hex_or_dash(&registration_key),
            hex(&k16),
            hex(&public),
            hex(&request)
        ));
    }
    k.line("# v2init2 <hostHex> <clientPriv> <consolePriv> <k16> <verifyKey> <requestHex>");
    for host in HOSTS {
        let (p, k16) = pair(s)?;
        let verify_key = s.next16();
        let request = sess_v2::init2(true, &addressing(host, ConnectionPath::Local), &p.client, &verify_key);
        k.line(format!(
            "v2init2 {} {} {} {} {} {}",
            hex(host.as_bytes()),
            hex(&p.client_private),
            hex(&p.console_private),
            hex(&k16),
            hex(&verify_key),
            hex(&request)
        ));
    }
    k.line(
        "# v2ctrl <hostHex> <clientPriv> <consolePriv> <k16> <registKeyHex> <deviceIdHex> <osMajor> <osMinor> <bitrate> <streamingType> <conPath> <requestHex>",
    );
    let cases = [(HOSTS[0], 10_000, ConnectionPath::Local), (HOSTS[1], 15_000, ConnectionPath::Rendezvous)];
    for (host, bitrate, path) in cases {
        let (p, k16) = pair(s)?;
        let registration_key = s.next(8);
        let device_id = s.next(16);
        let values = CtrlFields {
            registration_key: &registration_key,
            device_id: &device_id,
            os_major: 10,
            os_minor: 0,
            start_bitrate_kbps: bitrate,
            streaming_type: 0,
        };
        let request = sess_v2::ctrl(true, &addressing(host, path), &p.client, &values);
        k.line(format!(
            "v2ctrl {} {} {} {} {} {} 10 0 {bitrate} 0 {} {}",
            hex(host.as_bytes()),
            hex(&p.client_private),
            hex(&p.console_private),
            hex(&k16),
            hex(&registration_key),
            hex(&device_id),
            path as i32,
            hex(&request)
        ));
    }
    k.blank();
    Ok(HOSTS.len() * 2 + cases.len())
}

/// A v2 A/V packet's plaintext: derived bytes with the type at 0, the tag region zero and the keystream
/// offset at 22. The same few writes in both generators.
fn plain_av(s: &mut DerivedBytes, packet_type: u8, keystream_offset: u32, length: usize) -> Vec<u8> {
    let mut p = s.next(length);
    p[0] = packet_type;
    p[18..22].fill(0);
    p[22..26].copy_from_slice(&keystream_offset.to_be_bytes());
    p
}

fn av_packets(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line("# v2av <aesKey16> <baseIv16> <plainPacketHex> <sealedPacketHex>   (tag at 18, keystream offset at 22)");
    // (type, keystream offset, length): video's payload starts at 29, audio's at 28 (§8); offsets either
    // side of a GMAC rotation window.
    let cases: [(u8, u32, usize); 4] =
        [(2, 0, 69), (3, 16, 58), (2, 45_000 * 16 + 16, 129), (3, 90_000 * 16 + 32, 48)];
    for (packet_type, keystream_offset, length) in cases {
        let key = s.next16();
        let iv = s.next16();
        let plain = plain_av(s, packet_type, keystream_offset, length);
        let header = StreamHeader::parse_with(&plain, PacketLayout::V2).expect("a v2 header");
        let mut sealed = plain.clone();
        let mut crypto = PacketCrypto::new(&key, &iv);
        crypto.crypt_payload(u64::from(keystream_offset), &mut sealed[header.payload_offset()..]);
        crypto.seal(u64::from(keystream_offset), &mut sealed, PacketLayout::V2.av_tag_offset(), false);
        k.line(format!("v2av {} {} {} {}", hex(&key), hex(&iv), hex(&plain), hex(&sealed)));
    }
    k.blank();
    cases.len()
}

fn sealing(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line("# v2sealer <aesKey16> <baseIv16>   (a fresh client-to-console sealer, v2 layout)");
    k.line(
        "# v2seal <control|loss|input> <payloadOffset|-> <inHex> <outHex>   (in order, one keystream offset)",
    );
    let steps: [(&str, usize); 6] =
        [("control", 40), ("loss", 23), ("input", 48), ("input", 27), ("loss", 23), ("control", 13)];
    let mut count = 0;
    for _ in 0..2 {
        let key = s.next16();
        let iv = s.next16();
        k.line(format!("v2sealer {} {}", hex(&key), hex(&iv)));
        let mut sealer = Sealer::new(&key, &iv);
        sealer.set_layout(PacketLayout::V2);
        for (kind, length) in steps {
            let mut packet = s.next(length);
            let offset = match kind {
                "control" => {
                    packet[0] = 0x00;
                    let input = packet.clone();
                    sealer.seal_control(&mut packet);
                    k.line(format!("v2seal control - {} {}", hex(&input), hex(&packet)));
                    count += 1;
                    continue;
                }
                "loss" => {
                    packet[0] = 0x05;
                    None
                }
                _ => {
                    packet[0] = if length > 30 { 0x06 } else { 0x01 };
                    Some(V2_INPUT_PAYLOAD)
                }
            };
            let input = packet.clone();
            match offset {
                None => sealer.seal_loss_report(&mut packet),
                Some(o) => sealer.seal_input(&mut packet, o),
            }
            let offset = offset.map_or("-".to_owned(), |o| o.to_string());
            k.line(format!("v2seal {kind} {offset} {} {}", hex(&input), hex(&packet)));
            count += 1;
        }
    }
    k.blank();
    count
}

#[cfg(test)]
mod tests {
    use super::*;
    use ripcord_proto::crypto::ecdh::Ecdh;

    /// The v2 path's console public key must round-trip through RustCrypto as .NET's would: a sanity
    /// check that the pair helper draws what `derive_key_pair` draws.
    #[test]
    fn pairs_are_reproducible() {
        if !super::super::constants_bundled() {
            return;
        }
        let mut a = DerivedBytes::new("x");
        let mut b = DerivedBytes::new("x");
        let (pa, ka) = pair(&mut a).unwrap();
        let (pb, kb) = pair(&mut b).unwrap();
        assert_eq!((pa.client_private, ka), (pb.client_private, kb));
        assert_eq!(RustCryptoEcdh.public_key(Curve::P521, &pa.console_private).map(|p| p.len()), Some(133));
    }
}
