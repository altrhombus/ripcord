//! control-proto.kat: SESSION_REQUEST out, SESSION_REPLY in, and the launch spec. The encodings are the
//! engine's (`takion::control`).

use ripcord_proto::base64;
use ripcord_proto::crypto::ecdh;
use ripcord_proto::sess::launch_spec;
use ripcord_proto::takion::control::{EventCode, SessionReply, SessionRequest};

use super::{DOMAIN, DerivedBytes, Kat, VectorFile, hex, hex_or_dash};

/// (server version, token, key accepted, version accepted, session key, version string, public key
/// length, carries extendedInfo).
type ReplyCase<'a> = (u32, u32, bool, bool, &'a str, Option<&'a str>, usize, bool);
/// (width, height, fps, bitrate, mtu, rtt, hevc, hdr).
type SpecCase = (i32, i32, i32, i32, i32, i32, bool, bool);

pub(super) fn control_proto() -> VectorFile {
    let mut s = DerivedBytes::new(&format!("{DOMAIN}/proto"));
    let mut k = Kat::new();

    k.line("# ripcord-3ds control-plane protobuf known-answer vectors (SESSION_REQUEST/SESSION_REPLY)");
    k.generated_by();
    k.line("# encoded by Google.Protobuf from docs/protocol/stream_control.proto, which is the");
    k.line("# authority for every field number here. DO NOT EDIT - regenerate.");
    k.line("#");
    k.line("# All string fields are hex-encoded, not quoted: a .kat line is whitespace-split, and a");
    k.line("# launch spec is base64 that could legally contain anything a quoting scheme would then");
    k.line("# have to escape.");
    k.line("#");
    k.line("# '-' stands in for any field whose hex would be the empty string, because an empty field");
    k.line("# is invisible to a whitespace-splitting reader - it shifts every later field left by one");
    k.line("# rather than reporting itself, which is the same trap the gmac vectors' zero-length AAD");
    k.line("# already documents. On a REQUIRED field (sessionKey, launchSpecJson, encryptedKey) it");
    k.line("# therefore means present-but-zero-length; on an OPTIONAL one (ecdhPublicKey,");
    k.line("# ecdhSignature, serverVersionString) it means absent. Those are distinguishable by");
    k.line("# position alone, and no vector here needs a zero-length optional.");
    k.line("version 1");
    k.blank();

    let requests = session_requests(&mut k, &mut s);
    let replies = session_replies(&mut k, &mut s);
    launch_specs(&mut k, &mut s);

    k.finish("control-proto.kat", format!("  sessionreq={requests} sessionreply={replies}"))
}

/// A shape-accurate public key (the signature covers bytes, not a point) and its signature.
fn signed_key(s: &mut DerivedBytes, length: usize) -> (Vec<u8>, [u8; 32]) {
    let mut public = s.next(length);
    public[0] = 0x04;
    let signature = ecdh::public_key_signature(&s.next16(), &public);
    (public, signature)
}

fn session_requests(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line(
        "# sessionreq <clientVersion> <sessionKeyHex> <launchSpecHex> <encryptedKeyHex> <pubHex|-> <sigHex|-> <encodedHex>",
    );
    // The first request's shape, then each axis moved: the other curve, the optionals absent, and a
    // launch spec long enough for a two-byte length prefix.
    let cases: [(u32, &str, usize, usize, bool); 5] = [
        (17, "InvalidSessionId", 220, 133, true),
        (17, "InvalidSessionId", 900, 133, true),
        (9, "InvalidSessionId", 180, 65, true),
        (17, "", 4, 133, true),
        (17, "InvalidSessionId", 200, 0, false),
    ];
    for (version, session_key, spec_length, pub_length, optionals) in cases {
        // The real field is OFB-encrypted then base64'd: opaque ASCII on the wire.
        let launch_spec = base64::encode(&s.next(spec_length));
        let encrypted_key = [0u8; 4]; // unused; the vendor sends four zeros
        let signed = optionals.then(|| signed_key(s, pub_length));
        let request = SessionRequest {
            client_version: version,
            session_key: session_key.as_bytes(),
            launch_spec: launch_spec.as_bytes(),
            encrypted_key: &encrypted_key,
            ecdh_public_key: signed.as_ref().map(|(p, _)| p.as_slice()),
            ecdh_signature: signed.as_ref().map(|(_, sig)| sig.as_slice()),
            session_id: None,
        };
        k.line(format!(
            "sessionreq {version} {} {} {} {} {} {}",
            hex_or_dash(session_key.as_bytes()),
            hex_or_dash(launch_spec.as_bytes()),
            hex_or_dash(&encrypted_key),
            hex_or_dash(request.ecdh_public_key.unwrap_or_default()),
            hex_or_dash(request.ecdh_signature.unwrap_or_default()),
            hex(&request.build())
        ));
    }
    // `sessionreq7` carries field 7 before the encoding: a console's own id as the key, repeated there.
    k.line("# sessionreq7 <clientVersion> <sessionKeyHex> <launchSpecHex> <encryptedKeyHex> <pubHex|-> <sigHex|-> <sessionIdHex> <encodedHex>");
    let id = base64::encode(&s.next(54));
    let launch_spec = base64::encode(&s.next(220));
    let signed = signed_key(s, 133);
    let request = SessionRequest {
        client_version: 9,
        session_key: id.as_bytes(),
        launch_spec: launch_spec.as_bytes(),
        encrypted_key: &[],
        ecdh_public_key: Some(&signed.0),
        ecdh_signature: Some(&signed.1),
        session_id: Some(id.as_bytes()),
    };
    k.line(format!(
        "sessionreq7 9 {} {} - {} {} {} {}",
        hex(id.as_bytes()),
        hex(launch_spec.as_bytes()),
        hex(&signed.0),
        hex(&signed.1),
        hex(id.as_bytes()),
        hex(&request.build())
    ));
    k.blank();
    cases.len() + 1
}

fn session_replies(k: &mut Kat, s: &mut DerivedBytes) -> usize {
    k.line(
        "# sessionreply <encodedHex> <serverVersion> <token> <encKeyAccepted> <versionAccepted> \
         <sessionKeyHex> <serverVersionStringHex|-> <pubHex|-> <sigHex|->",
    );
    // One case carries extendedInfo (field 6, a nested message) for the parser to skip.
    let cases: [ReplyCase<'_>; 5] = [
        (17, 0, true, true, "InvalidSessionId", Some("1.0"), 133, false),
        (17, 0xDEAD_BEEF, true, true, "InvalidSessionId", None, 133, false),
        (9, 1, false, true, "s", Some("9.60"), 65, false),
        (17, 42, true, false, "InvalidSessionId", Some("1.0"), 133, true),
        (17, 7, true, true, "InvalidSessionId", None, 0, false),
    ];
    for (version, token, key_ok, version_ok, session_key, version_string, pub_length, extended) in cases {
        let signed = (pub_length > 0).then(|| signed_key(s, pub_length));
        let reply = SessionReply {
            server_version: version,
            token,
            encrypted_key_accepted: key_ok,
            version_accepted: version_ok,
            session_key: session_key.as_bytes(),
            server_version_string: version_string.map(str::as_bytes),
            ecdh_public_key: signed.as_ref().map(|(p, _)| p.as_slice()),
            ecdh_signature: signed.as_ref().map(|(_, sig)| sig.as_slice()),
        };
        let info = EventCode { event_code: b"0", name: Some(b"ok") };
        let encoded = reply.build_with_extended_info(extended.then_some(&info));
        k.line(format!(
            "sessionreply {} {version} {token} {} {} {} {} {} {}",
            hex(&encoded),
            u8::from(key_ok),
            u8::from(version_ok),
            hex_or_dash(session_key.as_bytes()),
            version_string.map_or("-".to_owned(), |v| hex_or_dash(v.as_bytes())),
            hex_or_dash(reply.ecdh_public_key.unwrap_or_default()),
            hex_or_dash(reply.ecdh_signature.unwrap_or_default())
        ));
    }
    k.blank();
    cases.len()
}

fn launch_specs(k: &mut Kat, s: &mut DerivedBytes) {
    k.line("# launchspec <w> <h> <fps> <bitrateKbps> <mtu> <rttMs> <hevc 0|1> <hdr 0|1> <handshakeKey16> <jsonHex>");
    // The ladder is the branching part: below every rung, mid-ladder, the top rung, and off the ladder.
    let cases: [SpecCase; 5] = [
        (640, 360, 30, 2000, 1454, 0, false, false),
        (640, 360, 60, 3000, 1400, 12, false, false),
        (1280, 720, 60, 10000, 1454, 0, false, false),
        (1920, 1080, 60, 30000, 1454, 250, true, false),
        (854, 480, 30, 4000, 1200, 7, false, true),
    ];
    for (width, height, fps, bitrate_kbps, mtu, rtt_ms, hevc, hdr) in cases {
        let handshake_key = s.next16();
        // `launchspec1` is the single-resolution form.
        for single_resolution in [false, true] {
            let params = launch_spec::Params {
                width,
                height,
                fps,
                bitrate_kbps,
                mtu,
                rtt_ms,
                hevc,
                hdr,
                single_resolution,
            };
            let json = launch_spec::build(&params, &handshake_key);
            k.line(format!(
                "launchspec{} {width} {height} {fps} {bitrate_kbps} {mtu} {rtt_ms} {} {} {} {}",
                if single_resolution { "1" } else { "" },
                u8::from(hevc),
                u8::from(hdr),
                hex(&handshake_key),
                hex(json.as_bytes())
            ));
        }
    }
    k.blank();
}
