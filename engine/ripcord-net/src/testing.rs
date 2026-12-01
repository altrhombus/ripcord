//! Test support: the scripted LAN console served on real loopback sockets, for this crate's tests and,
//! behind the `loopback-console` feature, for the C ABI's test exports. Never in a shipping engine.

use std::io::{ErrorKind, Read, Write};
use std::net::{TcpListener, TcpStream, UdpSocket};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

pub use ripcord_proto::testing::scripted_lan_console::{self as console, ScriptedLanConsole, Tcp};

/// A scripted LAN console on 127.0.0.1, on its own thread: TCP and the arm probe on one port, senkusha and
/// the stream on two more. Stopped when dropped.
pub struct LoopbackConsole {
    stop: Arc<AtomicBool>,
    /// The console's state, for a test's assertions.
    pub state: Arc<Mutex<ScriptedLanConsole>>,
    /// (control, senkusha, stream).
    pub ports: (u16, u16, u16),
    thread: Option<std::thread::JoinHandle<()>>,
}

impl LoopbackConsole {
    /// `configure` adjusts the scripted console before it starts answering.
    pub fn start(configure: impl FnOnce(&mut ScriptedLanConsole)) -> Self {
        // The arm probe's UDP port has the control port's number, and the OS picks a port for one protocol
        // only. On Windows the same number can be taken or reserved for the other (Hyper-V and WSL exclude
        // blocks of ports inside the dynamic range), so a refused pair is dropped and another tried, letting
        // TCP and UDP take turns choosing the number. The last refusal is kept for the panic.
        let mut last = String::new();
        let pair = (0..64).find_map(|attempt| {
            let bound = if attempt % 2 == 0 {
                TcpListener::bind("127.0.0.1:0").and_then(|listener| {
                    let port = listener.local_addr()?.port();
                    Ok((listener, port, UdpSocket::bind(("127.0.0.1", port))?))
                })
            } else {
                UdpSocket::bind("127.0.0.1:0").and_then(|arm| {
                    let port = arm.local_addr()?.port();
                    Ok((TcpListener::bind(("127.0.0.1", port))?, port, arm))
                })
            };
            bound.map_err(|e| last = format!("{e} ({:?})", e.kind())).ok()
        });
        let (listener, control, arm) =
            pair.unwrap_or_else(|| panic!("no loopback port free for both TCP and UDP in 64 tries: {last}"));
        let senkusha = UdpSocket::bind("127.0.0.1:0").unwrap();
        let stream = UdpSocket::bind("127.0.0.1:0").unwrap();
        let ports = (control, senkusha.local_addr().unwrap().port(), stream.local_addr().unwrap().port());
        for s in [&arm, &senkusha, &stream] {
            s.set_nonblocking(true).unwrap();
        }
        listener.set_nonblocking(true).unwrap();
        let stop = Arc::new(AtomicBool::new(false));
        let mut scripted = ScriptedLanConsole::new(true);
        configure(&mut scripted);
        let state = Arc::new(Mutex::new(scripted));
        let (stop2, state2) = (stop.clone(), state.clone());
        let thread = std::thread::spawn(move || {
            let mut tcp: Option<TcpStream> = None;
            let mut client_stream = None;
            let mut last_frame = Instant::now();
            let mut last_beat = Instant::now();
            let mut keyed = false;
            let mut buf = vec![0u8; 65_536];
            while !stop2.load(Ordering::Relaxed) {
                let mut c = state2.lock().unwrap();
                if let Ok((t, _)) = listener.accept() {
                    t.set_nonblocking(true).unwrap();
                    c.tcp_open();
                    tcp = Some(t);
                }
                if let Some(t) = tcp.as_mut() {
                    match t.read(&mut buf) {
                        Ok(0) => tcp = None,
                        Ok(n) => {
                            for out in c.on_tcp(&buf[..n]) {
                                match out {
                                    Tcp::Data(d) => {
                                        let _ = tcp.as_mut().map(|t| t.write_all(&d));
                                    }
                                    Tcp::Close => tcp = None,
                                }
                            }
                        }
                        Err(e) if e.kind() == ErrorKind::WouldBlock => {}
                        Err(_) => tcp = None,
                    }
                }
                for (sock, port) in [(&arm, 9295), (&senkusha, 9297), (&stream, 9296)] {
                    while let Ok((n, from)) = sock.recv_from(&mut buf) {
                        if port == 9296 {
                            client_stream = Some(from);
                        }
                        for reply in c.on_udp(port, &buf[..n]) {
                            let _ = sock.send_to(&reply, from);
                        }
                    }
                }
                // Once the stream is keyed, a keyframe every 20 ms.
                if let Some(to) = client_stream
                    && last_frame.elapsed() > Duration::from_millis(20)
                    && let Some(frame) = c.video_keyframe()
                {
                    last_frame = Instant::now();
                    keyed = true;
                    let _ = stream.send_to(&frame, to);
                }
                // The console starts every heartbeat exchange, about every 200 ms on a PS5 (cap48).
                if let Some(to) = client_stream
                    && keyed
                    && last_beat.elapsed() > Duration::from_millis(200)
                {
                    last_beat = Instant::now();
                    let _ = stream.send_to(&c.heartbeat(), to);
                }
                drop(c);
                std::thread::sleep(Duration::from_micros(500));
            }
        });
        Self { stop, state, ports, thread: Some(thread) }
    }
}

impl Drop for LoopbackConsole {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        let _ = self.thread.take().map(|t| t.join());
    }
}

/// What the loopback 9303 console saw.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct DgramReport {
    pub inits: usize,
    pub rgst_requests: usize,
    pub rgst_field_ok: bool,
    /// Each HTTP request's path, in order: `/sess/rgst`, `/sess/init` or `/sess/ctrl`.
    pub requests: Vec<String>,
}

/// The scripted 9303 console on a loopback socket, on its own thread: the association, /sess/init with a
/// nonce, /sess/ctrl, and the account route's /sess/rgst under `seed`. It offers no A/V leg.
pub struct LoopbackDgramConsole {
    stop: Arc<AtomicBool>,
    state: Arc<Mutex<ripcord_proto::testing::scripted_console::ScriptedConsole>>,
    pub port: u16,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl LoopbackDgramConsole {
    pub fn start(is_ps5: bool, seed: [u8; 16], nonce: [u8; 16]) -> std::io::Result<Self> {
        use ripcord_proto::testing::scripted_console::ScriptedConsole;
        let socket = UdpSocket::bind("127.0.0.1:0")?;
        socket.set_read_timeout(Some(Duration::from_millis(2)))?;
        let port = socket.local_addr()?.port();
        let mut console = ScriptedConsole::new();
        console.is_ps5 = is_ps5;
        console.account_seed = Some(seed);
        let nonce = ripcord_proto::base64::encode(&nonce);
        console.init_reply =
            Some(format!("HTTP/1.1 200 OK\r\nRP-Nonce: {nonce}\r\nContent-Length: 0\r\n\r\n").into_bytes());
        let stop = Arc::new(AtomicBool::new(false));
        let state = Arc::new(Mutex::new(console));
        let (stop2, state2) = (stop.clone(), state.clone());
        let thread = std::thread::spawn(move || {
            let mut buf = [0u8; 4096];
            while !stop2.load(Ordering::Relaxed) {
                if let Ok((n, from)) = socket.recv_from(&mut buf) {
                    let replies = state2.lock().unwrap().on_datagram(&buf[..n]);
                    for r in replies {
                        let _ = socket.send_to(&r, from);
                    }
                }
            }
        });
        Ok(Self { stop, state, port, thread: Some(thread) })
    }

    pub fn report(&self) -> DgramReport {
        let c = self.state.lock().unwrap();
        let path = |r: &Vec<u8>| {
            ["/sess/rgst", "/sess/init", "/sess/ctrl"]
                .into_iter()
                .find(|p| r.windows(p.len()).any(|w| w == p.as_bytes()))
                .unwrap_or("?")
                .to_string()
        };
        DgramReport {
            inits: c.inits,
            rgst_requests: c.rgst_requests,
            rgst_field_ok: c.rgst_field_ok,
            requests: c.requests.iter().map(path).collect(),
        }
    }
}

impl Drop for LoopbackDgramConsole {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        let _ = self.thread.take().map(|t| t.join());
    }
}

/// What the loopback discovery console saw.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct DiscoveryReport {
    /// SRCH probes in this console's own family's form.
    pub probes: usize,
    pub wakes: usize,
    pub awake: bool,
    /// The source port of the latest probe and of the latest wake, 0 before the first.
    pub probe_source_port: u16,
    pub wake_source_port: u16,
    /// The latest WAKEUP datagram, as it arrived.
    pub last_wake: Vec<u8>,
}

/// A console's discovery port on a loopback socket, on its own thread, for the hosts' discovery and wake
/// tests: it answers its family's SRCH probe as `HTTP/1.1 200 Ok` while awake and `620 Server Standby`
/// while resting, and a WAKEUP wakes it. Its identity is a placeholder: host-id `SCRIPTED-PS5` (or
/// `-PS4`), host-name `Scripted PS5`. With `answers` false it hears everything and says nothing, as an
/// unplugged console would.
pub struct LoopbackDiscoveryConsole {
    stop: Arc<AtomicBool>,
    state: Arc<Mutex<DiscoveryReport>>,
    pub port: u16,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl LoopbackDiscoveryConsole {
    pub fn start(is_ps5: bool, awake: bool, answers: bool) -> std::io::Result<Self> {
        use ripcord_proto::discovery;
        let profile = if is_ps5 { discovery::PS5 } else { discovery::PS4 };
        let socket = UdpSocket::bind("127.0.0.1:0")?;
        socket.set_read_timeout(Some(Duration::from_millis(2)))?;
        let port = socket.local_addr()?.port();
        let stop = Arc::new(AtomicBool::new(false));
        let state = Arc::new(Mutex::new(DiscoveryReport { awake, ..Default::default() }));
        let (stop2, state2) = (stop.clone(), state.clone());
        let probe = discovery::probe(&profile);
        let thread = std::thread::spawn(move || {
            let mut buf = [0u8; 2048];
            while !stop2.load(Ordering::Relaxed) {
                let Ok((n, from)) = socket.recv_from(&mut buf) else { continue };
                let data = &buf[..n];
                let mut s = state2.lock().unwrap();
                if data == probe.as_slice() {
                    s.probes += 1;
                    s.probe_source_port = from.port();
                    if answers {
                        let status = if s.awake { "200 Ok" } else { "620 Server Standby" };
                        let reply = format!(
                            "HTTP/1.1 {status}\r\nhost-id:SCRIPTED-{t}\r\nhost-type:{t}\r\nhost-name:Scripted {t}\r\n\
                             host-request-port:997\r\ndevice-discovery-protocol-version:{v}\r\n\
                             system-version:09000000\r\n\r\n",
                            t = profile.host_type,
                            v = profile.protocol_version,
                        );
                        let _ = socket.send_to(reply.as_bytes(), from);
                    }
                } else if data.starts_with(b"WAKEUP * HTTP/1.1\n") {
                    s.wakes += 1;
                    s.wake_source_port = from.port();
                    s.last_wake = data.to_vec();
                    s.awake = true;
                }
            }
        });
        Ok(Self { stop, state, port, thread: Some(thread) })
    }

    pub fn report(&self) -> DiscoveryReport {
        self.state.lock().unwrap().clone()
    }
}

impl Drop for LoopbackDiscoveryConsole {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        let _ = self.thread.take().map(|t| t.join());
    }
}
