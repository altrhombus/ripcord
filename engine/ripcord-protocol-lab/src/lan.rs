//! The LAN commands: discover, wake, pair and connect, on `ripcord-net` and `ripcord-proto`. The lab owns
//! only the sockets the engine leaves to its host (discovery and wake, as the Mac's `LANDiscovery` and
//! `LANWake` do) and the printing; every datagram's bytes and every protocol decision are the engine's.
//!
//! Nothing here speaks to anything but the console the person named, or the LAN's broadcast address for
//! a discovery with no host given (PRIVACY.md).

use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket};
use std::sync::mpsc;
use std::time::{Duration, Instant};

use ripcord_net::pairing::{PinError, PinParams, register_pin};
use ripcord_net::{
    Answer, Client, Commands, Config, EndReason, Event, Host, LogLevel, Pairing, Route, Stage, Stats,
};
use ripcord_proto::RandomSource;
use ripcord_proto::crypto::ecdh::RustCryptoEcdh;
use ripcord_proto::discovery::{self, Profile};
use ripcord_proto::sess::account_id;
use ripcord_proto::sess::regist::{self, RegistError};

use crate::redact::Out;
use crate::store::{PairedConsole, PairingStore};

/// The ports and addresses a command uses. [`Net::default`] is the console's; only a test changes them,
/// to aim every datagram at a loopback console.
#[derive(Clone, Debug)]
pub struct Net {
    pub ps5: Profile,
    pub ps4: Profile,
    /// Where a discovery with no host goes.
    pub broadcast: Ipv4Addr,
    /// The arm probe's broadcast copy (registration and connect). Off keeps a test on the machine.
    pub arm_broadcast: bool,
    /// (control, senkusha, stream); `None` is the engine's own ports.
    pub console_ports: Option<(u16, u16, u16)>,
}

impl Default for Net {
    fn default() -> Self {
        Self {
            ps5: discovery::PS5,
            ps4: discovery::PS4,
            broadcast: Ipv4Addr::BROADCAST,
            arm_broadcast: true,
            console_ports: None,
        }
    }
}

impl Net {
    fn profile(&self, is_ps5: bool) -> &Profile {
        if is_ps5 { &self.ps5 } else { &self.ps4 }
    }
}

/// The platform CSPRNG. A refusal is fatal: a refused draw must never become key material.
pub fn system_random() -> RandomSource {
    Box::new(|b: &mut [u8]| getrandom::fill(b).expect("the platform CSPRNG refused"))
}

/// What a console said about itself, and where from.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Found {
    pub console: discovery::Console,
    pub address: Ipv4Addr,
}

impl Found {
    pub fn is_ps5(&self) -> bool {
        self.console.host_type != "PS4"
    }
}

pub fn parse_ipv4(text: &str) -> Result<Ipv4Addr, String> {
    text.parse::<Ipv4Addr>().map_err(|_| format!("{text:?} is not an IPv4 address"))
}

const RESEND: Duration = Duration::from_millis(500);

/// Searches until `wait` has passed, or every one of `hosts` has answered. With no hosts the probe is
/// broadcast; with hosts it goes to each directly, which is the only thing that reaches a console on a
/// network that filters broadcast. The probe repeats every half second for the whole window, and replies
/// are de-duplicated by host id (the Mac lab's `LANDiscovery.search`).
pub fn search(
    net: &Net,
    families: &[bool],
    hosts: &[Ipv4Addr],
    wait: Duration,
) -> Result<Vec<Found>, String> {
    let s = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)).map_err(|e| format!("socket: {e}"))?;
    s.set_broadcast(true).map_err(|e| format!("SO_BROADCAST: {e}"))?;
    let mut datagrams = Vec::new();
    for &is_ps5 in families {
        let profile = net.profile(is_ps5);
        let probe = discovery::probe(profile);
        if hosts.is_empty() {
            datagrams.push((probe, SocketAddrV4::new(net.broadcast, profile.port)));
        } else {
            for &h in hosts {
                datagrams.push((probe.clone(), SocketAddrV4::new(h, profile.port)));
            }
        }
    }
    let mut found: Vec<Found> = Vec::new();
    let deadline = Instant::now() + wait;
    let mut next_send = Instant::now();
    let mut buf = [0u8; 2048];
    while Instant::now() < deadline {
        if !hosts.is_empty() && hosts.iter().all(|h| found.iter().any(|f| f.address == *h)) {
            break;
        }
        if Instant::now() >= next_send {
            for (probe, to) in &datagrams {
                // A host that cannot be reached is reported by its silence, as a lost datagram would be.
                let _ = s.send_to(probe, *to);
            }
            next_send = Instant::now() + RESEND;
        }
        let until = deadline.min(next_send).saturating_duration_since(Instant::now());
        s.set_read_timeout(Some(until.max(Duration::from_millis(1)))).map_err(|e| e.to_string())?;
        let Ok((n, from)) = s.recv_from(&mut buf) else { continue };
        let (SocketAddr::V4(from), Some(console)) = (from, discovery::parse_reply(&buf[..n])) else {
            continue;
        };
        let reply = Found { console, address: *from.ip() };
        found.retain(|f| f.console.host_id != reply.console.host_id);
        found.push(reply);
    }
    found.sort_by(|a, b| (&a.console.host_name, a.address).cmp(&(&b.console.host_name, b.address)));
    Ok(found)
}

/// Sends one WAKEUP from the vendor's source port where it can be bound, an ephemeral one otherwise (a
/// wake from the wrong port is likelier to work than none). Nothing answers a WAKEUP. `true` when it went
/// out from the vendor's port.
pub fn send_wake(net: &Net, console: &PairedConsole, to: Ipv4Addr) -> Result<bool, String> {
    let profile = net.profile(console.is_ps5);
    let credential = discovery::wake_credential(&console.registration_key)
        .ok_or("the pairing record has no usable registration key to wake with")?;
    let payload = discovery::wake(profile, &credential);
    let (s, vendor) = match UdpSocket::bind((Ipv4Addr::UNSPECIFIED, profile.wake_source_port)) {
        Ok(s) => (s, profile.wake_source_port != 0),
        Err(_) => (UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)).map_err(|e| format!("socket: {e}"))?, false),
    };
    s.send_to(&payload, SocketAddrV4::new(to, profile.port)).map_err(|e| format!("send: {e}"))?;
    Ok(vendor)
}

/// How a wake went.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Woken {
    AlreadyAwake,
    Woke { wakes_sent: u32, from_vendor_port: bool },
}

/// Wakes the console if it is resting, and waits until it reports awake: discovery until it answers 200,
/// a WAKEUP every five seconds meanwhile, since nothing confirms one arrived (the Mac's `wakeIfResting`;
/// the PS3 measured 12.3 s from wake to answering, so the default budget is 30 s).
pub fn wake_if_resting(net: &Net, console: &PairedConsole, timeout: Duration) -> Result<Woken, String> {
    let to = parse_ipv4(&console.host)?;
    let started = Instant::now();
    let mut last_wake: Option<Instant> = None;
    let mut sent = 0;
    let mut vendor = false;
    while started.elapsed() < timeout {
        let answer = search(net, &[console.is_ps5], &[to], Duration::from_millis(800))?;
        if answer.first().is_some_and(|f| f.console.is_awake) {
            return Ok(if sent == 0 {
                Woken::AlreadyAwake
            } else {
                Woken::Woke { wakes_sent: sent, from_vendor_port: vendor }
            });
        }
        if last_wake.is_none_or(|t| t.elapsed() >= Duration::from_secs(5)) {
            vendor = send_wake(net, console, to)?;
            sent += 1;
            last_wake = Some(Instant::now());
        }
    }
    Err(format!("the console did not wake within {} s", timeout.as_secs()))
}

/// This machine's address on the interface that routes to `console`: what the console expects in the
/// registration's HOST header. Connecting a UDP socket consults the routing table and sends nothing.
pub fn local_address_toward(console: Ipv4Addr) -> Result<Ipv4Addr, String> {
    let s = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)).map_err(|e| format!("socket: {e}"))?;
    s.connect((console, regist::PORT)).map_err(|e| format!("no route to the console: {e}"))?;
    match s.local_addr().map_err(|e| e.to_string())? {
        SocketAddr::V4(a) => Ok(*a.ip()),
        SocketAddr::V6(_) => Err("no IPv4 route to the console".to_owned()),
    }
}

/// What a PIN pairing needs from the person.
pub struct PairRequest<'a> {
    pub host: Ipv4Addr,
    pub pin: &'a str,
    pub account_id: &'a str,
    /// From discovery; a test that has none supplies them.
    pub is_ps5: bool,
    pub name: String,
    pub console_id: String,
    /// Pair as v2: send the PIN registration's `RP-Hmac` and record the console's `RP-SupportGcm`.
    pub v2: bool,
}

/// The eight digits the console shows, or why not.
pub fn parse_pin(pin: &str) -> Result<u32, String> {
    let digits: String = pin.chars().filter(|c| !c.is_whitespace()).collect();
    if digits.len() != 8 || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return Err("the PIN must be the 8 digits the console shows".to_owned());
    }
    digits.parse().map_err(|_| "the PIN must be the 8 digits the console shows".to_owned())
}

/// Registers with the PIN on TCP 9295 and returns the record to keep. Neither the PIN nor anything in the
/// record is printed by this function or its callers.
pub fn pair(
    net: &Net,
    req: &PairRequest,
    random: &mut RandomSource,
) -> Result<(PairedConsole, bool), String> {
    let passcode = parse_pin(req.pin)?;
    let account = account_id::normalise(req.account_id)
        .map_err(|r| format!("the account id is not usable: {}", r.text()))?;
    let client_ip = local_address_toward(req.host)?;
    let mut params =
        PinParams::new(req.host.octets(), req.is_ps5, &account, passcode, &client_ip.to_string());
    if let Some((control, _, _)) = net.console_ports {
        params.port = control;
    }
    params.arm_broadcast = net.arm_broadcast;
    params.v2 = req.v2;
    let outcome = register_pin(&params, random);
    let armed = if outcome.saw_arm_reply { "answered" } else { "NOT answered" };
    let record = outcome.result.map_err(|e| {
        let why = match e {
            PinError::Connect => "TCP 9295 was refused or unreachable".to_owned(),
            PinError::Send => "the request could not be sent".to_owned(),
            PinError::NoReply => "the console connected, then said nothing".to_owned(),
            PinError::NoRandom => "the system's random source refused; nothing was sent".to_owned(),
            PinError::Regist(RegistError::BadParams) => "a parameter was refused before sending".to_owned(),
            PinError::Regist(RegistError::Malformed) => "the console's answer was malformed".to_owned(),
            PinError::Regist(RegistError::Refused { status, reason }) => {
                format!(
                    "the console refused: HTTP {status}{}",
                    reason.map_or(String::new(), |r| format!(", reason {r}"))
                )
            }
            PinError::Regist(RegistError::BadRecord) => {
                "the answer was not a pairing record (a wrong PIN?)".to_owned()
            }
        };
        format!("pairing failed: {why}; the arm probe was {armed}")
    })?;
    let mut device_id = vec![0u8; 16];
    random(&mut device_id);
    let console = PairedConsole {
        host: req.host.to_string(),
        name: req.name.clone(),
        console_id: req.console_id.clone(),
        account_id: account,
        is_ps5: record.is_ps5,
        registration_key: record.registration_key,
        companion: record.companion.to_vec(),
        device_id,
        login_pin: None,
        supports_gcm: record.supports_gcm,
        rolled_token: None,
    };
    Ok((console, outcome.saw_arm_reply))
}

/// What a connect is told.
#[derive(Clone, Debug)]
pub struct ConnectOptions {
    /// How long to stream once the stream is ready.
    pub seconds: f64,
    /// Stop after this many video frames instead, when given.
    pub frames: Option<u64>,
    pub bitrate_kbps: Option<i32>,
    pub fps: Option<i32>,
    /// 1080p rather than 720p.
    pub full_hd: bool,
    pub allow_hevc: bool,
    /// The login passcode for the first attempt; a refusal is not retried with the same one.
    pub passcode: Option<String>,
    /// Ask on the terminal when the console wants a passcode and none was given.
    pub prompt_passcode: bool,
    /// Ask the console to rest as part of the goodbye.
    pub rest_after: bool,
    /// Ask for the v2 control plane (docs/protocol/ps5-v2-control-plane.md). Opt-in; never streamed [X].
    pub v2: bool,
    /// Treat the console as taking v2 (`RP-SupportGcm`) although the pairing doesn't record it [X].
    pub supports_gcm: bool,
    /// Print the engine's debug log lines too.
    pub verbose: bool,
}

impl Default for ConnectOptions {
    fn default() -> Self {
        Self {
            seconds: 20.0,
            frames: None,
            bitrate_kbps: None,
            fps: None,
            full_hd: false,
            allow_hevc: false,
            passcode: None,
            prompt_passcode: false,
            rest_after: false,
            v2: false,
            supports_gcm: false,
            verbose: false,
        }
    }
}

/// What a connect measured.
#[derive(Clone, Debug, Default)]
pub struct Report {
    pub stage: Option<Stage>,
    pub end: Option<EndReason>,
    pub first_picture: Option<Duration>,
    pub stream_ready: Option<Duration>,
    pub video_frames: u64,
    pub keyframes: u64,
    pub audio_frames: u64,
    pub last_stats: Option<Stats>,
    pub goodbye_sent: bool,
    pub console_reason: Option<String>,
    /// The session ran the v2 control plane.
    pub control_v2: bool,
    /// v2: the token this session rolled to, once the console accepted it. The caller keeps it with the
    /// pairing; it is never printed.
    pub v2_next_token: Option<[u8; 16]>,
    /// v2: the console refused the pairing's token, and the session fell back to v1.
    pub v2_token_desync: bool,
}

struct LabHost<'a> {
    out: &'a mut Out,
    options: &'a ConnectOptions,
    started: Instant,
    report: Report,
    last_stats_print: Option<Instant>,
    streaming_since: Option<Instant>,
    disconnect: bool,
    passcode_used: bool,
    prompt: Option<mpsc::Receiver<String>>,
}

impl LabHost<'_> {
    fn stamp(&self) -> String {
        format!("{:7.2}s", self.started.elapsed().as_secs_f64())
    }
}

impl Host for LabHost<'_> {
    fn event(&mut self, event: Event) {
        let t = self.stamp();
        match event {
            Event::Log(level, line) => {
                if level != LogLevel::Debug || self.options.verbose {
                    self.out.warn(&format!("  engine {level:?}: {line}"));
                }
            }
            Event::Stage(s) => {
                self.out.say(&format!("{t}  stage {s:?}"));
                if s == Stage::StreamReady && self.report.stream_ready.is_none() {
                    self.report.stream_ready = Some(self.started.elapsed());
                    self.streaming_since = Some(Instant::now());
                }
            }
            Event::StreamInfo { width, height, hevc, .. } => {
                let codec = if hevc { "HEVC" } else { "H.264" };
                self.out.say(&format!("{t}  stream {width}x{height} {codec}"));
            }
            Event::Video { keyframe, .. } => {
                if self.report.first_picture.is_none() {
                    let d = self.started.elapsed();
                    self.report.first_picture = Some(d);
                    self.out.say(&format!("{t}  first picture ({} ms after start)", d.as_millis()));
                }
                self.report.video_frames += 1;
                if keyframe {
                    self.report.keyframes += 1;
                }
            }
            Event::Audio(_) => self.report.audio_frames += 1,
            Event::Stats(s) => {
                let due = self.last_stats_print.is_none_or(|l| l.elapsed() >= Duration::from_secs(1));
                if due {
                    self.last_stats_print = Some(Instant::now());
                    self.out.say(&format!(
                        "{t}  {} kb/s  video {} (key {})  audio {}  lost {}/{}  rtt {:.1} ms  idr {}",
                        s.kbps,
                        s.video_frames,
                        s.keyframes,
                        s.audio_frames,
                        s.packets_lost,
                        s.packets_received,
                        s.rtt_ms,
                        s.idr_requests
                    ));
                }
                self.report.last_stats = Some(s);
            }
            Event::Ended(r) => {
                self.report.end = Some(r);
                self.out.say(&format!("{t}  ended: {r:?}"));
            }
            Event::PasscodeWanted { retry } => {
                self.out
                    .say(&format!("{t}  the console asks for its login passcode (refusals so far: {retry})"));
            }
            // Rendezvous only; the LAN route never raises them.
            Event::ControlLegReady(_) | Event::MediaWanted(_) => {}
        }
    }

    fn passcode(&mut self, retry: u32) -> Answer<String> {
        // A given passcode is offered once: offering a refused one again only spends the console's budget.
        if let Some(p) = &self.options.passcode
            && !self.passcode_used
            && retry == 0
        {
            self.passcode_used = true;
            return Answer::Ready(p.clone());
        }
        if !self.options.prompt_passcode {
            return Answer::GiveUp;
        }
        // Read on another thread: the session must keep being serviced while a person types.
        let rx = match self.prompt.take() {
            Some(rx) => rx,
            None => {
                self.out.prompt(if retry == 0 { "passcode: " } else { "refused; passcode again: " });
                let (tx, rx) = mpsc::channel();
                std::thread::spawn(move || {
                    let mut line = String::new();
                    let _ = std::io::stdin().read_line(&mut line);
                    let _ = tx.send(line.trim().to_owned());
                });
                rx
            }
        };
        match rx.try_recv() {
            Ok(digits) if !digits.is_empty() => Answer::Ready(digits),
            Ok(_) | Err(mpsc::TryRecvError::Disconnected) => Answer::GiveUp,
            Err(mpsc::TryRecvError::Empty) => {
                self.prompt = Some(rx);
                Answer::Pending
            }
        }
    }

    fn commands(&mut self) -> Commands {
        if !self.disconnect {
            let by_time = self
                .streaming_since
                .is_some_and(|s| s.elapsed().as_secs_f64() >= self.options.seconds.max(0.0));
            let by_frames = self.options.frames.is_some_and(|n| self.report.video_frames >= n);
            if by_time || by_frames {
                self.disconnect = true;
                let t = self.stamp();
                self.out.say(&format!(
                    "{t}  saying goodbye{}",
                    if self.options.rest_after { " (and rest)" } else { "" }
                ));
            }
        }
        Commands { disconnect: self.disconnect, rest_console: self.options.rest_after, ..Default::default() }
    }
}

/// The LAN connect sequence to streaming, then `seconds` (or `frames`) of counting, then the goodbye.
/// Nothing is decoded or rendered. `device_id` is the record's RP-Did.
pub fn connect(
    net: &Net,
    console: &PairedConsole,
    options: &ConnectOptions,
    out: &mut Out,
    random: RandomSource,
) -> Result<Report, String> {
    let address = parse_ipv4(&console.host)?;
    let companion: [u8; 16] =
        console.companion.as_slice().try_into().map_err(|_| "the pairing record's RP-Key is not 16 bytes")?;
    let mut pairing = Pairing::new(console.is_ps5, console.registration_key.clone(), companion);
    pairing.login_pin = console.login_pin.clone();
    pairing.supports_gcm = console.supports_gcm || options.supports_gcm;
    pairing.rolled_token = console.rolled_token.as_deref().and_then(|t| <[u8; 16]>::try_from(t).ok());
    let mut cfg = Config::new(Route::Local, address.octets(), pairing, console.device_id.clone());
    cfg.control_v2 = options.v2;
    cfg.os_version = crate::vectors::host_os_version();
    if cfg.os_version == (0, 0) {
        cfg.os_version = (10, 0);
    }
    if options.full_hd {
        (cfg.width, cfg.height) = (1920, 1080);
    }
    if let Some(b) = options.bitrate_kbps {
        cfg.bitrate_kbps = b;
    }
    if let Some(f) = options.fps {
        cfg.fps = f;
    }
    cfg.allow_hevc = options.allow_hevc;
    cfg.arm_broadcast = net.arm_broadcast;
    if let Some(ports) = net.console_ports {
        (cfg.control_port, cfg.senkusha_port, cfg.stream_port) = ports;
    }

    let mut client = Client::new(cfg, Box::new(RustCryptoEcdh), random);
    let mut host = LabHost {
        out,
        options,
        started: Instant::now(),
        report: Report::default(),
        last_stats_print: None,
        streaming_since: None,
        disconnect: false,
        passcode_used: false,
        prompt: None,
    };
    let stage = client.connect(&mut host);
    if stage >= Stage::StreamReady && host.streaming_since.is_none() {
        host.streaming_since = Some(Instant::now());
    }
    while client.pump(&mut host, Duration::from_millis(5)) {}
    let outcome = client.outcome();
    let mut report = host.report;
    report.stage = outcome.stage.or(Some(client.stage()));
    report.end = report.end.or(outcome.end_reason);
    report.goodbye_sent = outcome.disconnect_sent;
    report.console_reason = outcome.console_disconnect_reason.clone();
    report.control_v2 = outcome.control_v2;
    report.v2_next_token = outcome.v2_next_token;
    report.v2_token_desync = outcome.v2_token_desync;
    if let Some(rtt) = outcome.version_rtt_ms {
        host.out.say(&format!("senkusha version round trip {rtt} ms"));
    }
    if let Some(echo) = outcome.echo_rtt_us {
        host.out.say(&format!("senkusha echo least round trip {:.2} ms", echo as f64 / 1000.0));
    }
    Ok(report)
}

/// The summary lines a connect ends with.
pub fn summary(report: &Report) -> Vec<String> {
    let ms = |d: Option<Duration>| d.map_or("never".to_owned(), |d| format!("{} ms", d.as_millis()));
    let mut lines = vec![
        format!(
            "reached {:?}; ended {}",
            report.stage.unwrap_or(Stage::Idle),
            report.end.map_or("without a reason".to_owned(), |e| format!("{e:?}"))
        ),
        format!(
            "stream ready after {}; first picture after {}",
            ms(report.stream_ready),
            ms(report.first_picture)
        ),
        format!(
            "frames: video {} (key {}), audio {}",
            report.video_frames, report.keyframes, report.audio_frames
        ),
    ];
    if let Some(s) = &report.last_stats {
        let total = s.packets_received + s.packets_lost;
        let pct = if total == 0 { 0.0 } else { s.packets_lost as f64 * 100.0 / total as f64 };
        lines.push(format!(
            "loss: {} of {} packets ({pct:.2}%); rtt {:.1} ms; verify dropped {}",
            s.packets_lost, total, s.rtt_ms, s.verify_dropped
        ));
    } else {
        lines.push("loss and rtt: no statistics window completed".to_owned());
    }
    lines.push(format!("goodbye sent: {}", if report.goodbye_sent { "yes" } else { "no" }));
    if report.control_v2 {
        lines.push("control plane: v2 [X: never streamed on hardware]".to_owned());
    }
    if report.v2_token_desync {
        lines.push(
            "v2: the console refused the pairing's token, so the session fell back to v1; pair again"
                .to_owned(),
        );
    }
    if let Some(r) = &report.console_reason {
        lines.push(format!("the console's reason: {r}"));
    }
    lines
}

/// Whether a connect counts as a success: it streamed, and it ended because we said goodbye.
pub fn succeeded(report: &Report) -> bool {
    report.video_frames > 0 && report.end == Some(EndReason::UserDisconnect)
}

/// The record for `host`, or a message saying to pair first.
pub fn paired(store: &PairingStore, out: &mut Out, host: &str) -> Result<PairedConsole, String> {
    let (all, problems) = store.load()?;
    for p in problems {
        out.warn(&format!("note: {p}"));
    }
    all.into_iter()
        .find(|c| c.host == host)
        .ok_or_else(|| format!("no paired console at {host}; run `protocol-lab pair` first"))
}
