//! The driver against the scripted console over real sockets on loopback: the whole LAN sequence, video,
//! and the goodbye. Nothing leaves the machine: the arm probe's broadcast is off and every port is local.

use std::time::{Duration, Instant};

use ripcord_net::testing::{LoopbackConsole, console};
use ripcord_net::*;
use ripcord_proto::crypto::ecdh::RustCryptoEcdh;

#[derive(Default)]
struct Recorder {
    stages: Vec<Stage>,
    video: usize,
    ended: Option<EndReason>,
    info: bool,
    disconnect: bool,
}

impl Host for Recorder {
    fn event(&mut self, event: Event) {
        match event {
            Event::Stage(s) => self.stages.push(s),
            Event::Video { .. } => self.video += 1,
            Event::StreamInfo { .. } => self.info = true,
            Event::Ended(r) => self.ended = Some(r),
            _ => {}
        }
    }

    fn commands(&mut self) -> Commands {
        Commands { disconnect: self.disconnect, ..Default::default() }
    }
}

fn counting() -> ripcord_proto::RandomSource {
    let mut n = 0u8;
    Box::new(move |b: &mut [u8]| {
        b.iter_mut().for_each(|x| {
            *x = n.wrapping_mul(31).wrapping_add(17);
            n = n.wrapping_add(1);
        })
    })
}

#[test]
fn a_lan_session_over_loopback_sockets() {
    let c = LoopbackConsole::start(|_| {});
    let pairing = Pairing::new(true, vec![0xab; 8], console::COMPANION);
    let mut cfg = Config::new(Route::Local, [127, 0, 0, 1], pairing, vec![0x22; 32]);
    (cfg.control_port, cfg.senkusha_port, cfg.stream_port) = c.ports;
    cfg.arm_broadcast = false;
    let mut client = Client::new(cfg, Box::new(RustCryptoEcdh), counting());
    // Every UDP socket the session opens goes through the platform setup (SIO_UDP_CONNRESET on Windows).
    static SET_UP: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    client.set_udp_setup(|s| {
        assert!(s.local_addr().is_ok_and(|a| a.port() != 0), "set up after binding");
        SET_UP.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        Ok(())
    });
    let mut host = Recorder::default();

    let stage = client.connect(&mut host);
    assert!(
        stage >= Stage::StreamReady,
        "stage {stage:?}, stages {:?}, outcome {:?}",
        host.stages,
        client.outcome()
    );
    assert!(host.info);

    let start = Instant::now();
    while client.pump(&mut host, Duration::from_millis(2)) && start.elapsed() < Duration::from_secs(10) {
        if host.video >= 5 {
            host.disconnect = true;
        }
    }
    assert!(host.video >= 5, "{} frames", host.video);
    assert!(SET_UP.load(std::sync::atomic::Ordering::Relaxed) >= 2, "senkusha and the stream at least");
    assert!(client.is_ended());
    assert_eq!(client.stage(), Stage::Streaming, "the furthest stage reached");
    assert_eq!(host.ended, Some(EndReason::UserDisconnect));
    assert!(client.outcome().heartbeats_answered >= 1);
    assert!(client.outcome().rcvbuf_granted > 0);

    // The goodbye reaches the console.
    let deadline = Instant::now() + Duration::from_secs(2);
    while !c.state.lock().unwrap().disconnect_received && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(5));
    }
    assert!(c.state.lock().unwrap().disconnect_received);
}

/// The v2 control plane over real sockets: three TCP connections, RPCS on the last, and the stream in
/// the v2 layout. Opt-in, against the scripted v2 console; no console has run it.
#[test]
fn a_v2_lan_session_over_loopback_sockets() {
    let c = LoopbackConsole::start(|s| {
        s.v2 = true;
        s.stream_version = ripcord_proto::takion::negotiator::V2_CLIENT_VERSION;
    });
    let mut pairing = Pairing::new(true, vec![0xab; 8], console::COMPANION);
    pairing.supports_gcm = true;
    let mut cfg = Config::new(Route::Local, [127, 0, 0, 1], pairing, vec![0x22; 32]);
    (cfg.control_port, cfg.senkusha_port, cfg.stream_port) = c.ports;
    cfg.arm_broadcast = false;
    cfg.control_v2 = true;
    let mut client = Client::new(cfg, Box::new(RustCryptoEcdh), counting());
    let mut host = Recorder::default();

    let stage = client.connect(&mut host);
    assert!(stage >= Stage::StreamReady, "stage {stage:?}, outcome {:?}", client.outcome());
    let start = Instant::now();
    while client.pump(&mut host, Duration::from_millis(2)) && start.elapsed() < Duration::from_secs(10) {
        if host.video >= 3 {
            host.disconnect = true;
        }
    }
    assert!(host.video >= 3, "{} frames", host.video);
    let o = client.outcome();
    assert!(o.control_v2 && o.v2_next_token.is_some());
    assert_eq!(o.stream_version, 20);
    let state = c.state.lock().unwrap();
    assert!(state.v2_client_hmac_ok && state.v2_verify_key == o.v2_next_token);
    assert_eq!(state.stream_packets_failed, 0);
}

#[test]
fn pin_registration_over_loopback() {
    use ripcord_net::pairing::{PinError, PinParams, register_pin};
    use ripcord_proto::sess::regist::RegistError;

    let c = LoopbackConsole::start(|s| s.regist_pin = 87_654_321);
    let mut params = PinParams::new([127, 0, 0, 1], true, "1234567890123456789", 87_654_321, "127.0.0.1");
    (params.port, params.arm_broadcast) = (c.ports.0, false);
    let mut random = counting();
    let outcome = register_pin(&params, &mut random);
    assert!(outcome.saw_arm_reply);
    let record = outcome.result.expect("a pairing record");
    assert_eq!(record.registration_key, console::REGISTRATION_KEY);
    assert_eq!(record.companion, console::COMPANION);
    assert!(record.is_ps5);
    assert!(c.state.lock().unwrap().requests.iter().any(|r| r.starts_with("POST /sie/ps5/rp/sess/rgst")));

    // A wrong PIN decrypts to noise, which is not a record.
    params.passcode = 11_111_111;
    assert_eq!(register_pin(&params, &mut random).result, Err(PinError::Regist(RegistError::BadRecord)));
    drop(c);

    let c = LoopbackConsole::start(|s| s.regist_refuse = Some("80108b10"));
    (params.port, params.passcode) = (c.ports.0, 87_654_321);
    assert_eq!(
        register_pin(&params, &mut random).result,
        Err(PinError::Regist(RegistError::Refused { status: 403, reason: Some("80108b10".into()) }))
    );
}

#[test]
fn account_registration_pairs_and_connects_in_one_session() {
    use ripcord_net::testing::LoopbackDgramConsole;
    use ripcord_proto::testing::scripted_console::{ACCOUNT_REGISTRATION_KEY, client_id, console_id};

    let seed = [0x40u8; 16];
    let console = LoopbackDgramConsole::start(true, seed, [0x10; 16]).unwrap();
    let pairing = Pairing::new(true, Vec::new(), [0; 16]);
    let mut cfg = Config::new(Route::Rendezvous, [0; 4], pairing, Vec::new());
    cfg.bind_address = Some([127, 0, 0, 1]);
    cfg.dgram_stage_timeout_us = 5_000_000;
    cfg.dgram_receive_timeout_us = 200_000;
    let mut client = Client::new(cfg, Box::new(RustCryptoEcdh), counting());
    let mut host = Recorder::default();
    let leg = client.rendezvous_prepare(&mut host).expect("the control leg");
    assert_ne!(leg.local_port, 0);
    let peer =
        Peer { endpoint: Endpoint::new([127, 0, 0, 1], console.port), console_hashed_id: console_id() };
    assert!(client.rendezvous_begin(client_id(), peer));
    let record = client.rendezvous_register(&mut host, true, &seed, "1234567890123456", "127.0.0.1").unwrap();
    assert_eq!(record.registration_key, ACCOUNT_REGISTRATION_KEY);
    let report = console.report();
    assert_eq!(report.rgst_requests, 1);
    assert!(report.rgst_field_ok, "the console read our field under the seed key");
    assert!(report.inits >= 1);

    // Made with no key, it adopts the record its registration opened, and its connect goes on over the
    // same association with it: /sess/init and /sess/ctrl, the control plane open (journal 2026-12-17).
    let stage = client.connect(&mut host);
    assert!(
        stage >= Stage::ControlOpen,
        "stage {stage:?}, stages {:?}, outcome {:?}",
        host.stages,
        client.outcome()
    );
    let paths = console.report().requests;
    assert_eq!(paths.iter().filter(|p| *p == "/sess/rgst").count(), 1, "{paths:?}");
    assert!(paths.iter().any(|p| p == "/sess/init") && paths.iter().any(|p| p == "/sess/ctrl"), "{paths:?}");
}
