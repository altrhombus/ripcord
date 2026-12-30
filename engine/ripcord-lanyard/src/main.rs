//! The `lanyard-lab` CLI. See the crate README for commands.

use std::net::UdpSocket;
use std::time::Duration;

use ripcord_lanyard::connect::{ConnectRequest, ConnectionHeader};
use ripcord_lanyard::crypto::StubCrypto;
use ripcord_lanyard::discovery::{self, DiscoveryRequest, DiscoveryResponse};

fn hex(b: &[u8]) -> String {
    b.iter().map(|x| format!("{x:02x}")).collect()
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let cmd = args.first().map(String::as_str).unwrap_or("help");
    match cmd {
        "probe-bytes" => println!("{}", hex(&DiscoveryRequest::default().to_bytes())),
        "connect-bytes" => connect_bytes(),
        "discover" => discover(&args[1..]),
        "wake" => wake(&args[1..]),
        _ => eprintln!(
            "usage: lanyard-lab <probe-bytes|discover [targets...]|wake <id> [targets...]|connect-bytes>"
        ),
    }
}

/// Send the probe to each target (or the multicast group) and print any discovery responses.
fn discover(targets: &[String]) {
    let probe = DiscoveryRequest::default().to_bytes();
    let dests: Vec<String> = if targets.is_empty() {
        vec![format!("{}:{}", discovery::MULTICAST, discovery::PORT)]
    } else {
        targets.iter().map(|t| format!("{t}:{}", discovery::PORT)).collect()
    };
    let sock = UdpSocket::bind("0.0.0.0:0").expect("bind");
    sock.set_read_timeout(Some(Duration::from_secs(4))).ok();
    sock.set_broadcast(true).ok();
    for d in &dests {
        if let Err(e) = sock.send_to(&probe, d) {
            eprintln!("send to {d}: {e}");
        }
    }
    let mut buf = [0u8; 2048];
    while let Ok((n, from)) = sock.recv_from(&mut buf) {
        match DiscoveryResponse::parse(&buf[..n]) {
            Some(r) => println!(
                "{from}: name={} device_id={} device_type={} cert={}B",
                String::from_utf8_lossy(&r.name),
                String::from_utf8_lossy(&r.device_id),
                r.device_type,
                r.certificate.len()
            ),
            None => println!("{from}: {n}B, not a discovery response"),
        }
    }
}

/// Broadcast a wake for the given device id. (Our own console does not honor this; see the spec.)
fn wake(args: &[String]) {
    let Some(id) = args.first() else {
        eprintln!("usage: lanyard-lab wake <device-id> [targets...]");
        return;
    };
    let pkt = discovery::build_wake(id.as_bytes(), 0);
    let sock = UdpSocket::bind("0.0.0.0:0").expect("bind");
    sock.set_broadcast(true).ok();
    let dests: Vec<String> = if args.len() > 1 {
        args[1..].iter().map(|t| format!("{t}:{}", discovery::PORT)).collect()
    } else {
        vec![format!("255.255.255.255:{}", discovery::PORT)]
    };
    for d in &dests {
        sock.send_to(&pkt, d).map(|_| println!("wake sent to {d}")).ok();
    }
}

/// Build a connect request and show it stops at the crypto seam.
fn connect_bytes() {
    let req = ConnectRequest {
        message_type: 0,
        version: 2,
        device_id: vec![0u8; 16],
        client_public_key: vec![0u8; 65],
        iv: vec![0u8; 16],
        user_hash: b"<user-hash>".to_vec(),
        xsts_token: b"<xsts-token>".to_vec(),
        sequence: Some((0, 0, 0)),
    };
    let unprotected = req.unprotected_payload();
    let header = ConnectionHeader {
        message_type: req.message_type,
        unprotected_len: unprotected.len() as u16,
        protected_len: 0,
        version: req.version,
    };
    println!("header:      {}", hex(&header.to_bytes()));
    println!("unprotected: {}", hex(&unprotected));
    match req.build(&StubCrypto) {
        Ok(msg) => println!("message:     {}", hex(&msg)),
        Err(e) => println!("protected:   unavailable ({e})"),
    }
}
