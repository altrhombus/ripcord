//! rendezvous-control.kat: the /sess/init and /sess/ctrl requests the rendezvous route sends. Ported
//! from `LabRendezvousVectors.cs`, which runs the .NET session against a capturing control channel;
//! here the engine's own request builders produce them, from a /sess/init reply carrying a derived nonce.
//!
//! The inputs are synthetic, from their own derived stream. The one input that is not derived is the OS
//! version the session reports, which .NET reads from the host; it is written into each case so a runner
//! encrypts the same `RP-OSType`.

use ripcord_proto::base64;
use ripcord_proto::sess::{http, requests};

use super::{DerivedBytes, Kat, VectorFile, hex};

const DOMAIN: &str = "ripcord-vectors/rendezvous-control/v1";
/// RFC 5737 TEST-NET-1: the paired host, which on this route names the Host header.
const CONSOLE_HOST: [u8; 4] = [192, 0, 2, 44];
/// The rendezvous route's control port.
const CONTROL_PORT: u16 = 9303;
const BITRATE: i32 = 15000;

pub(super) fn rendezvous_control(os_version: (i32, i32)) -> Result<VectorFile, String> {
    let mut k = Kat::new();
    k.line("# ripcord rendezvous-route control-plane requests (/sess/init, /sess/ctrl over UDP 9303)");
    k.generated_by();
    k.line("# from HalyardStreamingSession.ConnectAsync with ConnectionPath = Rendezvous. DO NOT EDIT - regenerate.");
    k.line("#");
    k.line(
        "# case <ps5|ps4> <host> <registkeyHex> <companionHex> <deviceIdHex> <nonceHex> <osMajor> <osMinor> <bitrate>",
    );
    k.line("# init <hex of the whole request>");
    k.line("# ctrl <hex of the whole request>");
    k.line("version 1");
    k.blank();

    let host = CONSOLE_HOST.map(|b| b.to_string()).join(".");
    let addressing =
        requests::Addressing::new(CONSOLE_HOST, CONTROL_PORT, requests::ConnectionPath::Rendezvous);
    let mut s = DerivedBytes::new(DOMAIN);
    let mut cases = 0;
    for is_ps5 in [true, false] {
        // An 8-character hex registration key, as every real one is.
        let registration_key = hex(&s.next(4)).into_bytes();
        let companion = s.next16();
        let device_id = s.next(16);
        let nonce = s.next16();

        let init = requests::init(is_ps5, &addressing, &registration_key);
        let reply =
            format!("HTTP/1.1 200 OK\r\nRP-Nonce: {}\r\nContent-Length: 0\r\n\r\n", base64::encode(&nonce));
        let reply =
            http::Response::parse(reply.as_bytes()).ok_or("the canned /sess/init reply did not parse")?;
        let field = requests::open_init(is_ps5, &reply, &companion)
            .map_err(|e| format!("/sess/init refused: {e:?}"))?;
        let values = requests::CtrlFields {
            registration_key: &registration_key,
            device_id: &device_id,
            os_major: os_version.0,
            os_minor: os_version.1,
            start_bitrate_kbps: BITRATE,
            streaming_type: 0,
        };
        let ctrl = requests::ctrl(is_ps5, &addressing, &field, &values);

        k.line(format!(
            "case {} {host} {} {} {} {} {} {} {BITRATE}",
            if is_ps5 { "ps5" } else { "ps4" },
            hex(&registration_key),
            hex(&companion),
            hex(&device_id),
            hex(&nonce),
            os_version.0,
            os_version.1
        ));
        k.line(format!("init {}", hex(&init)));
        k.line(format!("ctrl {}", hex(&ctrl)));
        k.blank();
        cases += 1;
    }
    Ok(k.finish("rendezvous-control.kat", format!("  cases={cases}")))
}
