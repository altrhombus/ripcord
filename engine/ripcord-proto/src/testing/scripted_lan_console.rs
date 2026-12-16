//! A console on the LAN, scripted end to end: the arm probe, /sess/init and /sess/ctrl over TCP, the
//! binary control channel (SESSION_ID, the sign-in gate), senkusha, and the stream's Takion through key
//! agreement, STREAM_INFO and sealed A/V. The C core has no counterpart: its connect sequence owns its
//! sockets, so it cannot be tested without a console.
//!
//! It answers; it originates only through [`ScriptedLanConsole::video_keyframe`] and
//! [`ScriptedLanConsole::disconnect`]. The crypto is the real crypto, with the console's side of every
//! derivation computed from what the client sent, so a client that gets a key wrong fails here as it
//! would against hardware.
//!
//! With [`ScriptedLanConsole::v2`] it plays a v2 console (`docs/protocol/ps5-v2-control-plane.md`): the v2
//! `/sess/init` (checking the client's `RP-Hmac`, answering with its own key and `RP-Hmac`), `/sess/init2`
//! (opening the `RP-VerifyKey` under the AAD it computes itself), the enveloped `/sess/ctrl`, then RPCS on
//! that connection; the stream in the v2 layout, and the client's loss reports and input verified where a
//! v2 console reads them. What a real v2 console does beyond our captures is [X], and this one does the
//! least that lets a session run.

use crate::crypto::ecdh::{self, Ecdh, RustCryptoEcdh};
use crate::halyard::control::ControlField;
use crate::halyard::rpcs;
use crate::halyard::v2::{self as halyard_v2, Envelope, Role};
use crate::halyard::{VERSION_SELECTOR_PS4, VERSION_SELECTOR_PS5};
use crate::sess::{ctrl, fields};
use crate::stream::header::{self, StreamHeader};
use crate::stream::key_schedule::{self, DIRECTION_CLIENT_TO_SERVER, DIRECTION_SERVER_TO_CLIENT};
use crate::stream::layout::PacketLayout;
use crate::stream::packet_crypto::PacketCrypto;
use crate::takion::chunks::{self, CHANNEL_SESSION, CHANNEL_STREAM_INFO, Header};
use crate::takion::control::{self as tc, SessionReply};
use crate::takion::negotiator::{self, curve_for_version};
use crate::takion::sealer::Sealer;

pub const NONCE: [u8; 16] = [0x5a; 16];
pub const COMPANION: [u8; 16] = [0x3c; 16];
/// The registration key the console hands out on /sess/rgst.
pub const REGISTRATION_KEY: [u8; 8] = [0xab; 8];
pub const WIDTH: u32 = 1280;
pub const HEIGHT: u32 = 720;
pub const SPS_PPS: [u8; 7] = [0x00, 0x00, 0x00, 0x01, 0x67, 0xaa, 0xbb];

/// What the TCP side does next.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Tcp {
    Data(Vec<u8>),
    Close,
}

/// A console's side of one Takion association.
#[derive(Default)]
struct TakionPeer {
    tag: u32,
    client_tag: u32,
    next_tsn: u32,
    sealer: Option<Sealer>,
    /// A message still arriving: continuations follow its first chunk.
    partial: Option<Vec<u8>>,
}

impl TakionPeer {
    fn new(tag: u32) -> Self {
        Self { tag, next_tsn: tag ^ 0x5555, ..Default::default() }
    }

    fn packet(&mut self, chunk: &[u8]) -> Vec<u8> {
        let mut p = Header::control(self.client_tag).build(chunk);
        if let Some(s) = self.sealer.as_mut() {
            s.seal_control(&mut p);
        }
        p
    }

    fn data(&mut self, channel: u16, payload: &[u8]) -> Vec<u8> {
        let tsn = self.next_tsn;
        self.next_tsn = self.next_tsn.wrapping_add(1);
        let chunk = chunks::build_data_first(tsn, channel, true, payload).unwrap();
        self.packet(&chunk)
    }

    /// The handshake and SACKs; a complete DATA message comes back for the caller to answer.
    fn on(&mut self, d: &[u8], out: &mut Vec<Vec<u8>>) -> Option<Vec<u8>> {
        let (_, chunk) = Header::parse(d)?;
        match chunks::chunk_type(chunk)? {
            chunks::CHUNK_INIT => {
                self.client_tag = chunks::parse_init(chunk)?;
                let ack = chunks::build_init_ack(self.tag, self.next_tsn, &[7; chunks::COOKIE_SIZE]);
                out.push(Header::control(self.client_tag).build(&ack));
                None
            }
            chunks::CHUNK_COOKIE_ECHO => {
                out.push(Header::control(self.client_tag).build(&chunks::build_cookie_ack()));
                None
            }
            chunks::CHUNK_DATA => {
                // First or continuation is the receiver's own state, never a guess from the bytes.
                let data = match self.partial {
                    Some(_) => chunks::parse_data_continuation(chunk)?,
                    None => chunks::parse_data_first(chunk)?,
                };
                let sack = chunks::build_sack(data.tsn, chunks::INIT_A_RWND);
                out.push(self.packet(&sack));
                let mut message = self.partial.take().unwrap_or_default();
                message.extend_from_slice(data.payload);
                if data.ending {
                    Some(message)
                } else {
                    self.partial = Some(message);
                    None
                }
            }
            _ => None,
        }
    }
}

pub struct ScriptedLanConsole {
    pub is_ps5: bool,
    /// Ask for a passcode after /sess/ctrl, and accept only this one.
    pub passcode: Option<String>,
    /// Send SESSION_ID (after the gate, if there is one).
    pub send_session_id: bool,
    /// The protocol version the stream agrees to.
    pub stream_version: u32,
    /// Refuse the stream's SESSION_REQUEST with a DISCONNECT carrying this reason.
    pub refuse_with: Option<&'static str>,
    /// Answer senkusha's echo and MTU probes: echo pings while in echo or client-MTU mode, and send the
    /// downstream MTU datagrams asked for.
    pub answer_probes: bool,
    echo_mode: bool,
    client_mtu_mode: bool,
    /// Every probe command, as (command, id, mtuReq, num-or-state).
    pub probe_commands: Vec<(u32, u32, u32, u32)>,
    pub pings_echoed: u32,
    /// The control echo probe decrypted to its four zero bytes.
    pub echo_probe_read: bool,
    /// The PIN /sess/rgst is answered under: the console's side of the registration derivation, so a
    /// client with another PIN decrypts noise, as on hardware.
    pub regist_pin: u32,
    /// Refuse /sess/rgst with this RP-Application-Reason instead.
    pub regist_refuse: Option<&'static str>,
    /// /sess/rgst carried the v2 `RP-Hmac`: whether it verified under [`Self::v2_token`] and the PIN. A v2
    /// console that verifies it answers `RP-SupportGcm` (§1).
    pub regist_hmac_ok: Option<bool>,

    tcp_buf: Vec<u8>,
    field: Option<ControlField>,
    console_counter: u64,
    client_counter: u64,
    pub requests: Vec<String>,
    pub login_attempts: u32,
    pub rest_requested: bool,

    senkusha: TakionPeer,
    stream: TakionPeer,
    av: Option<(PacketCrypto, u32)>,
    frame: u16,
    pub arm_probes: u32,
    pub senkusha_messages: u32,
    pub stream_messages: Vec<u32>,
    pub input_packets: u32,
    pub loss_reports: u32,
    pub stream_info_acks: u32,
    pub heartbeats: u32,
    pub idr_requests: u32,
    pub disconnect_received: bool,
    /// Senkusha said goodbye: on the rendezvous route the next association on the socket is the stream.
    pub senkusha_done: bool,
    pub handshake_key: Option<[u8; 16]>,

    /// Play a v2 console.
    pub v2: bool,
    /// The token this console holds: `K16_reg` until a session rolls it.
    pub v2_token: [u8; 16],
    /// Refuse the v2 `/sess/init` as a console that does not share the token does (`0x80108d6c`).
    pub v2_refuse_token: bool,
    /// The client's `RP-Hmac` on `/sess/init` verified under [`Self::v2_token`].
    pub v2_client_hmac_ok: bool,
    /// What `/sess/init2` delivered, opened under the AAD this console computed.
    pub v2_verify_key: Option<[u8; 16]>,
    /// The `/sess/ctrl` envelope's plaintext.
    pub v2_ctrl_plaintext: Option<String>,
    /// Every RPCS command the client sent, in order.
    pub rpcs_commands: Vec<u16>,
    /// SESSION_REQUEST's field 7, as received.
    pub session_request_id: Option<Vec<u8>>,
    /// Client-to-console loss reports and input that verified at this layout's offsets, and that did not.
    pub stream_packets_verified: u32,
    pub stream_packets_failed: u32,
    v2_envelope: Option<Envelope>,
    rpcs: Option<rpcs::Channel>,
    c2s: Option<PacketCrypto>,
}

impl ScriptedLanConsole {
    pub fn new(is_ps5: bool) -> Self {
        Self {
            is_ps5,
            passcode: None,
            send_session_id: true,
            stream_version: negotiator::CLIENT_VERSION,
            refuse_with: None,
            answer_probes: true,
            echo_mode: false,
            client_mtu_mode: false,
            probe_commands: Vec::new(),
            pings_echoed: 0,
            echo_probe_read: false,
            regist_pin: 12_345_678,
            regist_hmac_ok: None,
            regist_refuse: None,
            tcp_buf: Vec::new(),
            field: None,
            console_counter: fields::COUNTER_CONSOLE_START,
            client_counter: fields::login_pin_counter(is_ps5),
            requests: Vec::new(),
            login_attempts: 0,
            rest_requested: false,
            senkusha: TakionPeer::new(0x5e7c_0001),
            stream: TakionPeer::new(0x57ea_0002),
            av: None,
            frame: 0,
            arm_probes: 0,
            senkusha_messages: 0,
            stream_messages: Vec::new(),
            input_packets: 0,
            loss_reports: 0,
            stream_info_acks: 0,
            heartbeats: 0,
            idr_requests: 0,
            disconnect_received: false,
            senkusha_done: false,
            handshake_key: None,
            v2: false,
            v2_token: halyard_v2::registration_auth_key().copied().unwrap_or([0; 16]),
            v2_refuse_token: false,
            v2_client_hmac_ok: false,
            v2_verify_key: None,
            v2_ctrl_plaintext: None,
            rpcs_commands: Vec::new(),
            session_request_id: None,
            stream_packets_verified: 0,
            stream_packets_failed: 0,
            v2_envelope: None,
            rpcs: None,
            c2s: None,
        }
    }

    /// A v2 console: the v2 control plane, and a stream that agrees to version 20 (§6).
    pub fn new_v2() -> Self {
        Self { v2: true, stream_version: crate::takion::negotiator::V2_CLIENT_VERSION, ..Self::new(true) }
    }

    fn selector(&self) -> i32 {
        if self.is_ps5 { VERSION_SELECTOR_PS5 } else { VERSION_SELECTOR_PS4 }
    }

    /// A console-originated control frame, its payload encrypted at the console's next counter.
    fn frame(&mut self, kind: u16, plaintext: &[u8]) -> Vec<u8> {
        let mut payload = plaintext.to_vec();
        if !payload.is_empty()
            && let Some(f) = &self.field
        {
            f.encrypt(self.console_counter, &mut payload);
            self.console_counter += 1;
        }
        ctrl::build(kind, &payload)
    }

    /// The control-field crypto without the TCP side, for the rendezvous route, where /sess runs over
    /// the 9303 association and the rig answers it with the datagram console.
    pub fn use_nonce(&mut self) {
        self.field = ControlField::new(&NONCE, &COMPANION, 2, self.selector());
    }

    /// A new TCP connection: nothing buffered.
    pub fn tcp_open(&mut self) {
        self.tcp_buf.clear();
    }

    pub fn on_tcp(&mut self, data: &[u8]) -> Vec<Tcp> {
        // A v2 console still answers a v1 /sess/init (no RP-Pubkey) as v1, as a client that falls back
        // after a refused token, or that never asked for v2, needs (§1, §3).
        if self.v2 && self.rpcs.is_none() {
            let pending = [&self.tcp_buf[..], data].concat();
            if let Some(end) = pending.windows(4).position(|w| w == b"\r\n\r\n") {
                let head = String::from_utf8_lossy(&pending[..end]);
                if head.contains("/sess/init ") && !head.contains("RP-Pubkey") {
                    self.v2 = false;
                    self.stream_version = crate::takion::negotiator::CLIENT_VERSION;
                }
            }
        }
        if self.v2 {
            return self.on_tcp_v2(data);
        }
        self.tcp_buf.extend_from_slice(data);
        let mut out = Vec::new();
        if self.field.is_none() || !self.requests.iter().any(|r| r.contains("/sess/ctrl")) {
            let Some(end) = self.tcp_buf.windows(4).position(|w| w == b"\r\n\r\n") else { return out };
            if let Some(reply) = self.answer_regist(end) {
                out.push(Tcp::Data(reply));
                out.push(Tcp::Close);
                return out;
            }
            if self.tcp_buf.starts_with(b"POST") {
                return out; // a registration body still arriving
            }
            let text = String::from_utf8_lossy(&self.tcp_buf[..end]).into_owned();
            self.tcp_buf.drain(..end + 4);
            self.requests.push(text.clone());
            if text.contains("/sess/init") {
                let nonce = crate::base64::encode(&NONCE);
                out.push(Tcp::Data(
                    format!("HTTP/1.1 200 OK\r\nRP-Nonce: {nonce}\r\nContent-Length: 0\r\n\r\n").into_bytes(),
                ));
                out.push(Tcp::Close);
                self.field = ControlField::new(&NONCE, &COMPANION, 2, self.selector());
                return out;
            }
            let mut reply = b"HTTP/1.1 200 OK\r\nRP-Version: 1.0\r\nContent-Length: 0\r\n\r\n".to_vec();
            // The first frame rides in the same read as the response, as on hardware.
            if self.passcode.is_some() {
                reply.extend(self.frame(ctrl::LOGIN_PROMPT, &[]));
            } else if self.send_session_id {
                reply.extend(self.frame(ctrl::SESSION_ID, b"session-4321"));
            }
            out.push(Tcp::Data(reply));
            return out;
        }
        // The binary channel.
        while let Some((kind, payload, used)) = ctrl::parse(&self.tcp_buf).map(|(k, p, u)| (k, p.to_vec(), u))
        {
            self.tcp_buf.drain(..used);
            match kind {
                ctrl::LOGIN_SUBMIT => {
                    self.login_attempts += 1;
                    let counter = self.client_counter;
                    self.client_counter += 1;
                    let accepted = self.passcode.as_ref().is_some_and(|pin| {
                        ctrl::login_submit_payload(self.field.as_ref().unwrap(), counter, pin).as_deref()
                            == Some(&payload[..])
                    });
                    let verdict = if accepted { ctrl::LOGIN_ACCEPTED } else { ctrl::LOGIN_REJECTED };
                    let mut reply = self.frame(ctrl::LOGIN, &[verdict]);
                    if accepted && self.send_session_id {
                        reply.extend(self.frame(ctrl::SESSION_ID, b"session-4321"));
                    }
                    out.push(Tcp::Data(reply));
                }
                ctrl::REST_MODE => self.rest_requested = true,
                ctrl::ECHO_PROBE => {
                    // Read at the client's next counter, as a real console reads it; answered either way.
                    let mut probe = payload.clone();
                    if let Some(f) = &self.field {
                        f.decrypt(self.client_counter, &mut probe);
                    }
                    self.client_counter += 1;
                    self.echo_probe_read = probe == [0; 4];
                    out.push(Tcp::Data(self.frame(ctrl::ECHO_PROBE_ACK, &[0; 4])));
                }
                _ => {}
            }
        }
        out
    }

    /// The v2 control plane: init, init2 and ctrl, each on its own connection, then RPCS.
    fn on_tcp_v2(&mut self, data: &[u8]) -> Vec<Tcp> {
        self.tcp_buf.extend_from_slice(data);
        let mut out = Vec::new();
        if let Some(channel) = self.rpcs.as_mut() {
            channel.on_bytes(&std::mem::take(&mut self.tcp_buf));
            let mut reply = Vec::new();
            while let Ok(Some(m)) = channel.poll_message() {
                self.rpcs_commands.push(m.command);
                if m.command == rpcs::ECHO_REQUEST {
                    reply.extend(channel.seal_message(rpcs::ECHO_REPLY, &rpcs::ECHO_PAYLOAD));
                }
            }
            if !reply.is_empty() {
                out.push(Tcp::Data(reply));
            }
            return out;
        }
        let Some(end) = self.tcp_buf.windows(4).position(|w| w == b"\r\n\r\n") else { return out };
        // A v2 console pairs on the same port: /sess/rgst is answered as a v1 console answers it, with
        // RP-SupportGcm when the request's RP-Hmac verifies. Its body may still be arriving.
        if String::from_utf8_lossy(&self.tcp_buf[..end]).contains("/sess/rgst") {
            if let Some(reply) = self.answer_regist(end) {
                out.push(Tcp::Data(reply));
                out.push(Tcp::Close);
            }
            return out;
        }
        let text = String::from_utf8_lossy(&self.tcp_buf[..end + 4]).into_owned();
        self.tcp_buf.drain(..end + 4);
        self.requests.push(text.clone());
        let header = |name: &str| {
            text.split("\r\n").find_map(|l| {
                let (n, v) = l.split_once(':')?;
                n.trim().eq_ignore_ascii_case(name).then(|| v.trim().to_owned())
            })
        };
        let b64 = |v: Option<String>| v.and_then(|v| crate::base64::decode(v.as_bytes()));
        let sealed =
            || -> Option<Vec<u8>> { Some([b64(header("RP-Data"))?, b64(header("RP-Tag"))?].concat()) };

        if text.contains("/sess/init2") {
            // The AAD this console computes: the header lines without RP-Data and RP-Tag (§4).
            let head = &text[text.find("\r\n").map_or(0, |i| i + 2)..text.len() - 2];
            let aad: String = head
                .split_inclusive("\r\n")
                .filter(|l| !l.starts_with("RP-Data") && !l.starts_with("RP-Tag"))
                .collect();
            let opened =
                self.v2_envelope.as_ref().zip(sealed()).and_then(|(e, s)| e.open(&s, aad.as_bytes(), 0));
            let key = opened
                .and_then(|p| String::from_utf8(p).ok())
                .and_then(|p| p.strip_prefix("RP-VerifyKey: ").map(|k| k.trim_end().to_owned()))
                .and_then(|k| crate::base64::decode(k.as_bytes()))
                .and_then(|k| <[u8; 16]>::try_from(k).ok());
            self.v2_verify_key = key;
            let status = if key.is_some() { "200 OK" } else { "403 Forbidden" };
            out.push(Tcp::Data(format!("HTTP/1.1 {status}\r\nContent-Length: 0\r\n\r\n").into_bytes()));
            out.push(Tcp::Close);
        } else if text.contains("/sess/init") {
            if self.v2_refuse_token {
                out.push(Tcp::Data(
                    b"HTTP/1.1 403 Forbidden\r\nRP-Application-Reason: 80108d6c\r\nContent-Length: 0\r\n\r\n"
                        .to_vec(),
                ));
                out.push(Tcp::Close);
                return out;
            }
            let client_public = b64(header("RP-Pubkey")).unwrap_or_default();
            let k16 = self.v2_token;
            self.v2_client_hmac_ok = halyard_v2::rp_hmac(&k16, &client_public)
                .is_some_and(|mac| b64(header("RP-Hmac")).as_deref() == Some(&mac[..]));
            let mut n = 0x2bu8;
            let mut fill = |b: &mut [u8]| {
                b.iter_mut().for_each(|x| {
                    n = n.wrapping_mul(29).wrapping_add(7);
                    *x = n;
                })
            };
            let (private, public) = RustCryptoEcdh.generate(halyard_v2::CONTROL_CURVE, &mut fill).unwrap();
            self.v2_envelope =
                Envelope::establish(&RustCryptoEcdh, &private, &client_public, &k16, Role::Console);
            self.field = ControlField::new(&NONCE, &COMPANION, 2, self.selector());
            let mac = halyard_v2::rp_hmac(&k16, &public).unwrap();
            out.push(Tcp::Data(
                format!(
                    "HTTP/1.1 200 OK\r\nRP-Nonce: {}\r\nRP-Pubkey: {}\r\nRP-Hmac: {}\r\nContent-Length: 0\r\n\r\n",
                    crate::base64::encode(&NONCE),
                    crate::base64::encode(&public),
                    crate::base64::encode(&mac)
                )
                .into_bytes(),
            ));
            out.push(Tcp::Close);
        } else if text.contains("/sess/ctrl") {
            let Some(envelope) = self.v2_envelope.clone() else { return out };
            let opened = sealed().and_then(|s| envelope.open(&s, b"", 0));
            self.v2_ctrl_plaintext = opened.map(|p| String::from_utf8_lossy(&p).into_owned());
            if self.v2_ctrl_plaintext.is_none() {
                out.push(Tcp::Data(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n".to_vec()));
                return out;
            }
            // Synthetic values in the header names a v2 console answers with [W].
            let answer = envelope.seal(b"RP-Prohibit: 0\r\nRP-Server-Type: 1\r\n", b"", 0);
            let (data, tag) = answer.split_at(answer.len() - halyard_v2::GCM_TAG_LENGTH);
            let mut reply = format!(
                "HTTP/1.1 200 OK\r\nRP-Data: {}\r\nRP-Tag: {}\r\nContent-Length: 0\r\n\r\n",
                crate::base64::encode(data),
                crate::base64::encode(tag)
            )
            .into_bytes();
            // RPCS continues the counter on this connection; the first frame rides with the response.
            let mut channel = rpcs::Channel::new(envelope);
            if self.send_session_id {
                reply.extend(channel.seal_message(rpcs::SESSION_ID, b"InvalidSessionId"));
            }
            self.rpcs = Some(channel);
            out.push(Tcp::Data(reply));
        }
        out
    }

    /// The console hanging up on RPCS.
    pub fn rpcs_teardown(&mut self) -> Option<Vec<u8>> {
        Some(self.rpcs.as_mut()?.seal_message(rpcs::TEARDOWN, &[]))
    }

    /// /sess/rgst, once its whole body has arrived: the console's half of the PIN route. The material comes
    /// back out of the context, the field is derived under [`Self::regist_pin`], and a pairing record for
    /// this console's registration key and companion goes back under it.
    fn answer_regist(&mut self, header_end: usize) -> Option<Vec<u8>> {
        use crate::halyard::registration;
        let head = String::from_utf8_lossy(&self.tcp_buf[..header_end]).into_owned();
        if !head.contains("/sess/rgst") {
            return None;
        }
        let length: usize = head
            .lines()
            .find_map(|l| l.strip_prefix("Content-Length:"))
            .and_then(|v| v.trim().parse().ok())
            .unwrap_or(0);
        let body_start = header_end + 4;
        if self.tcp_buf.len() < body_start + length {
            return None;
        }
        let body = self.tcp_buf[body_start..body_start + length].to_vec();
        self.tcp_buf.clear();
        self.regist_hmac_ok = head.lines().find_map(|l| l.strip_prefix("RP-Hmac:")).map(|v| {
            let expected = halyard_v2::registration_hmac(&self.v2_token, self.regist_pin);
            v.trim() == crate::base64::encode(&expected)
        });
        let supports_gcm = self.v2 && self.regist_hmac_ok == Some(true);
        self.requests.push(head);
        if let Some(reason) = self.regist_refuse {
            return Some(
                format!(
                    "HTTP/1.1 403 Forbidden\r\nRP-Application-Reason: {reason}\r\nContent-Length: 0\r\n\r\n"
                )
                .into_bytes(),
            );
        }
        let context = &body[..registration::CONTEXT_LENGTH.min(body.len())];
        let wrapped = registration::gather(context)?;
        let material = registration::unwrap_material(self.is_ps5, &wrapped, context)?;
        let field = registration::field(self.is_ps5, context, self.regist_pin, &material)?;
        let family = if self.is_ps5 { "PS5" } else { "PS4" };
        let hex = |b: &[u8]| b.iter().map(|x| format!("{x:02x}")).collect::<String>();
        let mut record = format!(
            "AP-Ssid: scripted\r\n{family}-RegistKey: {}\r\nRP-KeyType: 2\r\nRP-Key: {}\r\n",
            hex(&REGISTRATION_KEY),
            hex(&COMPANION)
        )
        .into_bytes();
        field.encrypt(registration::FIELD_COUNTER, &mut record);
        // The header's value is [X]; its presence is what a client reads.
        let gcm = if supports_gcm { "RP-SupportGcm: 1\r\n" } else { "" };
        let mut reply =
            format!("HTTP/1.1 200 OK\r\n{gcm}Content-Length: {}\r\n\r\n", record.len()).into_bytes();
        reply.extend(record);
        Some(reply)
    }

    /// A datagram to one of the console's ports; what it sends back.
    pub fn on_udp(&mut self, port: u16, data: &[u8]) -> Vec<Vec<u8>> {
        let mut out = Vec::new();
        match port {
            9295 => {
                if data == crate::discovery::arm_probe(self.is_ps5) {
                    self.arm_probes += 1;
                    out.push(if self.is_ps5 { b"RES3".to_vec() } else { b"RES2".to_vec() });
                }
            }
            9297 => {
                if !crate::takion::connection::is_control(data) {
                    if crate::takion::senkusha::echo_sequence(data).is_some()
                        && self.answer_probes
                        && (self.echo_mode || self.client_mtu_mode)
                    {
                        self.pings_echoed += 1;
                        out.push(data.to_vec());
                    }
                    return out;
                }
                if let Some(message) = self.senkusha.on(data, &mut out) {
                    self.senkusha_messages += 1;
                    match tc::peek_type(&message) {
                        Some(tc::BANDWIDTH_PROBE) => {
                            let Some(probe @ (command, id, mtu, extra)) = tc::parse_bandwidth_probe(&message)
                            else {
                                return out;
                            };
                            self.probe_commands.push(probe);
                            if !self.answer_probes {
                                return out;
                            }
                            match command {
                                tc::PROBE_ECHO_COMMAND => self.echo_mode = extra == 1,
                                tc::PROBE_MTU_COMMAND => {
                                    let size = (mtu as usize)
                                        .saturating_sub(crate::takion::senkusha::IP_UDP_OVERHEAD);
                                    for _ in 0..extra {
                                        let mut d = vec![0x5au8; size.max(1)];
                                        d[0] = 0x02;
                                        out.push(d);
                                    }
                                    let reply = tc::build_mtu_command(id, mtu, extra);
                                    out.push(self.senkusha.data(chunks::CHANNEL_BANDWIDTH, &reply));
                                }
                                tc::PROBE_CLIENT_MTU_COMMAND => {
                                    self.client_mtu_mode = extra == 1;
                                    if extra == 1 {
                                        let reply = tc::build_client_mtu_command(id, mtu, true);
                                        out.push(self.senkusha.data(chunks::CHANNEL_BANDWIDTH, &reply));
                                    }
                                }
                                _ => {}
                            }
                        }
                        Some(tc::PROTOCOL_VERSION_REQUEST) => {
                            out.push(self.senkusha.data(CHANNEL_SESSION, &tc::build_protocol_version_ack(9)))
                        }
                        Some(tc::DISCONNECT) => self.senkusha_done = true,
                        Some(tc::SESSION_REQUEST) => {
                            let reply = SessionReply {
                                server_version: 9,
                                token: 1,
                                encrypted_key_accepted: true,
                                version_accepted: true,
                                session_key: b"",
                                server_version_string: None,
                                ecdh_public_key: None,
                                ecdh_signature: None,
                            }
                            .build();
                            out.push(self.senkusha.data(CHANNEL_SESSION, &reply));
                        }
                        _ => {}
                    }
                }
            }
            9296 => {
                if !crate::takion::connection::is_control(data) {
                    let kind = data.first().map(|b| b & 0x0f);
                    match kind {
                        Some(5) => self.loss_reports += 1,
                        Some(1) | Some(6) => self.input_packets += 1,
                        _ => {}
                    }
                    if self.v2 {
                        self.verify_upstream(kind, data);
                    }
                    return out;
                }
                if let Some(message) = self.stream.on(data, &mut out) {
                    let kind = tc::peek_type(&message).unwrap_or(u32::MAX);
                    self.stream_messages.push(kind);
                    match kind {
                        tc::PROTOCOL_VERSION_REQUEST => {
                            let ack = tc::build_protocol_version_ack(self.stream_version);
                            out.push(self.stream.data(CHANNEL_SESSION, &ack));
                        }
                        tc::SESSION_REQUEST => out.extend(self.answer_session(&message)),
                        tc::STREAM_INFO_ACK => self.stream_info_acks += 1,
                        tc::HEARTBEAT => self.heartbeats += 1,
                        tc::IDR_REQUEST => self.idr_requests += 1,
                        tc::DISCONNECT => self.disconnect_received = true,
                        _ => {}
                    }
                }
            }
            _ => {}
        }
        out
    }

    /// A v2 console reads loss reports and input at the v2 offsets (§8): where the .NET client's v2 path
    /// sent them unsealed. Counted either way.
    fn verify_upstream(&mut self, kind: Option<u8>, data: &[u8]) {
        let Some(c) = self.c2s.as_mut() else { return };
        let l = PacketLayout::V2;
        let read =
            |at: usize| data.get(at..at + 4).map(|b| u64::from(u32::from_be_bytes(b.try_into().unwrap())));
        let ok = match kind {
            Some(5) => {
                data.len() == l.loss_report_length()
                    && read(l.loss_report_keystream_offset_at())
                        .is_some_and(|o| c.verify(o, data, l.loss_report_tag_offset(), true))
            }
            Some(1) | Some(6) => read(l.input_keystream_offset_at())
                .is_some_and(|o| c.verify(o, data, l.input_tag_offset(), false)),
            _ => return,
        };
        if ok {
            self.stream_packets_verified += 1;
        } else {
            self.stream_packets_failed += 1;
        }
    }

    /// The console's half of the key agreement: the handshake key from the decrypted launch spec, its own
    /// key pair on the version's curve, a signed SESSION_REPLY, then sealing on and STREAM_INFO.
    fn answer_session(&mut self, message: &[u8]) -> Vec<Vec<u8>> {
        if let Some(reason) = self.refuse_with {
            return vec![self.stream.data(CHANNEL_SESSION, &tc::build_disconnect(reason.as_bytes()))];
        }
        let request = tc::parse_session_request(message).expect("a SESSION_REQUEST");
        self.session_request_id = request.session_id.map(<[u8]>::to_vec);
        let mut spec = crate::base64::decode(request.launch_spec).expect("a base64 launch spec");
        self.field.as_ref().unwrap().streaminfo_crypt(0, &mut spec);
        let spec = String::from_utf8(spec).expect("the spec decrypts to JSON");
        let key_b64 = spec.split("\"handshakeKey\":\"").nth(1).and_then(|r| r.split('"').next()).unwrap();
        let handshake_key: [u8; 16] = crate::base64::decode(key_b64.as_bytes()).unwrap().try_into().unwrap();
        self.handshake_key = Some(handshake_key);

        let curve = curve_for_version(self.stream_version).unwrap();
        let mut n = 0x11u8;
        let mut fill = |b: &mut [u8]| {
            b.iter_mut().for_each(|x| {
                *x = n;
                n = n.wrapping_mul(29).wrapping_add(7);
            })
        };
        let (private, public) = RustCryptoEcdh.generate(curve, &mut fill).unwrap();
        let signature = ecdh::public_key_signature(&handshake_key, &public);
        let reply = SessionReply {
            server_version: self.stream_version,
            token: 1,
            encrypted_key_accepted: true,
            version_accepted: true,
            session_key: b"",
            server_version_string: None,
            ecdh_public_key: Some(&public),
            ecdh_signature: Some(&signature),
        }
        .build();
        let mut out = vec![self.stream.data(CHANNEL_SESSION, &reply)];

        let shared = RustCryptoEcdh.shared_secret(curve, &private, request.ecdh_public_key.unwrap()).unwrap();
        let keys = key_schedule::derive_direction(&shared, &handshake_key, DIRECTION_SERVER_TO_CLIENT);
        let upstream = key_schedule::derive_direction(&shared, &handshake_key, DIRECTION_CLIENT_TO_SERVER);
        self.c2s = Some(PacketCrypto::new(&upstream.aes_key, &upstream.base_iv));
        self.stream.sealer = Some(Sealer::new(&keys.aes_key, &keys.base_iv));
        self.av = Some((PacketCrypto::new(&keys.aes_key, &keys.base_iv), 0));
        let info = tc::build_stream_info(WIDTH, HEIGHT, &SPS_PPS, &[]);
        out.push(self.stream.data(CHANNEL_STREAM_INFO, &info));
        out
    }

    /// One sealed single-unit IDR frame on the stream port. A frame is delivered when the next begins.
    pub fn video_keyframe(&mut self) -> Option<Vec<u8>> {
        let (crypto, keystream_offset) = self.av.as_mut()?;
        let layout = if self.v2 { PacketLayout::V2 } else { PacketLayout::V1 };
        let h = StreamHeader {
            packet_type: header::TYPE_VIDEO,
            packet_index: self.frame,
            frame_index: self.frame,
            unit_index: 0,
            total_units: 1,
            keystream_offset: *keystream_offset,
            layout,
            ..Default::default()
        };
        let mut p = h.build_with()?;
        p.extend_from_slice(&[0, 0, 0]);
        p.extend_from_slice(&[0, 0]);
        p.extend_from_slice(&[0x00, 0x00, 0x00, 0x01, 0x65, 0xde, 0xad]);
        let offset = h.payload_offset();
        crypto.crypt_payload(u64::from(*keystream_offset), &mut p[offset..]);
        crypto.seal(u64::from(*keystream_offset), &mut p, layout.av_tag_offset(), false);
        *keystream_offset += p.len().next_multiple_of(16) as u32;
        self.frame = self.frame.wrapping_add(1);
        Some(p)
    }

    /// Skips frame indices, as a lost burst would, so the next keyframe opens a gap the demuxer reports.
    pub fn skip_frames(&mut self, n: u16) {
        self.frame = self.frame.wrapping_add(n);
    }

    /// The console's heartbeat on the stream: it starts every exchange, and the client answers (cap48).
    /// The console's own CONNECTION_QUALITY report, its target in bits per second.
    pub fn connection_quality(&mut self, target_bps: u32) -> Vec<u8> {
        self.stream.data(CHANNEL_SESSION, &tc::build_connection_quality(target_bps, 3.0, 0.0))
    }

    pub fn heartbeat(&mut self) -> Vec<u8> {
        self.stream.data(CHANNEL_SESSION, &tc::build_bare(tc::HEARTBEAT))
    }

    /// The console hanging up on the stream, with a reason.
    pub fn disconnect(&mut self, reason: &str) -> Vec<u8> {
        self.stream.data(CHANNEL_SESSION, &tc::build_disconnect(reason.as_bytes()))
    }
}
