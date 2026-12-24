//! The whole LAN sequence against the scripted console, with time under the test's control.

use super::*;
use crate::crypto::ecdh::RustCryptoEcdh;
use crate::sess::ctrl;
use crate::takion::control as tc;
use crate::testing::scripted_lan_console::{self as console, ScriptedLanConsole, Tcp};

const CONSOLE: [u8; 4] = [192, 168, 1, 50];

fn counting() -> crate::RandomSource {
    let mut n = 0u8;
    Box::new(move |b: &mut [u8]| {
        b.iter_mut().for_each(|x| {
            *x = n.wrapping_mul(31).wrapping_add(17);
            n = n.wrapping_add(1);
        })
    })
}

fn config() -> Config {
    let pairing = Pairing::new(true, vec![0xab; 8], console::COMPANION);
    Config::new(Route::Local, CONSOLE, pairing, vec![0x22; 32])
}

struct Rig {
    s: Session,
    c: ScriptedLanConsole,
    now: u64,
    events: Vec<Event>,
    passcodes: Vec<Option<String>>,
    tcp_open: bool,
    closed_sockets: Vec<Socket>,
    /// The console no longer hears UDP: what the session sends is dropped.
    deaf: bool,
}

impl Rig {
    fn new(cfg: Config, c: ScriptedLanConsole) -> Self {
        let s = Session::new(cfg, Box::new(RustCryptoEcdh), counting());
        Self {
            s,
            c,
            now: 1_000_000,
            events: Vec::new(),
            passcodes: Vec::new(),
            tcp_open: false,
            closed_sockets: Vec::new(),
            deaf: false,
        }
    }

    /// Routes every queued I/O to the console and its answers back, until both are quiet.
    fn pump(&mut self) {
        loop {
            let mut moved = false;
            while let Some(io) = self.s.poll_io() {
                moved = true;
                match io {
                    Io::UdpOpen { socket, .. } => self.s.on_udp_opened(self.now, socket, 50_000, 1 << 20),
                    Io::UdpClose(socket) => self.closed_sockets.push(socket),
                    Io::UdpSend { .. } if self.deaf => {}
                    Io::UdpSend { socket, to, data } => {
                        for reply in self.c.on_udp(to.port, &data) {
                            let from = Endpoint::new(CONSOLE, to.port);
                            self.s.on_datagram(self.now, socket, from, &reply);
                        }
                    }
                    Io::TcpConnect(_) => {
                        self.c.tcp_open();
                        self.tcp_open = true;
                        self.s.on_tcp_connected(self.now);
                    }
                    Io::TcpSend(data) => {
                        for t in self.c.on_tcp(&data) {
                            match t {
                                Tcp::Data(d) => self.s.on_tcp_data(self.now, &d),
                                Tcp::Close => {
                                    self.tcp_open = false;
                                    self.s.on_tcp_closed(self.now, false);
                                }
                            }
                        }
                    }
                    Io::TcpClose => self.tcp_open = false,
                }
            }
            while let Some(e) = self.s.poll_event() {
                moved = true;
                if let Event::PasscodeWanted { .. } = e {
                    let answer = if self.passcodes.is_empty() { None } else { self.passcodes.remove(0) };
                    self.events.push(e);
                    self.s.submit_passcode(self.now, answer);
                    continue;
                }
                self.events.push(e);
            }
            if !moved {
                return;
            }
        }
    }

    /// Advances the clock to the machine's next deadline (at most `step`), pumping between.
    fn run_until(&mut self, done: impl Fn(&Session) -> bool, limit_us: u64) {
        let end = self.now + limit_us;
        self.pump();
        while !done(&self.s) && self.now < end {
            let next = self.s.next_timeout().unwrap_or(self.now + 10_000).max(self.now + 1).min(end);
            self.now = next;
            self.s.handle_timeout(self.now);
            self.pump();
        }
    }

    fn feed_stream(&mut self, datagram: Vec<u8>) {
        self.s.on_datagram(self.now, Socket::Stream, Endpoint::new(CONSOLE, 9296), &datagram);
        self.pump();
    }

    fn stages(&self) -> Vec<Stage> {
        self.events.iter().filter_map(|e| if let Event::Stage(s) = e { Some(*s) } else { None }).collect()
    }
}

/// The console's own target reaches the stats in kbps, and a frame carries the time since its first packet:
/// delivered when the next frame opens, so its age is the gap between the two.
#[cfg(feature = "interop-constants")]
#[test]
fn the_consoles_target_and_a_frames_age_reach_the_host() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming(), "stage {:?}", r.s.stage());

    let report = r.c.connection_quality(19_400_000);
    r.feed_stream(report);
    r.run_until(|_| false, 300_000);
    let target = r
        .events
        .iter()
        .rev()
        .find_map(|e| if let Event::Stats(s) = e { Some(s.console_target_kbps) } else { None });
    assert_eq!(target, Some(19_400));

    let k1 = r.c.video_keyframe().unwrap();
    let k2 = r.c.video_keyframe().unwrap();
    r.feed_stream(k1);
    r.now += 16_000;
    r.feed_stream(k2);
    let ages: Vec<u64> = r
        .events
        .iter()
        .filter_map(|e| if let Event::Video { age_us, .. } = e { Some(*age_us) } else { None })
        .collect();
    assert_eq!(ages, [16_000]);
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_lan_session_runs_from_the_arm_probe_to_video() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming(), "stage {:?}, events {:?}", r.s.stage(), r.events);

    assert_eq!(r.c.arm_probes, 2, "unicast and broadcast");
    assert!(r.c.requests[0].starts_with("GET /sie/ps5/rp/sess/init"));
    assert!(r.c.requests[1].contains("RP-ConPath: 1\r\n"));
    assert!(r.c.senkusha_messages >= 2, "the version and the keyless session exchange");
    assert!(r.s.outcome().senkusha_ok);
    assert!(r.closed_sockets.contains(&Socket::Senkusha), "senkusha's socket goes when it is done");
    assert_eq!(r.c.stream_messages[..2], [tc::PROTOCOL_VERSION_REQUEST, tc::SESSION_REQUEST]);
    assert_eq!(r.c.stream_info_acks, 1);
    assert!(r.events.contains(&Event::StreamInfo {
        width: console::WIDTH,
        height: console::HEIGHT,
        hevc: false,
        video_header: console::SPS_PPS.to_vec()
    }));
    assert_eq!(r.s.outcome().stream_version, crate::takion::negotiator::CLIENT_VERSION);

    // Blind at the start: the IDR latch asks straight away, then loss reports run. No heartbeat goes out
    // unprompted; the console's own is answered.
    r.s.set_controller(Some(crate::input::State { left_x: 100, ..Default::default() }));
    r.run_until(|_| false, 1_500_000);
    assert!(r.c.idr_requests >= 2, "re-asked every 200 ms until a keyframe: {}", r.c.idr_requests);
    assert_eq!(r.c.heartbeats, 0, "the console starts every heartbeat exchange");
    let beat = r.c.heartbeat();
    r.feed_stream(beat);
    assert_eq!(r.c.heartbeats, 1);
    assert_eq!(r.s.outcome().heartbeats_answered, 1);
    assert!(r.c.loss_reports >= 4);
    assert!(r.c.input_packets >= 1);
    assert!(r.events.iter().any(|e| matches!(e, Event::Stats(_))));

    // Two keyframes: the first is delivered when the second begins, and the latch clears.
    let k1 = r.c.video_keyframe().unwrap();
    let k2 = r.c.video_keyframe().unwrap();
    r.feed_stream(k1);
    r.feed_stream(k2);
    let video: Vec<_> = r.events.iter().filter(|e| matches!(e, Event::Video { .. })).collect();
    assert_eq!(video.len(), 1);
    assert!(matches!(video[0], Event::Video { keyframe: true, .. }));
    assert_eq!(r.s.stage(), Stage::Streaming);
    let asked = r.c.idr_requests;
    r.run_until(|_| false, 1_000_000);
    assert_eq!(r.c.idr_requests, asked, "a delivered keyframe stops the requests");

    // Goodbye: REST_MODE when asked, then the Takion DISCONNECT, then everything closes.
    r.s.disconnect(r.now, true);
    r.pump();
    assert!(r.s.is_ended());
    assert!(r.c.rest_requested);
    assert!(r.c.disconnect_received);
    assert_eq!(r.events.last(), Some(&Event::Ended(EndReason::UserDisconnect)));
    assert!(r.closed_sockets.contains(&Socket::Stream));
    assert!(!r.tcp_open);
    assert_eq!(
        r.stages(),
        [
            Stage::ControlOpen,
            Stage::SignedIn,
            Stage::SenkushaUp,
            Stage::TakionUp,
            Stage::StreamKeys,
            Stage::StreamReady,
            Stage::Streaming,
            Stage::Ended
        ]
    );
}

/// Every I/O the session has queued, in order.
fn drain(s: &mut Session) -> Vec<Io> {
    std::iter::from_fn(|| s.poll_io()).collect()
}

/// The arm probe goes from the control port, as the vendor's does (`docs/protocol/ps5-local-discovery.md`;
/// whether that earns the console's reply is `[X]`).
#[cfg(feature = "interop-constants")]
#[test]
fn the_arm_probe_is_sent_from_the_control_port() {
    let mut s = Session::new(config(), Box::new(RustCryptoEcdh), counting());
    s.connect(1_000_000);
    let io = drain(&mut s);
    assert!(
        io.contains(&Io::UdpOpen { socket: Socket::Arm, local_port: 9295, rcvbuf: 0 }),
        "the arm socket asks for 9295: {io:?}"
    );
}

/// With the control port taken, the probe still goes, from any port, rather than being skipped.
#[cfg(feature = "interop-constants")]
#[test]
fn with_the_control_port_taken_the_arm_probe_goes_from_another() {
    let mut s = Session::new(config(), Box::new(RustCryptoEcdh), counting());
    s.connect(1_000_000);
    drain(&mut s);
    s.on_udp_failed(1_000_100, Socket::Arm);
    assert_eq!(drain(&mut s), vec![Io::UdpOpen { socket: Socket::Arm, local_port: 0, rcvbuf: 0 }]);

    s.on_udp_opened(1_000_200, Socket::Arm, 50_123, 0);
    let probes = drain(&mut s)
        .into_iter()
        .filter(
            |io| matches!(io, Io::UdpSend { socket: Socket::Arm, data, .. } if data.as_slice() == b"SRC3"),
        )
        .count();
    assert_eq!(probes, 2, "unicast and broadcast");

    // A second refusal is final for the probe: the connect goes on without it.
    let mut s = Session::new(config(), Box::new(RustCryptoEcdh), counting());
    s.connect(1_000_000);
    drain(&mut s);
    s.on_udp_failed(1_000_100, Socket::Arm);
    drain(&mut s);
    s.on_udp_failed(1_000_200, Socket::Arm);
    assert!(drain(&mut s).iter().any(|io| matches!(io, Io::TcpConnect(_))), "on to TCP without a probe");
}

/// A loopback test's session (no broadcast) keeps an ephemeral port beside the scripted console's own.
#[cfg(feature = "interop-constants")]
#[test]
fn without_the_broadcast_the_arm_probe_takes_any_port() {
    let mut cfg = config();
    cfg.arm_broadcast = false;
    let mut s = Session::new(cfg, Box::new(RustCryptoEcdh), counting());
    s.connect(1_000_000);
    assert!(drain(&mut s).contains(&Io::UdpOpen { socket: Socket::Arm, local_port: 0, rcvbuf: 0 }));
}

#[cfg(feature = "interop-constants")]
#[test]
fn the_sign_in_gate_retries_a_refusal_and_then_streams() {
    let mut c = ScriptedLanConsole::new(true);
    c.passcode = Some("1234".into());
    let mut r = Rig::new(config(), c);
    r.passcodes = vec![Some("9999".into()), Some("1234".into())];
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming(), "{:?}", r.events);
    assert_eq!(r.c.login_attempts, 2);
    assert!(r.events.contains(&Event::PasscodeWanted { retry: 0 }));
    assert!(r.events.contains(&Event::PasscodeWanted { retry: 1 }));
    assert_eq!(r.s.outcome().login_verdict, Some(true));
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_stored_passcode_is_used_first_and_a_cancel_ends_it() {
    let mut c = ScriptedLanConsole::new(true);
    c.passcode = Some("1234".into());
    let mut cfg = config();
    cfg.pairing.login_pin = Some("1234".into());
    let mut r = Rig::new(cfg, c);
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming());
    assert!(!r.events.iter().any(|e| matches!(e, Event::PasscodeWanted { .. })));

    let mut c = ScriptedLanConsole::new(true);
    c.passcode = Some("1234".into());
    let mut r = Rig::new(config(), c);
    r.passcodes = vec![None];
    r.s.connect(r.now);
    r.run_until(Session::is_ended, 60_000_000);
    assert_eq!(r.s.outcome().end_reason, Some(EndReason::SigninCancelled));
}

#[cfg(feature = "interop-constants")]
#[test]
fn no_session_id_is_fatal_by_default_on_the_lan() {
    let mut c = ScriptedLanConsole::new(true);
    c.send_session_id = false;
    let mut r = Rig::new(config(), c);
    r.s.connect(r.now);
    let start = r.now;
    r.run_until(Session::is_ended, 60_000_000);
    assert_eq!(r.s.outcome().end_reason, Some(EndReason::Timeout));
    assert_eq!(r.s.stage(), Stage::SignedIn, "signed in by not being asked, then no SESSION_ID");
    assert!(r.now - start >= 20_000_000, "the whole prompt window");
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_console_refusing_the_stream_ends_it_with_its_reason() {
    let mut c = ScriptedLanConsole::new(true);
    c.refuse_with = Some("bad launch spec");
    let mut r = Rig::new(config(), c);
    r.s.connect(r.now);
    r.run_until(Session::is_ended, 60_000_000);
    assert_eq!(r.s.outcome().end_reason, Some(EndReason::ConsoleClosed));
    assert_eq!(r.s.outcome().console_disconnect_reason.as_deref(), Some("bad launch spec"));
    assert_eq!(r.s.stage(), Stage::TakionUp);
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_datagram_from_anyone_but_the_console_is_dropped() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    let frame = r.c.video_keyframe().unwrap();
    r.s.on_datagram(r.now, Socket::Stream, Endpoint::new([10, 0, 0, 9], 9296), &frame);
    assert_eq!(r.s.outcome().stray_dropped, 1);
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_console_that_hangs_up_mid_stream_ends_the_session() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    let bye = r.c.disconnect("Server shutting down");
    r.feed_stream(bye);
    assert!(r.s.is_ended());
    assert_eq!(r.s.outcome().end_reason, Some(EndReason::ConsoleClosed));
}

#[cfg(feature = "interop-constants")]
#[test]
fn the_declared_mtu_follows_the_interface() {
    let mut cfg = config();
    cfg.interface_mtu = Some(1500);
    let mut r = Rig::new(cfg, ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming());
    assert_eq!(r.s.declared().0, 1454, "1500 less 46");
    let mut cfg = config();
    cfg.interface_mtu = Some(576);
    let s = Session::new(cfg, Box::new(RustCryptoEcdh), counting());
    assert_eq!(s.declared().0, 530);
}

/// The rendezvous route: the datagram console answers the 9303 association and /sess on the control
/// leg and the A/V leg's prelude; the LAN console's Takion answers senkusha and the stream on the media
/// leg, one after the other on the one socket.
struct RvRig {
    s: Session,
    ctl: crate::testing::scripted_console::ScriptedConsole,
    media: crate::testing::scripted_console::ScriptedConsole,
    lan: ScriptedLanConsole,
    now: u64,
    events: Vec<Event>,
    session_id_sent: bool,
    stream_ready_sent: bool,
}

const MEDIA: Endpoint = Endpoint::new(CONSOLE, 9297);
const CONTROL: Endpoint = Endpoint::new(CONSOLE, 9303);

impl RvRig {
    fn new() -> Self {
        let pairing = Pairing::new(true, vec![0xab; 8], console::COMPANION);
        let cfg = Config::new(Route::Rendezvous, CONSOLE, pairing, vec![0x22; 32]);
        let mut ctl = crate::testing::scripted_console::ScriptedConsole::new();
        let nonce = crate::base64::encode(&console::NONCE);
        ctl.init_reply =
            Some(format!("HTTP/1.1 200 OK\r\nRP-Nonce: {nonce}\r\nContent-Length: 0\r\n\r\n").into_bytes());
        let mut lan = ScriptedLanConsole::new(true);
        lan.use_nonce();
        Self {
            s: Session::new(cfg, Box::new(RustCryptoEcdh), counting()),
            ctl,
            media: crate::testing::scripted_console::ScriptedConsole::new(),
            lan,
            now: 1_000_000,
            events: Vec::new(),
            session_id_sent: false,
            stream_ready_sent: false,
        }
    }

    fn pump(&mut self) {
        loop {
            let mut moved = false;
            while let Some(io) = self.s.poll_io() {
                moved = true;
                match io {
                    Io::UdpOpen { socket, .. } => self.s.on_udp_opened(self.now, socket, 40_000, 1 << 20),
                    Io::UdpSend { socket: Socket::ControlLeg, data, .. } => {
                        for reply in self.ctl.on_datagram(&data) {
                            self.s.on_datagram(self.now, Socket::ControlLeg, CONTROL, &reply);
                        }
                    }
                    Io::UdpSend { socket: Socket::MediaLeg, data, .. } => {
                        let replies = if crate::dgram::wire::Prelude::parse(&data).is_some() {
                            self.media.on_datagram(&data)
                        } else if self.lan.senkusha_done {
                            self.lan.on_udp(9296, &data)
                        } else {
                            // Senkusha's association, its pings and its MTU packet, until its goodbye.
                            self.lan.on_udp(9297, &data)
                        };
                        for reply in replies {
                            self.s.on_datagram(self.now, Socket::MediaLeg, MEDIA, &reply);
                        }
                    }
                    _ => {}
                }
            }
            while let Some(e) = self.s.poll_event() {
                moved = true;
                if let Event::MediaWanted(_) = e {
                    let peer = Peer {
                        endpoint: MEDIA,
                        console_hashed_id: crate::testing::scripted_console::console_id(),
                    };
                    self.events.push(e);
                    self.s.media_peer(self.now, Some(peer));
                    continue;
                }
                self.events.push(e);
            }
            // The console's side of the choreography: SESSION_ID once the A/V leg is preluded, and
            // STREAM_READY once PROBE_REPORT has arrived.
            if self.s.outcome().media_prelude_ok && !self.session_id_sent {
                self.session_id_sent = true;
                let d = self.ctl.push(&ctrl::build(ctrl::SESSION_ID, &[])).unwrap();
                self.s.on_datagram(self.now, Socket::ControlLeg, CONTROL, &d);
                moved = true;
            }
            let probe = |f: &Vec<u8>| ctrl::parse(f).is_some_and(|(k, _, _)| k == ctrl::PROBE_REPORT);
            if !self.stream_ready_sent && self.ctl.frames.iter().any(probe) {
                self.stream_ready_sent = true;
                let d = self.ctl.push(&ctrl::build(ctrl::STREAM_READY, &[])).unwrap();
                self.s.on_datagram(self.now, Socket::ControlLeg, CONTROL, &d);
                moved = true;
            }
            if !moved {
                return;
            }
        }
    }

    fn run_until(&mut self, done: impl Fn(&Session) -> bool, limit_us: u64) {
        let end = self.now + limit_us;
        self.pump();
        while !done(&self.s) && self.now < end {
            self.now = self.s.next_timeout().unwrap_or(self.now + 10_000).max(self.now + 1).min(end);
            self.s.handle_timeout(self.now);
            self.pump();
        }
    }
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_rendezvous_session_runs_over_both_legs_to_the_stream() {
    let mut r = RvRig::new();
    assert!(r.s.rendezvous_prepare(r.now));
    r.pump();
    assert!(r.events.iter().any(|e| matches!(e, Event::ControlLegReady(Leg { local_port: 40_000, .. }))));
    let console =
        Peer { endpoint: CONTROL, console_hashed_id: crate::testing::scripted_console::console_id() };
    assert!(r.s.rendezvous_begin(r.now, crate::testing::scripted_console::client_id(), console));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 120_000_000);
    assert!(r.s.is_streaming(), "stage {:?}, events {:?}", r.s.stage(), r.events);

    let o = r.s.outcome().clone();
    assert!(o.media_prelude_ok);
    assert!(o.probe_report_sent);
    assert!(o.stream_ready_seen);
    assert!(o.senkusha_ok, "senkusha on the A/V leg's own socket");
    assert!(o.echo_rtt_us.is_some() && o.mtu_confirmed, "its probes too");
    assert!(r.lan.senkusha_done, "and it said goodbye before the stream's association");
    assert_eq!(o.session_ready_waited_ms, Some(0));
    let ctrl_request = String::from_utf8_lossy(&r.ctl.requests[1]).into_owned();
    assert!(ctrl_request.contains("RP-ConPath: 3\r\n"));
    assert_eq!(r.lan.stream_info_acks, 1);

    // A stray on the A/V socket is dropped; the goodbye closes the control connection politely.
    r.s.on_datagram(r.now, Socket::MediaLeg, Endpoint::new([10, 0, 0, 9], 9297), &[0x02; 40]);
    assert_eq!(r.s.outcome().stray_dropped, 1);
    let closes = r.ctl.closes_received;
    r.s.disconnect(r.now, false);
    r.pump();
    assert!(r.s.is_ended());
    assert_eq!(r.ctl.closes_received, closes + 1);
    assert!(r.lan.disconnect_received);
}

#[cfg(feature = "interop-constants")]
#[test]
fn senkusha_measures_the_round_trip_and_confirms_the_mtu() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming());
    let o = r.s.outcome().clone();
    assert!(o.echo_rtt_us.is_some(), "a majority of pings came back");
    assert!(o.mtu_confirmed);
    assert_eq!(r.c.pings_echoed, 11, "ten pings and the upstream MTU packet");
    use crate::takion::control::{
        PROBE_CLIENT_MTU_COMMAND as CLIENT, PROBE_ECHO_COMMAND as ECHO, PROBE_MTU_COMMAND as MTU,
    };
    assert_eq!(
        r.c.probe_commands,
        [(ECHO, 0, 0, 1), (ECHO, 0, 0, 0), (MTU, 1, 1454, 1), (CLIENT, 1, 1454, 1), (CLIENT, 2, 1454, 0)],
        "the capture's order, and the upstream test closed"
    );
    assert!(r.c.senkusha_done, "and a polite goodbye after the probes");
}

#[cfg(feature = "interop-constants")]
#[test]
fn unanswered_probes_cost_time_but_never_the_session() {
    let mut c = ScriptedLanConsole::new(true);
    c.answer_probes = false;
    let mut r = Rig::new(config(), c);
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming());
    let o = r.s.outcome().clone();
    assert_eq!(o.echo_rtt_us, None);
    assert!(!o.mtu_confirmed);
    assert!(o.senkusha_ok);
    assert_eq!(r.s.declared().0, 1454, "the unverified estimate stands");
    // Downstream failed, so there was no upstream test to close.
    assert!(r.c.probe_commands.iter().all(|p| p.0 != crate::takion::control::PROBE_CLIENT_MTU_COMMAND));
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_lost_frame_is_reported_as_corrupt_and_repaired() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    for _ in 0..2 {
        let k = r.c.video_keyframe().unwrap();
        r.feed_stream(k);
    }
    let asked = r.c.idr_requests;
    r.c.skip_frames(2);
    let k = r.c.video_keyframe().unwrap();
    r.feed_stream(k);
    assert_eq!(r.s.outcome().corrupt_frames_sent, 1);
    assert!(r.c.stream_messages.contains(&tc::CORRUPT_FRAME));
    r.run_until(|_| false, 300_000);
    assert!(r.c.idr_requests > asked, "and a keyframe asked for");
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_console_that_stops_acknowledging_ends_the_session_in_thirty_seconds() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    for _ in 0..2 {
        let k = r.c.video_keyframe().unwrap();
        r.feed_stream(k);
    }
    r.deaf = true;
    r.c.skip_frames(2);
    let k = r.c.video_keyframe().unwrap();
    let sent = r.now;
    r.feed_stream(k);
    assert_eq!(r.s.outcome().corrupt_frames_sent, 1, "a reliable message the console never acknowledges");
    r.run_until(Session::is_ended, 29_000_000);
    assert!(!r.s.is_ended());
    r.run_until(Session::is_ended, 2_000_000);
    assert!(r.s.is_ended());
    assert_eq!(r.s.outcome().end_reason, Some(EndReason::Timeout));
    assert!(r.now - sent >= 30_000_000);
}

#[cfg(feature = "interop-constants")]
#[test]
fn connection_quality_goes_out_only_when_asked_for() {
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    r.run_until(|_| false, 3_000_000);
    assert!(!r.c.stream_messages.contains(&tc::CONNECTION_QUALITY), "off by default: its unit is [X]");
    let stats =
        r.events.iter().rev().find_map(|e| if let Event::Stats(s) = e { Some(*s) } else { None }).unwrap();
    assert_eq!(stats.target_bitrate_kbps, 10_000);
    assert_eq!(stats.target_height, 720);

    let mut cfg = config();
    cfg.report_connection_quality = true;
    let mut r = Rig::new(cfg, ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    r.run_until(|_| false, 3_000_000);
    let reports = r.c.stream_messages.iter().filter(|&&k| k == tc::CONNECTION_QUALITY).count();
    assert_eq!(reports as u64, r.s.outcome().quality_reports_sent);
    assert!((2..=3).contains(&reports), "the first at once, then on the 2 s refresh: {reports}");

    // A low battery caps the ladder at 720p, which a 720p request already is; its bitrate stands.
    r.s.set_power_state(super::bandwidth::PowerState {
        source: super::bandwidth::PowerSource::Battery,
        battery_percent: Some(10),
        ..Default::default()
    });
    r.run_until(|_| false, 500_000);
    let stats =
        r.events.iter().rev().find_map(|e| if let Event::Stats(s) = e { Some(*s) } else { None }).unwrap();
    assert_eq!(stats.target_height, 720);
}

#[cfg(feature = "interop-constants")]
#[test]
fn the_control_echo_probe_is_read_and_answered_when_asked_for() {
    let mut cfg = config();
    cfg.control_echo_probe = true;
    let mut r = Rig::new(cfg, ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.outcome().control_echo_sent && r.s.outcome().control_echo_answered);
    assert!(r.c.echo_probe_read, "encrypted at the next client counter");

    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(!r.s.outcome().control_echo_sent);
}

// ---- The v2 control plane (docs/protocol/ps5-v2-control-plane.md), opt-in and never streamed ----

fn v2_config() -> Config {
    let mut cfg = config();
    cfg.control_v2 = true;
    cfg.pairing.supports_gcm = true;
    cfg
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_v2_lan_session_runs_from_the_arm_probe_to_video() {
    use crate::halyard::rpcs;
    let mut cfg = v2_config();
    cfg.control_echo_probe = true;
    let mut r = Rig::new(cfg, ScriptedLanConsole::new_v2());
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming(), "stage {:?}, events {:?}", r.s.stage(), r.events);
    let o = r.s.outcome().clone();
    assert!(o.control_v2 && !o.v2_token_desync);

    // The control plane: three connections, the console's checks all passing.
    assert!(r.c.requests[0].starts_with("GET /sie/ps5/rp/sess/init HTTP/1.2\r\n"));
    assert!(
        r.c.requests[0].contains("RP-SupportCmd: 120000\r\n")
            && r.c.requests[0].contains("RP-Feature: 1\r\n")
    );
    assert!(r.c.requests[1].starts_with("GET /sie/ps5/rp/sess/init2 HTTP/1.2\r\n"));
    assert!(r.c.requests[2].starts_with("GET /sie/ps5/rp/sess/ctrl HTTP/1.1\r\n"));
    assert!(r.c.v2_client_hmac_ok, "RP-Hmac under K16_reg, the first session after pairing");
    let ctrl = r.c.v2_ctrl_plaintext.clone().unwrap();
    assert!(ctrl.starts_with("RP-Auth: ") && ctrl.contains("RP-ClientType: 11\r\nRP-OSType: "));
    assert!(ctrl.contains("RP-ConPath: 1\r\n") && ctrl.ends_with("RP-ReqMoreInfo: 4097\r\n"));
    // The token: the console took init2's key, and the host is handed the same to commit.
    assert!(r.c.v2_verify_key.is_some());
    assert_eq!(o.v2_next_token, r.c.v2_verify_key);
    // RPCS: the probe report first, the echo after senkusha; the console's echo answer was read.
    assert_eq!(r.c.rpcs_commands[..2], [rpcs::PROBE_REPORT, rpcs::ECHO_REQUEST]);
    assert!(o.control_echo_answered && o.rpcs_received >= 2);

    // Key agreement: version 20 on P-521, field 7.
    assert_eq!(o.stream_version, crate::takion::negotiator::V2_CLIENT_VERSION);
    assert_eq!(r.c.session_request_id.as_deref(), Some(&b"InvalidSessionId"[..]));

    // The stream in the v2 layout: loss reports and input sealed where a v2 console reads them, the
    // keepalive on its period, and A/V opened at tag 18.
    r.s.set_controller(Some(crate::input::State { buttons: crate::input::CROSS, ..Default::default() }));
    r.run_until(|_| false, 1_500_000);
    r.s.set_controller(Some(crate::input::State::default()));
    r.run_until(|_| false, 100_000);
    assert!(r.c.loss_reports >= 4 && r.c.input_packets >= 2);
    assert_eq!(r.c.stream_packets_failed, 0, "every loss report and input packet verifies at the v2 offsets");
    assert_eq!(r.c.stream_packets_verified, r.c.loss_reports + r.c.input_packets);
    assert!(r.c.rpcs_commands.contains(&rpcs::KEEPALIVE));
    let k1 = r.c.video_keyframe().unwrap();
    let k2 = r.c.video_keyframe().unwrap();
    assert_eq!(&k1[22..26], &[0; 4], "the keystream offset at 22");
    r.feed_stream(k1);
    r.feed_stream(k2);
    assert!(r.events.iter().any(|e| matches!(e, Event::Video { keyframe: true, .. })));
    assert_eq!(r.s.stage(), Stage::Streaming);

    // The console's RPCS teardown ends the session.
    let teardown = r.c.rpcs_teardown().unwrap();
    r.s.on_tcp_data(r.now, &teardown);
    r.pump();
    assert!(r.s.is_ended());
    assert_eq!(r.events.last(), Some(&Event::Ended(EndReason::ConsoleClosed)));
    assert!(!r.tcp_open);
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_rolled_token_keys_the_next_v2_session() {
    let mut cfg = v2_config();
    cfg.pairing.supports_gcm = false;
    cfg.pairing.rolled_token = Some([0x6e; 16]);
    let mut c = ScriptedLanConsole::new_v2();
    c.v2_token = [0x6e; 16];
    let mut r = Rig::new(cfg, c);
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming() && r.s.outcome().control_v2);
    assert!(r.c.v2_client_hmac_ok);
    assert_ne!(r.s.outcome().v2_next_token, Some([0x6e; 16]), "a fresh token each session");
}

#[cfg(feature = "interop-constants")]
#[test]
fn a_refused_v2_token_falls_back_to_v1() {
    let mut cfg = v2_config();
    cfg.pairing.rolled_token = Some([0x11; 16]);
    let mut c = ScriptedLanConsole::new_v2();
    c.v2_refuse_token = true;
    let mut r = Rig::new(cfg, c);
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming(), "events {:?}", r.events);
    let o = r.s.outcome();
    assert!(o.v2_token_desync && !o.control_v2 && o.v2_next_token.is_none());
    assert!(r.c.requests[0].contains("RP-Pubkey: "));
    assert!(!r.c.requests[1].contains("RP-Pubkey") && r.c.requests[1].contains("/sess/init "), "v1 init");
    assert_eq!(o.stream_version, crate::takion::negotiator::CLIENT_VERSION);
}

#[cfg(feature = "interop-constants")]
#[test]
fn v2_is_opt_in_and_needs_a_pairing_that_selects_it() {
    // Not asked for: a v1 session, even against a v2 console.
    let mut r = Rig::new(config(), ScriptedLanConsole::new_v2());
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming() && !r.s.outcome().control_v2);
    assert!(!r.c.requests[0].contains("RP-Pubkey"));

    // Asked for, but the pairing neither advertised GCM nor holds a token.
    let mut cfg = v2_config();
    cfg.pairing.supports_gcm = false;
    let mut r = Rig::new(cfg, ScriptedLanConsole::new_v2());
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming() && !r.s.outcome().control_v2);
}

/// A CSPRNG that counts its draws and refuses the one at `refuse_at` (and every one after it).
fn refusing(
    refuse_at: usize,
    draws: std::sync::Arc<std::sync::atomic::AtomicUsize>,
) -> crate::FallibleRandom {
    let mut counting = counting();
    Box::new(move |b: &mut [u8]| {
        let n = draws.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        if n >= refuse_at {
            b.fill(0xee); // what a broken source might leave behind; the session must not use it
            return false;
        }
        counting(b);
        true
    })
}

/// Every draw a LAN session makes on its way to streaming, refused in turn: each ends the session with
/// RandomRefused rather than a panic or a weak key, nothing keyed reaches the console, and a refusal once
/// the stream's Takion is up still says goodbye.
#[cfg(feature = "interop-constants")]
#[test]
fn a_refused_draw_ends_the_session_with_its_own_reason() {
    use std::sync::Arc;
    use std::sync::atomic::{AtomicUsize, Ordering};

    let total = Arc::new(AtomicUsize::new(0));
    let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
    r.s = Session::with_fallible_random(
        config(),
        Box::new(RustCryptoEcdh),
        refusing(usize::MAX, total.clone()),
    );
    r.s.connect(r.now);
    r.run_until(Session::is_streaming, 60_000_000);
    assert!(r.s.is_streaming());
    let draws = total.load(Ordering::Relaxed);
    assert!(draws >= 3, "the two Takion tags and the stream's keys at least: {draws}");

    for refuse_at in 0..draws {
        let mut r = Rig::new(config(), ScriptedLanConsole::new(true));
        r.s = Session::with_fallible_random(
            config(),
            Box::new(RustCryptoEcdh),
            refusing(refuse_at, Arc::new(AtomicUsize::new(0))),
        );
        r.s.connect(r.now);
        r.run_until(Session::is_ended, 60_000_000);
        assert!(r.s.is_ended(), "draw {refuse_at}: stage {:?}", r.s.stage());
        assert_eq!(r.s.outcome().end_reason, Some(EndReason::RandomRefused), "draw {refuse_at}");
        assert!(r.s.stage() < Stage::StreamReady, "draw {refuse_at}: no keys from a refused draw");
        if r.s.stage() >= Stage::TakionUp {
            assert!(
                r.s.outcome().disconnect_sent && r.c.disconnect_received,
                "draw {refuse_at}: the goodbye"
            );
        }
        assert_eq!(r.events.last(), Some(&Event::Ended(EndReason::RandomRefused)));
    }
}
