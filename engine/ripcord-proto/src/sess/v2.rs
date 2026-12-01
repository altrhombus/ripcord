//! The v2 control plane's `/sess` requests and replies (`docs/protocol/ps5-v2-control-plane.md` §3, §4):
//! `/sess/init` with the control public key, `/sess/init2` with the sealed `RP-VerifyKey`, and the
//! enveloped `/sess/ctrl`. Ported from `HalyardV2Requests.cs`, `HalyardV2Control.cs` and
//! `HalyardV2ControlHandshake.cs`; `v2-control.kat` compares each request with the .NET builder's, byte for
//! byte. The header values are the vendor client's as captured [W]; what `RP-SupportCmd` and `RP-Feature`
//! mean is [X] (§4).
//!
//! Each request goes on its own connection, and the console closes between them, so every envelope here
//! is sealed and opened at counter 0 [W].

use super::fields;
use super::http::{self, Request, Response};
use super::requests::{Addressing, CtrlFields, InitError, open_init as open_v1_init};
use crate::base64;
use crate::halyard::control::ControlField;
use crate::halyard::v2::{self, Envelope, GCM_TAG_LENGTH};

/// `RP-SupportCmd` on the v2 path [W]. The console answers 141000; what either means is [X].
pub const SUPPORT_CMD: &str = "120000";
pub const HEADER_VERIFY_KEY: &str = "RP-VerifyKey";
/// The v2 init and init2 go out as HTTP/1.2 [W]; ctrl stays HTTP/1.1.
pub const INIT_HTTP_VERSION: &str = "HTTP/1.2";

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// v2 `/sess/init` (§3, §4): v1's registration key and version, then `RP-SupportCmd`, our control public
/// key and its `RP-Hmac`, and `RP-Feature 1`. The header set of `FUN_180198a50` [C], in .NET's order.
pub fn init(
    is_ps5: bool,
    addressing: &Addressing,
    registration_key: &[u8],
    control_public_key: &[u8],
    rp_hmac: &[u8],
) -> Vec<u8> {
    Request::get(http::path(is_ps5, "init"))
        .version(INIT_HTTP_VERSION)
        .header("Host", addressing.host_header.as_str())
        .header("User-Agent", "remoteplay Windows")
        .header("Connection", "close")
        .header("RP-Registkey", hex(registration_key))
        .header(addressing.init_version_header, http::version(is_ps5))
        .header("RP-SupportCmd", SUPPORT_CMD)
        .header("RP-Pubkey", base64::encode(control_public_key))
        .header("RP-Hmac", base64::encode(rp_hmac))
        .header("RP-Feature", "1")
        .serialize()
}

/// A request's header lines, each with its CRLF: the serialization less the request line and the blank
/// line that ends it. The init2 envelope's AAD (§4).
pub fn header_block(serialized: &[u8]) -> &[u8] {
    let start = serialized.windows(2).position(|w| w == b"\r\n").map_or(0, |p| p + 2);
    let end = serialized.windows(4).rposition(|w| w == b"\r\n\r\n").map_or(serialized.len(), |p| p + 2);
    &serialized[start..end.max(start)]
}

/// v2 `/sess/init2` (§4): the freshly minted `RP-VerifyKey` as a header line, sealed at counter 0 with the
/// request's own header lines (before `RP-Data` and `RP-Tag` are added) as the AAD. The console strips
/// those two and computes the same AAD, so the set need only be self-consistent. The plaintext's trailing
/// CRLF is [X], as in .NET.
pub fn init2(is_ps5: bool, addressing: &Addressing, envelope: &Envelope, verify_key: &[u8; 16]) -> Vec<u8> {
    let request = Request::get(http::path(is_ps5, "init2"))
        .version(INIT_HTTP_VERSION)
        .header("Host", addressing.host_header.as_str())
        .header("User-Agent", "remoteplay Windows")
        .header("Connection", "close");
    let aad = header_block(&request.serialize()).to_vec();
    let plaintext = format!("{HEADER_VERIFY_KEY}: {}\r\n", base64::encode(verify_key));
    let sealed = envelope.seal(plaintext.as_bytes(), &aad, 0);
    with_envelope(request, &sealed).serialize()
}

fn with_envelope(request: Request, sealed: &[u8]) -> Request {
    let (data, tag) = sealed.split_at(sealed.len() - GCM_TAG_LENGTH);
    request.header("RP-Data", base64::encode(data)).header("RP-Tag", base64::encode(tag))
}

/// The ctrl envelope's plaintext: v1's ctrl field set as a CRLF header block, the binary values base64'd
/// and not field-encrypted (the envelope replaces v1's per-field CFB), in the order decrypted from our
/// captures [W]. `RP-PadProcNo 3` and `RP-ReqMoreInfo 4097` are the captured values; their meaning is [X].
pub fn ctrl_plaintext(is_ps5: bool, connection_path: i32, values: &CtrlFields<'_>) -> String {
    let mut block = String::new();
    let mut field = |name: &str, value: String| block.push_str(&format!("{name}: {value}\r\n"));
    field("RP-Auth", base64::encode(&fields::auth_plaintext(values.registration_key)));
    field("RP-Version", http::version(is_ps5).to_owned());
    field("RP-Did", base64::encode(&fields::did_plaintext(values.device_id)));
    field("RP-ControllerType", "0".into());
    field("RP-ClientType", "11".into());
    field("RP-OSType", base64::encode(&fields::os_type_plaintext(values.os_major, values.os_minor)));
    field("RP-ConPath", connection_path.to_string());
    field("RP-StartBitrate", base64::encode(&fields::int32le_plaintext(values.start_bitrate_kbps)));
    field("RP-StreamingType", base64::encode(&fields::int32le_plaintext(values.streaming_type)));
    field("RP-PadProcNo", "3".into());
    field("RP-SupportCmd", SUPPORT_CMD.into());
    field("RP-ReqMoreInfo", "4097".into());
    block
}

/// v2 `/sess/ctrl` (§4): [`ctrl_plaintext`] sealed as one envelope at counter 0 with an empty AAD, in
/// `RP-Data`/`RP-Tag` on a plain GET.
pub fn ctrl(is_ps5: bool, addressing: &Addressing, envelope: &Envelope, values: &CtrlFields<'_>) -> Vec<u8> {
    let plaintext = ctrl_plaintext(is_ps5, addressing.connection_path as i32, values);
    let sealed = envelope.seal(plaintext.as_bytes(), b"", 0);
    let request = Request::get(http::path(is_ps5, "ctrl"))
        .header("Host", addressing.host_header.as_str())
        .header("User-Agent", "remoteplay Windows")
        .header("Connection", "keep-alive");
    with_envelope(request, &sealed).serialize()
}

/// Why a v2 `/sess` step failed.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Error {
    Refused {
        status: u16,
        reason: Option<String>,
    },
    /// `/sess/init` refused with `0x80108d6c`: the console does not share our token. A client retries as
    /// v1 (§3); the pairing's token needs re-pairing to recover.
    TokenDesync,
    /// No `RP-Pubkey` or `RP-Hmac`, or not base64, or a key shorter than a point.
    NoPublicKey,
    /// The console's `RP-Hmac` did not verify under our `K16`: a wrong token, or a forged reply.
    BadHmac,
    /// The console's point did not give a control key, or the constants are absent.
    NoKey,
    /// `RP-Nonce`, for the launch spec's cipher, was absent or malformed (as for v1).
    NoNonce,
    NoTables,
    /// The ctrl reply carried no `RP-Data`/`RP-Tag`, or they did not open.
    Envelope,
}

impl From<InitError> for Error {
    fn from(e: InitError) -> Self {
        match e {
            InitError::Refused { status, reason } => Error::Refused { status, reason },
            InitError::NoNonce => Error::NoNonce,
            InitError::NoTables => Error::NoTables,
        }
    }
}

/// What a v2 `/sess/init` reply gives a client.
#[derive(Debug)]
pub struct Opened {
    pub envelope: Envelope,
    /// The launch spec's cipher: v1's control KDF over `RP-Nonce` and the companion, unchanged (§5).
    pub launch_spec_field: ControlField,
}

/// The console's `RP-Pubkey`, authenticated by its `RP-Hmac` under our `K16` (checked in constant time
/// before it is used), then the control ECDH and the launch spec's v1 field crypto. `RP-DevACha` is not
/// answered (§12).
pub fn open_init(
    is_ps5: bool,
    reply: &Response<'_>,
    companion: &[u8; 16],
    k16: &[u8; 16],
    ecdh: &dyn crate::crypto::ecdh::Ecdh,
    control_private_key: &[u8],
) -> Result<Opened, Error> {
    if !reply.is_success() {
        let reason = reply.header("RP-Application-Reason").map(|r| String::from_utf8_lossy(r).into_owned());
        if reason.as_deref().is_some_and(|r| r.to_ascii_lowercase().contains(v2::TOKEN_DESYNC_REASON)) {
            return Err(Error::TokenDesync);
        }
        return Err(Error::Refused { status: reply.status, reason });
    }
    let decoded = |name| reply.header(name).and_then(base64::decode);
    let (Some(public_key), Some(their_hmac)) = (decoded("RP-Pubkey"), decoded("RP-Hmac")) else {
        return Err(Error::NoPublicKey);
    };
    let expected = v2::rp_hmac(k16, &public_key).ok_or(Error::NoPublicKey)?;
    if their_hmac.len() != expected.len()
        || expected.iter().zip(&their_hmac).fold(0u8, |acc, (a, b)| acc | (a ^ b)) != 0
    {
        return Err(Error::BadHmac);
    }
    let envelope = Envelope::establish(ecdh, control_private_key, &public_key, k16, v2::Role::Client)
        .ok_or(Error::NoKey)?;
    let launch_spec_field = open_v1_init(is_ps5, reply, companion)?;
    Ok(Opened { envelope, launch_spec_field })
}

/// Checks a v2 init2 or ctrl reply's status.
pub fn check_status(reply: &Response<'_>) -> Result<(), Error> {
    if reply.is_success() {
        return Ok(());
    }
    let reason = reply.header("RP-Application-Reason").map(|r| String::from_utf8_lossy(r).into_owned());
    Err(Error::Refused { status: reply.status, reason })
}

/// The ctrl reply's envelope (counter 0, empty AAD) opened: `RP-Prohibit`, `RP-Device`, `RP-Server-*` and
/// the rest as a header block [W].
pub fn open_ctrl(reply: &Response<'_>, envelope: &Envelope) -> Result<Vec<u8>, Error> {
    check_status(reply)?;
    let decoded = |name| reply.header(name).and_then(base64::decode);
    let (Some(data), Some(tag)) = (decoded("RP-Data"), decoded("RP-Tag")) else {
        return Err(Error::Envelope);
    };
    envelope.open(&[data, tag].concat(), b"", 0).ok_or(Error::Envelope)
}

#[cfg(all(test, feature = "interop-constants"))]
mod tests {
    use super::*;
    use crate::crypto::ecdh::{Ecdh, RustCryptoEcdh};
    use crate::halyard::v2::Role;
    use crate::sess::requests::ConnectionPath;

    #[test]
    fn the_aad_is_the_header_lines() {
        let r = Request::get("/x").version(INIT_HTTP_VERSION).header("Host", "h").serialize();
        assert_eq!(r, b"GET /x HTTP/1.2\r\nHost: h\r\nContent-Length: 0\r\n\r\n");
        assert_eq!(header_block(&r), b"Host: h\r\nContent-Length: 0\r\n");
    }

    #[test]
    fn init2_opens_on_the_consoles_side_with_the_aad_it_computes() {
        let z = [0x21u8; 66];
        let k16 = [5u8; 16];
        let client = Envelope::from_secret(&z, &k16, Role::Client).unwrap();
        let console = Envelope::from_secret(&z, &k16, Role::Console).unwrap();
        let addressing = Addressing::new([192, 0, 2, 104], 9295, ConnectionPath::Local);
        let wire = init2(true, &addressing, &client, &[0x77; 16]);
        let text = String::from_utf8(wire.clone()).unwrap();
        assert!(text.starts_with("GET /sie/ps5/rp/sess/init2 HTTP/1.2\r\n"));

        // The console's view: the header lines without RP-Data and RP-Tag are the AAD.
        let head = header_block(&wire);
        let lines: Vec<&str> = std::str::from_utf8(head).unwrap().split_inclusive("\r\n").collect();
        let aad: String =
            lines.iter().filter(|l| !l.starts_with("RP-Data") && !l.starts_with("RP-Tag")).copied().collect();
        let value = |name: &str| {
            let line = lines.iter().find(|l| l.starts_with(name)).unwrap();
            base64::decode(line[name.len() + 2..].trim_end().as_bytes()).unwrap()
        };
        let sealed = [value("RP-Data"), value("RP-Tag")].concat();
        let plain = console.open(&sealed, aad.as_bytes(), 0).unwrap();
        assert_eq!(plain, format!("RP-VerifyKey: {}\r\n", base64::encode(&[0x77; 16])).into_bytes());
    }

    #[test]
    fn init_replies_are_authenticated_before_use() {
        let mut n = 3u8;
        let mut fill = |b: &mut [u8]| {
            b.iter_mut().for_each(|x| {
                n = n.wrapping_mul(29).wrapping_add(7);
                *x = n;
            })
        };
        let (client_priv, _) = RustCryptoEcdh.generate(v2::CONTROL_CURVE, &mut fill).unwrap();
        let (_, console_pub) = RustCryptoEcdh.generate(v2::CONTROL_CURVE, &mut fill).unwrap();
        let k16 = [9u8; 16];
        let reply = |hmac: &[u8]| {
            format!(
                "HTTP/1.1 200 OK\r\nRP-Nonce: {}\r\nRP-Pubkey: {}\r\nRP-Hmac: {}\r\n\r\n",
                base64::encode(&[1; 16]),
                base64::encode(&console_pub),
                base64::encode(hmac)
            )
        };
        let good = reply(&v2::rp_hmac(&k16, &console_pub).unwrap());
        let r = Response::parse(good.as_bytes()).unwrap();
        assert!(open_init(true, &r, &[2; 16], &k16, &RustCryptoEcdh, &client_priv).is_ok());
        let bad = reply(&v2::rp_hmac(&[8; 16], &console_pub).unwrap());
        let r = Response::parse(bad.as_bytes()).unwrap();
        assert_eq!(
            open_init(true, &r, &[2; 16], &k16, &RustCryptoEcdh, &client_priv).err(),
            Some(Error::BadHmac)
        );
        let desync = b"HTTP/1.1 403 Forbidden\r\nRP-Application-Reason: 80108D6C\r\n\r\n";
        let r = Response::parse(desync).unwrap();
        assert_eq!(
            open_init(true, &r, &[2; 16], &k16, &RustCryptoEcdh, &client_priv).err(),
            Some(Error::TokenDesync)
        );
    }
}
