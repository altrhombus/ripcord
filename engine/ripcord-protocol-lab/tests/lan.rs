//! Every LAN command, run as the binary runs it, against consoles on loopback: the engine's scripted
//! LAN console (`ripcord-net`'s `LoopbackConsole`) for pairing and connect, and a small SRCH/WAKEUP
//! responder here for discovery and wake, which the scripted console does not serve. Nothing leaves the
//! machine: every port is on 127.0.0.1 and the arm probe's broadcast is off.
//!
//! The identifying values are assembled at run time rather than written down, as the redactor's own
//! tests do.

use std::io::Write;
use std::net::UdpSocket;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use ripcord_net::testing::{LoopbackConsole, console};
use ripcord_proto::discovery;
use ripcord_protocol_lab::commands::Lab;
use ripcord_protocol_lab::lan::{self, Net};
use ripcord_protocol_lab::redact::Out;
use ripcord_protocol_lab::store::{PairedConsole, PairingStore, Protection};

/// One test at a time. The scripted console binds UDP on the port its TCP listener drew, and on Windows a
/// wildcard UDP socket another test holds on that number refuses the bind (WSAEACCES), so the tests in this
/// file, which open many sockets, do not overlap.
static SERIAL: Mutex<()> = Mutex::new(());

fn serial() -> std::sync::MutexGuard<'static, ()> {
    SERIAL.lock().unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// What the lab printed, both streams together.
#[derive(Clone, Default)]
struct Captured(Arc<Mutex<Vec<u8>>>);

impl Write for Captured {
    fn write(&mut self, b: &[u8]) -> std::io::Result<usize> {
        self.0.lock().unwrap().extend_from_slice(b);
        Ok(b.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

impl Captured {
    fn text(&self) -> String {
        String::from_utf8_lossy(&self.0.lock().unwrap()).into_owned()
    }
}

/// A host id of the shape consoles use: hex with letters in it.
fn host_id() -> String {
    (0..16u8).map(|i| format!("{:02X}", 0xa0 + i)).collect()
}

const NAME: &str = "Attic Box";

/// Answers SRCH as a console would, resting until a WAKEUP with the right credential arrives.
struct Responder {
    port: u16,
    awake: Arc<AtomicBool>,
    wakes: Arc<Mutex<Vec<String>>>,
    stop: Arc<AtomicBool>,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl Responder {
    fn start(awake: bool, credential: Option<String>) -> Self {
        let s = UdpSocket::bind("127.0.0.1:0").unwrap();
        s.set_read_timeout(Some(Duration::from_millis(5))).unwrap();
        let port = s.local_addr().unwrap().port();
        let awake = Arc::new(AtomicBool::new(awake));
        let wakes = Arc::new(Mutex::new(Vec::new()));
        let stop = Arc::new(AtomicBool::new(false));
        let (a, w, st) = (awake.clone(), wakes.clone(), stop.clone());
        let thread = std::thread::spawn(move || {
            let mut buf = [0u8; 2048];
            while !st.load(Ordering::Relaxed) {
                let Ok((n, from)) = s.recv_from(&mut buf) else { continue };
                let text = String::from_utf8_lossy(&buf[..n]).into_owned();
                if text.starts_with("SRCH * HTTP/1.1") {
                    let status = if a.load(Ordering::Relaxed) { "200 Ok" } else { "620 Server Standby" };
                    let reply = format!(
                        "HTTP/1.1 {status}\r\nhost-id:{}\r\nhost-type:PS5\r\nhost-name:{NAME}\r\n\
                         system-version:09000000\r\nhost-request-port:997\r\n\r\n",
                        host_id()
                    );
                    let _ = s.send_to(reply.as_bytes(), from);
                } else if text.starts_with("WAKEUP * HTTP/1.1") {
                    let got = text
                        .lines()
                        .find_map(|l| l.strip_prefix("user-credential:"))
                        .unwrap_or("")
                        .to_owned();
                    if credential.as_deref() == Some(got.as_str()) {
                        a.store(true, Ordering::Relaxed);
                    }
                    w.lock().unwrap().push(got);
                }
            }
        });
        Self { port, awake, wakes, stop, thread: Some(thread) }
    }
}

impl Drop for Responder {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        let _ = self.thread.take().map(|t| t.join());
    }
}

/// Every datagram aimed at loopback: SRCH and WAKEUP at the responder, /sess and the stream at the scripted
/// console, and no broadcast.
fn net(discovery_port: u16, console_ports: Option<(u16, u16, u16)>) -> Net {
    let profile =
        |p: discovery::Profile| discovery::Profile { port: discovery_port, wake_source_port: 0, ..p };
    Net {
        ps5: profile(discovery::PS5),
        ps4: profile(discovery::PS4),
        broadcast: [127, 0, 0, 1].into(),
        arm_broadcast: false,
        console_ports,
        // Long, so a loaded machine's late answer is not read as a console at rest. An answer ends the wait.
        awake_answer_wait: Duration::from_secs(10),
    }
}

fn temp_store(name: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("ripcord-lab-test-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&d);
    d
}

fn new_lab(name: &str, show: bool, net: Net) -> (Lab, Captured) {
    let captured = Captured::default();
    let out = Out::new(show, Box::new(captured.clone()), Box::new(captured.clone()));
    let lab = Lab {
        out,
        store: PairingStore::new(temp_store(name), Protection::Plain),
        net,
        random: lan::system_random,
        interactive: false,
    };
    (lab, captured)
}

fn args(text: &str) -> Vec<String> {
    text.split_whitespace().map(str::to_owned).collect()
}

fn run(lab: &mut Lab, line: &str) -> u8 {
    let a = args(line);
    lab.learn(&a);
    lab.run(&a)
}

fn record(host: &str, registration_key: &[u8]) -> PairedConsole {
    PairedConsole {
        host: host.into(),
        name: NAME.into(),
        console_id: host_id(),
        account_id: "1".into(),
        is_ps5: true,
        registration_key: registration_key.to_vec(),
        companion: console::COMPANION.to_vec(),
        device_id: vec![0x22; 16],
        login_pin: None,
        supports_gcm: false,
        rolled_token: None,
    }
}

#[test]
fn discover_lists_the_console_redacted_by_default_and_raw_with_the_flag() {
    let _serial = serial();
    let r = Responder::start(false, None);
    let (mut lab, out) = new_lab("discover", false, net(r.port, None));
    assert_eq!(run(&mut lab, "discover 127.0.0.1 --wait 2000"), 0, "{}", out.text());
    let text = out.text();
    assert!(text.contains("PS5  127.0.0.1"), "{text}");
    assert!(text.contains("resting"), "{text}");
    assert!(text.contains("<hostname>") && !text.contains(NAME), "the name is redacted: {text}");
    assert!(!text.contains(&host_id()), "the host id is redacted: {text}");

    let (mut lab, out) = new_lab("discover-raw", true, net(r.port, None));
    assert_eq!(run(&mut lab, "discover 127.0.0.1 --wait 2000 --ps5"), 0);
    let text = out.text();
    assert!(text.contains(NAME) && text.contains(&host_id()), "shown raw with the flag: {text}");

    // Broadcast, here aimed at loopback.
    let (mut lab, out) = new_lab("discover-bcast", false, net(r.port, None));
    assert_eq!(run(&mut lab, "discover --wait 1200"), 0, "{}", out.text());
}

#[test]
fn discover_with_nobody_there_says_so() {
    let _serial = serial();
    let quiet = UdpSocket::bind("127.0.0.1:0").unwrap();
    let port = quiet.local_addr().unwrap().port();
    let (mut lab, out) = new_lab("discover-none", false, net(port, None));
    assert_eq!(run(&mut lab, "discover 127.0.0.1 --wait 600"), 1);
    assert!(out.text().contains("no console answered"));
}

#[test]
fn wake_sends_the_records_credential_and_waits_for_awake() {
    let _serial = serial();
    let key = b"1a2b3c4d";
    let credential = discovery::wake_credential(key).unwrap();
    let r = Responder::start(false, Some(credential.clone()));
    let (mut lab, out) = new_lab("wake", false, net(r.port, None));
    lab.store.save(&record("127.0.0.1", key)).unwrap();
    assert_eq!(run(&mut lab, "wake 127.0.0.1 --timeout 10"), 0, "{}", out.text());
    assert!(r.awake.load(Ordering::Relaxed));
    assert_eq!(r.wakes.lock().unwrap().first(), Some(&credential));
    let text = out.text();
    assert!(text.contains("<hostname> is awake"), "{text}");
    assert!(!text.contains(&credential), "the credential is never printed: {text}");

    // Awake already: nothing is sent.
    assert_eq!(run(&mut lab, "wake 127.0.0.1"), 0);
    assert!(out.text().contains("already awake"));
    assert_eq!(r.wakes.lock().unwrap().len(), 1);

    // Not paired.
    assert_eq!(run(&mut lab, "wake 127.0.0.2"), 2);
    assert!(out.text().contains("run `protocol-lab pair` first"));
}

#[test]
fn pair_registers_with_the_pin_saves_the_record_and_prints_no_secret() {
    let _serial = serial();
    let pin = 87_654_321u32;
    let account = (1_000_000_000_000_000_000u64 + 777).to_string();
    let r = Responder::start(true, None);
    let c = LoopbackConsole::start(|s| s.regist_pin = pin);
    // With --show-identifiers, so the test also proves secrets stay out when identifiers are shown.
    let (mut lab, out) = new_lab("pair", true, net(r.port, Some(c.ports)));
    assert_eq!(run(&mut lab, &format!("pair 127.0.0.1 {pin} {account}")), 0, "{}", out.text());

    let (all, _) = lab.store.load().unwrap();
    assert_eq!(all.len(), 1);
    let rec = &all[0];
    assert_eq!(rec.registration_key, console::REGISTRATION_KEY);
    assert_eq!(rec.companion, console::COMPANION);
    assert_eq!((rec.name.as_str(), rec.console_id.as_str(), rec.is_ps5), (NAME, host_id().as_str(), true));
    assert_eq!(rec.device_id.len(), 16);
    assert_eq!(rec.account_id, account);

    let text = out.text();
    assert!(text.contains("paired with"), "{text}");
    let hex = |b: &[u8]| b.iter().map(|x| format!("{x:02x}")).collect::<String>();
    for secret in
        [pin.to_string(), account.clone(), hex(&console::REGISTRATION_KEY), hex(&console::COMPANION)]
    {
        assert!(!text.to_lowercase().contains(&secret), "a secret was printed: {text}");
    }

    // A wrong PIN decrypts to noise: refused, nothing saved over the good record.
    assert_eq!(run(&mut lab, &format!("pair 127.0.0.1 11111111 {account}")), 2);
    assert!(out.text().contains("not a pairing record"));
    assert_eq!(lab.store.load().unwrap().0[0].registration_key, console::REGISTRATION_KEY);

    // The stored pairings, and forgetting one.
    assert_eq!(run(&mut lab, "consoles"), 0);
    assert!(out.text().contains(&format!("PS5  127.0.0.1        {NAME}")));
    assert_eq!(run(&mut lab, "forget 127.0.0.1"), 0);
    assert!(lab.store.load().unwrap().0.is_empty());
    assert_eq!(run(&mut lab, "forget 127.0.0.1"), 1);
}

#[test]
fn pair_refuses_a_resting_console_and_a_bad_pin() {
    let _serial = serial();
    let r = Responder::start(false, None);
    let (mut lab, out) = new_lab("pair-resting", false, net(r.port, None));
    let account = (1_000_000_000_000_000_000u64 + 5).to_string();
    assert_eq!(run(&mut lab, &format!("pair 127.0.0.1 12345678 {account}")), 2);
    assert!(out.text().contains("is resting"), "{}", out.text());
    r.awake.store(true, Ordering::Relaxed);
    assert_eq!(run(&mut lab, &format!("pair 127.0.0.1 1234 {account}")), 2);
    assert!(out.text().contains("8 digits"));
}

#[test]
fn connect_streams_counts_frames_and_says_goodbye() {
    let _serial = serial();
    let r = Responder::start(true, None);
    let c = LoopbackConsole::start(|_| {});
    let (mut lab, out) = new_lab("connect", false, net(r.port, Some(c.ports)));
    lab.store.save(&record("127.0.0.1", &console::REGISTRATION_KEY)).unwrap();
    let code = run(&mut lab, "connect 127.0.0.1 --frames 5 --seconds 10");
    let text = out.text();
    assert_eq!(code, 0, "{text}");
    for expected in [
        "connecting to <hostname> (PS5, 127.0.0.1)",
        "stage StreamReady",
        "first picture",
        "stream 1280x720 H.264",
        "saying goodbye",
        "ended UserDisconnect",
        "goodbye sent: yes",
    ] {
        assert!(text.contains(expected), "{expected:?} missing: {text}");
    }
    let frames: u64 = text
        .lines()
        .find_map(|l| l.strip_prefix("frames: video "))
        .and_then(|l| l.split_whitespace().next())
        .and_then(|n| n.parse().ok())
        .unwrap();
    assert!(frames >= 5, "{text}");
    assert!(!text.contains(&host_id()));

    let deadline = std::time::Instant::now() + Duration::from_secs(2);
    while !c.state.lock().unwrap().disconnect_received && std::time::Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(5));
    }
    assert!(c.state.lock().unwrap().disconnect_received, "the goodbye reached the console");
}

#[test]
fn connect_answers_the_sign_in_gate_with_the_given_passcode() {
    let _serial = serial();
    let c = LoopbackConsole::start(|s| s.passcode = Some("4321".into()));
    let (mut lab, out) = new_lab("connect-pin", false, net(1, Some(c.ports)));
    lab.store.save(&record("127.0.0.1", &console::REGISTRATION_KEY)).unwrap();
    let code = run(&mut lab, "connect 127.0.0.1 --no-wake --frames 2 --passcode 4321");
    assert_eq!(code, 0, "{}", out.text());
    assert_eq!(c.state.lock().unwrap().login_attempts, 1);

    // Without one, and with no terminal to ask, the gate is declined and the run says how it ended.
    let c = LoopbackConsole::start(|s| s.passcode = Some("4321".into()));
    let (mut lab, out) = new_lab("connect-nopin", false, net(1, Some(c.ports)));
    lab.store.save(&record("127.0.0.1", &console::REGISTRATION_KEY)).unwrap();
    assert_eq!(run(&mut lab, "connect 127.0.0.1 --no-wake --frames 2"), 1);
    assert!(out.text().contains("SigninCancelled"), "{}", out.text());
}

#[test]
fn every_command_has_help_and_cloud_is_out_of_scope() {
    let _serial = serial();
    let (mut lab, out) = new_lab("help", false, Net::default());
    for c in ["help", "discover --help", "pair --help", "wake --help", "connect --help", "consoles --help"] {
        assert_eq!(run(&mut lab, c), 0, "{c}");
    }
    let text = out.text();
    assert!(text.contains("the engine has no cloud tier yet"));
    assert!(text.contains("--seconds <n>"));
    assert_eq!(run(&mut lab, "signin"), 2);
}

/// `connect --v2`: the first session keys from the bundled registration key and rolls the pairing's token;
/// the lab keeps the new token with the pairing, never prints it, and the next session keys from it. A
/// console that refuses the token sends the session back to v1, and the lab says so.
#[test]
fn connect_v2_keeps_the_rolled_token_with_the_pairing() {
    let _serial = serial();
    let r = Responder::start(true, None);
    let v2 = |s: &mut ripcord_net::testing::ScriptedLanConsole| {
        s.v2 = true;
        s.stream_version = ripcord_proto::takion::negotiator::V2_CLIENT_VERSION;
    };

    // The first session: no token yet, and the pairing doesn't record GCM, so --supports-gcm.
    let first = LoopbackConsole::start(v2);
    let (mut lab, out) = new_lab("connect-v2", false, net(r.port, Some(first.ports)));
    lab.store.save(&record("127.0.0.1", &console::REGISTRATION_KEY)).unwrap();
    let code = run(&mut lab, "connect 127.0.0.1 --v2 --supports-gcm --frames 3 --seconds 10");
    let text = out.text();
    assert_eq!(code, 0, "{text}");
    assert!(text.contains("control plane: v2") && text.contains("rolled the pairing's token"), "{text}");
    let rolled = first.state.lock().unwrap().v2_verify_key.expect("the console took a verify key");
    let (saved, _) = lab.store.load().unwrap();
    assert_eq!(saved[0].rolled_token.as_deref(), Some(&rolled[..]));
    assert!(saved[0].supports_gcm, "a session that ran v2 records that the console takes it");
    let hex: String = rolled.iter().map(|b| format!("{b:02x}")).collect();
    assert!(!text.to_lowercase().contains(&hex), "the token is never printed");

    // The second session: keyed from the kept token, no flag needed.
    let second = LoopbackConsole::start(|s| {
        v2(s);
        s.v2_token = rolled;
    });
    lab.net = net(r.port, Some(second.ports));
    let code = run(&mut lab, "connect 127.0.0.1 --v2 --frames 3 --seconds 10");
    assert_eq!(code, 0, "{}", out.text());
    assert!(second.state.lock().unwrap().v2_client_hmac_ok, "keyed from the rolled token");

    // A console out of step with the pairing's token: v1, and the lab says to pair again.
    let refusing = LoopbackConsole::start(|s| {
        v2(s);
        s.v2_refuse_token = true;
    });
    lab.net = net(r.port, Some(refusing.ports));
    run(&mut lab, "connect 127.0.0.1 --v2 --frames 3 --seconds 10");
    assert!(out.text().contains("fell back to v1; pair again"), "{}", out.text());
}

/// `pair --v2`: the request carries the v2 `RP-Hmac`, a v2 console answers `RP-SupportGcm`, the record keeps
/// it, and `connect --v2` then needs no `--supports-gcm`. Without `--v2` the same console pairs as v1.
#[test]
fn pair_v2_records_support_gcm_for_connect_v2() {
    let _serial = serial();
    let pin = 24_681_357u32;
    let account = (1_000_000_000_000_000_000u64 + 99).to_string();
    let r = Responder::start(true, None);
    let c = LoopbackConsole::start(|s| {
        s.regist_pin = pin;
        s.v2 = true;
        s.stream_version = ripcord_proto::takion::negotiator::V2_CLIENT_VERSION;
    });
    let (mut lab, out) = new_lab("pair-v2", false, net(r.port, Some(c.ports)));

    // v1 first: no RP-Hmac, no RP-SupportGcm.
    assert_eq!(run(&mut lab, &format!("pair 127.0.0.1 {pin} {account}")), 0, "{}", out.text());
    assert_eq!(c.state.lock().unwrap().regist_hmac_ok, None);
    assert!(!lab.store.load().unwrap().0[0].supports_gcm);

    // Then v2.
    assert_eq!(run(&mut lab, &format!("pair 127.0.0.1 {pin} {account} --v2")), 0, "{}", out.text());
    assert_eq!(
        c.state.lock().unwrap().regist_hmac_ok,
        Some(true),
        "RP-Hmac under the bundled key and the PIN"
    );
    assert!(lab.store.load().unwrap().0[0].supports_gcm);
    assert!(out.text().contains("a v2 pairing, ready for connect --v2"), "{}", out.text());

    // connect --v2 off the pairing alone.
    let code = run(&mut lab, "connect 127.0.0.1 --v2 --frames 3 --seconds 10");
    assert_eq!(code, 0, "{}", out.text());
    assert!(out.text().contains("control plane: v2"), "{}", out.text());
}
