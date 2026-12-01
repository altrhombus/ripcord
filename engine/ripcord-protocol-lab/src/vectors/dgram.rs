//! dgram-transport.kat: transcripts of the account route's 9303 association driven through synthetic
//! exchanges. Ported from `LabDatagramVectors.cs`. Each step records the operation, the phase after it,
//! the datagrams the association sent and the events it raised. Every peer datagram is built here from
//! the engine's own wire codecs; the ids count up from 1 and from 101, the peer is a documentation
//! address, and the random source counts up from 0x40.

use ripcord_proto::dgram::assoc::{self, Addressing, Association};
use ripcord_proto::dgram::wire::{self, Prelude};

use super::{Kat, VectorFile, hex, hex_or_dash};

const OUR_ID: [u8; 20] = ids(1);
const PEER_ID: [u8; 20] = ids(101);
/// RFC 5737 TEST-NET-1, on the account route's port.
const PEER_ADDRESS: [u8; 4] = [192, 0, 2, 7];
const PEER_PORT: u16 = 9303;

const fn ids(first: u8) -> [u8; 20] {
    let mut out = [0u8; 20];
    let mut i = 0;
    while i < 20 {
        out[i] = first + i as u8;
        i += 1;
    }
    out
}

pub(super) fn dgram_transport() -> Result<VectorFile, String> {
    let mut k = Kat::new();
    k.line("# ripcord account-route datagram transport (UDP 9303) association transcripts");
    k.generated_by();
    k.line("# from HalyardControlAssociation with a counting random source (bytes from 0x40).");
    k.line("# DO NOT EDIT - regenerate.");
    k.line("#");
    k.line("# assoc <name> <localId> <peerId> <peerAddress> <peerPort>   starts a fresh association");
    k.line("# step <op> <arg> <phase> <sends> <events>");
    k.line("#   op:     open retry openconn reopen closeconn send recv clear");
    k.line("#   arg:    hex for send/recv, the word count for openconn, else '-'");
    k.line("#   sends:  comma-separated hex datagrams, or '-'");
    k.line("#   events: comma-separated: established opened:<0|1> data:<hex> closed unhandled, or '-'");
    k.line("version 1");
    k.blank();

    let mut steps = initiator(Transcript::new(&mut k, "initiator"))?;
    steps += responder(Transcript::new(&mut k, "responder"));
    steps += wrap(Transcript::new(&mut k, "wrap"))?;
    Ok(k.finish("dgram-transport.kat", format!("  steps={steps}")))
}

/// The counting random source: successive bytes from 0x40.
fn counting_random() -> ripcord_proto::RandomSource {
    let mut next = 0x40u8;
    Box::new(move |out: &mut [u8]| {
        for b in out {
            *b = next;
            next = next.wrapping_add(1);
        }
    })
}

struct Transcript<'k> {
    kat: &'k mut Kat,
    association: Association,
    steps: usize,
}

impl<'k> Transcript<'k> {
    fn new(kat: &'k mut Kat, name: &str) -> Self {
        kat.line(format!(
            "assoc {name} {} {} {} {PEER_PORT}",
            hex(&OUR_ID),
            hex(&PEER_ID),
            hex(&PEER_ADDRESS)
        ));
        let association = Association::new(counting_random(), OUR_ID, PEER_ID, PEER_ADDRESS, PEER_PORT);
        Self { kat, association, steps: 0 }
    }

    /// Runs one operation and records it; returns what the association sent.
    fn step(&mut self, op: &str, arg: &str, action: impl FnOnce(&mut Association)) -> Vec<Vec<u8>> {
        let a = &mut self.association;
        action(a);
        let sent: Vec<Vec<u8>> = std::iter::from_fn(|| a.poll_transmit()).collect();
        let events: Vec<String> = std::iter::from_fn(|| a.poll_event()).map(|e| event_name(&e)).collect();
        let sends = if sent.is_empty() {
            "-".to_owned()
        } else {
            sent.iter().map(|d| hex(d)).collect::<Vec<_>>().join(",")
        };
        let events = if events.is_empty() { "-".to_owned() } else { events.join(",") };
        self.kat.line(format!("step {op} {arg} {} {sends} {events}", phase_name(a.phase())));
        self.steps += 1;
        sent
    }

    fn first(
        &mut self,
        op: &str,
        arg: &str,
        action: impl FnOnce(&mut Association),
    ) -> Result<Vec<u8>, String> {
        self.step(op, arg, action).into_iter().next().ok_or_else(|| format!("{op} sent nothing"))
    }

    fn recv(&mut self, datagram: &[u8]) {
        self.step("recv", &hex_or_dash(datagram), |a| a.on_datagram(datagram));
    }

    fn send(&mut self, payload: &[u8]) {
        // A refused send is part of the transcript: it shows as no datagram.
        self.step("send", &hex_or_dash(payload), |a| {
            let _ = a.send(payload);
        });
    }

    fn clear(&mut self) {
        self.step("clear", "-", Association::clear_inbound);
    }

    fn end(self) -> usize {
        self.kat.blank();
        self.steps
    }
}

fn phase_name(p: assoc::Phase) -> &'static str {
    match p {
        assoc::Phase::Idle => "idle",
        assoc::Phase::Handshaking => "handshaking",
        assoc::Phase::Established => "established",
        assoc::Phase::Connected => "connected",
        assoc::Phase::Closed => "closed",
    }
}

fn event_name(e: &assoc::Event) -> String {
    match e {
        assoc::Event::PreludeEstablished => "established".into(),
        assoc::Event::ConnectionOpened { by_peer } => format!("opened:{}", u8::from(*by_peer)),
        assoc::Event::DataReceived { data, .. } => format!("data:{}", hex(data)),
        assoc::Event::PeerClosed => "closed".into(),
        assoc::Event::Unhandled { .. } => "unhandled".into(),
    }
}

fn parse_ours(init: &[u8]) -> Result<Prelude, String> {
    Prelude::parse(init)
        .ok_or_else(|| "the association emitted something the generator could not parse".to_owned())
}

fn initiator(mut t: Transcript<'_>) -> Result<usize, String> {
    let init = t.first("open", "-", Association::open)?;
    t.step("retry", "-", Association::retry);
    let ours = parse_ours(&init)?;
    let swapped = wire::swap_halves(ours.tag_pair);

    t.recv(&peer_init(swapped, 0xAABB_CCDD));
    t.recv(&peer_echo(ours.tag_pair, ours.token));

    let hello = t.first("openconn", "3", |a| a.open_connection(Addressing::PortPair))?;
    t.step("reopen", "-", Association::reopen_connection);
    let hello_seq = u16::from_be_bytes([hello[8], hello[9]]);

    let cookie: Vec<u8> = (0..42u8).map(|i| 0xE0u8.wrapping_add(i)).collect();
    t.recv(&chunk(wire::CHUNK_COOKIE, 0x00, &cookie, 3));
    t.recv(&accept(0xA65E, hello_seq.wrapping_add(1)));

    t.send(b"POST /sie/ps5/rp/sess/rgst HTTP/1.1\r\n\r\n");
    t.recv(&data(0xA65F, b"HTTP/1.1 200 OK\r\n", 3));
    t.recv(&data(0xA660, b"Content-Length: 0\r\n\r\n", 3));
    t.recv(&retransmit(0xA660, b"Content-Length: 0\r\n\r\n"));
    t.clear();

    t.recv(&chunk(wire::CHUNK_ACK, 0x30, &[0x12, 0x34, 0x56, 0x78], 3));
    t.recv(&chunk(wire::CHUNK_ACK_EXTENDED, 0x30, &[1, 2, 3, 4, 5, 6], 3));

    // A probe while connected: echoed, and the association is not reopened.
    t.recv(&peer_init(swapped, 0xAABB_CD00));

    // An ack and a data chunk concatenated in one datagram.
    t.recv(&[chunk(wire::CHUNK_ACK, 0x30, &[0; 4], 3), data(0xA661, b"\0\0\0\x02\x01\0\0\0", 3)].concat());
    t.send(&[0x00, 0x00, 0x00, 0x00, 0x00, 0xFE, 0x00, 0x00]);
    t.clear();

    t.step("closeconn", "-", Association::close_connection);
    t.recv(&chunk(wire::CHUNK_CLOSE, 0x00, &[0; 8], 3));
    t.send(&[1]);

    // A second connection over the same prelude, addressed with no port words this time.
    t.step("openconn", "1", |a| a.open_connection(Addressing::PeerOnly));
    t.step("reopen", "-", Association::reopen_connection);
    t.recv(&chunk(wire::CHUNK_COOKIE, 0x00, &[0; 42], 3));

    // The diagnostic cases.
    t.recv(&[1, 2, 3, 4]);
    t.recv(&chunk(0x55, 0x30, &[9, 9], 3));
    t.recv(&chunk(wire::CHUNK_COOKIE, 0x00, &[1, 2, 3, 4], 3));
    t.recv(&chunk(wire::CHUNK_ACCEPT, 0x30, &[1, 2], 3));
    t.recv(&[chunk(wire::CHUNK_ACCEPT, 0x30, &accept12(0x0100, 0x0200), 3), vec![0x00, 0x01, 0x02]].concat());

    Ok(t.end())
}

fn responder(mut t: Transcript<'_>) -> usize {
    t.step("retry", "-", Association::retry);
    t.step("openconn", "3", |a| a.open_connection(Addressing::PortPair));
    t.send(&[1]);
    t.recv(&peer_init(0x0001_7777, 0x1122_3344));
    t.recv(&peer_init(0x0001_7777, 0x1122_9999));
    t.step("retry", "-", Association::retry);
    t.recv(&peer_echo(0x0001_7777, 0));
    t.step("open", "-", Association::open);

    t.recv(&chunk(wire::CHUNK_COOKIE, 0x00, &[0; 42], 3));

    let mut peer_hello = [0u8; 14];
    peer_hello[..2].copy_from_slice(&0x1234u16.to_be_bytes());
    t.recv(&chunk(wire::CHUNK_HELLO, 0x30, &peer_hello, 1));
    t.recv(&chunk(wire::CHUNK_HELLO_ECHO, 0x30, &peer_hello, 1));

    t.recv(&data(0x1235, b"GET /sie/ps5/rp/sess/init HTTP/1.1\r\n\r\n", 1));
    t.recv(&data(0x1235, b"GET /sie/ps5/rp/sess/init HTTP/1.1\r\n\r\n", 1));
    t.recv(&data(0x1234, b"stale", 1));
    t.send(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");

    // No hello of ours outstanding, so there is no connection tag to close with.
    t.step("closeconn", "-", Association::close_connection);

    // The peer opens a fresh association with a different tag pair: adopted, from any phase.
    t.recv(&peer_init(0x0001_5555, 0x0102_0304));
    t.recv(&peer_echo(0x0001_5555, 0));

    t.end()
}

fn wrap(mut t: Transcript<'_>) -> Result<usize, String> {
    let init = t.first("open", "-", Association::open)?;
    let ours = parse_ours(&init)?;
    t.recv(&peer_echo(ours.tag_pair, ours.token));
    t.recv(&peer_init(wire::swap_halves(ours.tag_pair), 0x0000_0001));
    t.step("openconn", "2", |a| a.open_connection(Addressing::SinglePort));
    t.recv(&accept(0xFFFE, 0x0001));
    t.recv(&data(0xFFFF, b"a", 3));
    t.recv(&data(0x0000, b"b", 3));
    t.recv(&data(0xFFFF, b"a", 3));
    t.recv(&data(0x0001, b"c", 3));
    t.send(&[]);
    t.recv(&data(0x0001, b"", 3));

    Ok(t.end())
}

// ---- peer datagrams, from the engine's wire codecs ----

fn prelude(kind: u32, tag_pair: u32, request_word: u32, token: u32) -> Vec<u8> {
    Prelude { kind, sender_id: PEER_ID, peer_id: OUR_ID, tag_pair, request_word, token, tail: [0; 8] }
        .write()
        .to_vec()
}

fn peer_init(tag_pair: u32, token: u32) -> Vec<u8> {
    prelude(wire::PRELUDE_INIT, tag_pair, 0x19, token)
}

fn peer_echo(tag_pair: u32, token: u32) -> Vec<u8> {
    prelude(wire::PRELUDE_COOKIE_ECHO, tag_pair, 0, token)
}

fn chunk(kind: u8, flags: u8, body: &[u8], word_count: usize) -> Vec<u8> {
    wire::write_chunk(kind, flags, body, word_count).expect("every generated chunk is in range")
}

fn accept12(sequence: u16, acknowledgement: u16) -> [u8; 12] {
    let mut body = [0u8; 12];
    body[..2].copy_from_slice(&sequence.to_be_bytes());
    body[2..4].copy_from_slice(&acknowledgement.to_be_bytes());
    body
}

fn accept(sequence: u16, acknowledgement: u16) -> Vec<u8> {
    chunk(wire::CHUNK_ACCEPT, 0x30, &accept12(sequence, acknowledgement), 3)
}

fn data(sequence: u16, text: &[u8], word_count: usize) -> Vec<u8> {
    chunk(wire::CHUNK_DATA, 0x30, &[&sequence.to_be_bytes(), text].concat(), word_count)
}

fn retransmit(sequence: u16, text: &[u8]) -> Vec<u8> {
    let mut body = vec![0u8; 8];
    body[..2].copy_from_slice(&sequence.to_be_bytes());
    body[2] = 0x8A;
    body[3] = 0x04;
    body.extend_from_slice(text);
    chunk(wire::CHUNK_DATA_RETRANSMIT, 0x30, &body, 3)
}
