//! RPCS, the v2 control connection after `/sess/ctrl` (`docs/protocol/ps5-v2-control-plane.md` §9). Ported
//! from `HalyardRpcsChannel.cs`, `HalyardRpcsMessage.cs` and `HalyardRpcsCommands.cs`.
//!
//! ```text
//! frame = "RPCS" || be32(len(inner) + 16) || ciphertext || tag16          AAD: the 8-byte header
//! inner = be64 seq || be32 payload length || be16 command || be16 flags || payload
//! ```
//!
//! Each frame is one [`Envelope`] message, the counter continuing from `ctrl`'s 0 on the same connection,
//! so the first frame each way is counter 1, and `seq` equals the counter it was sealed under [W]. A
//! command with bit 0x8000 set is a reply. The framing and the command numbers are from our own captures
//! [W]; what most commands mean, and which of them a stream needs, is [X].

use super::v2::{Envelope, GCM_TAG_LENGTH};

pub const MAGIC: &[u8; 4] = b"RPCS";
pub const HEADER_LENGTH: usize = 8;
pub const INNER_HEADER_LENGTH: usize = 16;
/// The reply bit: `0x8910` answers `0x0910`.
pub const REPLY_BIT: u16 = 0x8000;
/// The largest frame body this engine waits for. Nothing observed comes near it; a larger declared
/// length is treated as a broken stream rather than buffered towards [X].
pub const MAX_BODY: usize = 64 * 1024;

// ---- Client to console, seen in our captures [W] ----

/// Periodic, a keepalive; payload [`KEEPALIVE_PAYLOAD`]. The cadence is [X].
pub const KEEPALIVE: u16 = 0x0036;
/// Carries the MTU (1454 in the capture); payload [`probe_report_payload`]. Whether the console needs it,
/// and when, is [X].
pub const PROBE_REPORT: u16 = 0x000d;
/// An echo the console answers with [`ECHO_REPLY`].
pub const ECHO_REQUEST: u16 = 0x0910;
pub const ECHO_REPLY: u16 = ECHO_REQUEST | REPLY_BIT;

// ---- Console to client (§9; names are behavioural inferences, [X] unless noted) ----

/// An error or status code from the console.
pub const ERROR_STATUS: u16 = 0x0003;
/// A one-byte toggle [X].
pub const TOGGLE: u16 = 0x0005;
/// A session-id string ("InvalidSessionId" in the capture) [W]. Whether it plays v1 SESSION_ID's part,
/// gating the stream, is [X].
pub const SESSION_ID: u16 = 0x0033;
/// An on-screen dialog's result.
pub const DIALOG_RESULT: u16 = 0x0035;
/// Teardown, no payload.
pub const TEARDOWN: u16 = 0x00fe;

/// The keepalive's body as captured: `00 01 01 00`, unchanged each time [W].
pub const KEEPALIVE_PAYLOAD: [u8; 4] = [0x00, 0x01, 0x01, 0x00];
/// The echo's body as captured.
pub const ECHO_PAYLOAD: [u8; 4] = [0; 4];
/// The MTU the captured probe report carried.
pub const DEFAULT_MTU: u16 = 1454;

/// The probe report's 16 bytes: the MTU big-endian at offset 6, the rest zero, as captured [W]. Whether
/// the console reads the zeros is [X].
pub fn probe_report_payload(mtu: u16) -> [u8; 16] {
    let mut p = [0u8; 16];
    p[6..8].copy_from_slice(&mtu.to_be_bytes());
    p
}

/// One decrypted RPCS message.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Message {
    pub seq: u64,
    pub command: u16,
    /// 0 in every message observed.
    pub flags: u16,
    pub payload: Vec<u8>,
}

impl Message {
    pub fn is_reply(&self) -> bool {
        self.command & REPLY_BIT != 0
    }

    /// The inner plaintext, ready to seal.
    pub fn encode(&self) -> Vec<u8> {
        let mut out = Vec::with_capacity(INNER_HEADER_LENGTH + self.payload.len());
        out.extend_from_slice(&self.seq.to_be_bytes());
        out.extend_from_slice(&(self.payload.len() as u32).to_be_bytes());
        out.extend_from_slice(&self.command.to_be_bytes());
        out.extend_from_slice(&self.flags.to_be_bytes());
        out.extend_from_slice(&self.payload);
        out
    }

    /// `None` if shorter than the inner header, or if the declared payload length is not what follows.
    pub fn decode(inner: &[u8]) -> Option<Self> {
        let header = inner.get(..INNER_HEADER_LENGTH)?;
        let length = u32::from_be_bytes(header[8..12].try_into().ok()?) as usize;
        if inner.len() - INNER_HEADER_LENGTH != length {
            return None;
        }
        Some(Self {
            seq: u64::from_be_bytes(header[..8].try_into().ok()?),
            command: u16::from_be_bytes([header[12], header[13]]),
            flags: u16::from_be_bytes([header[14], header[15]]),
            payload: inner[INNER_HEADER_LENGTH..].to_vec(),
        })
    }
}

/// The whole frame's length from its 8-byte header. `None` without the magic, or for a body shorter than
/// a tag or longer than [`MAX_BODY`].
pub fn frame_length(header: &[u8]) -> Option<usize> {
    let header = header.get(..HEADER_LENGTH)?;
    if &header[..4] != MAGIC {
        return None;
    }
    let body = u32::from_be_bytes(header[4..8].try_into().ok()?) as usize;
    (GCM_TAG_LENGTH..=MAX_BODY).contains(&body).then_some(HEADER_LENGTH + body)
}

fn frame_header(body: usize) -> [u8; HEADER_LENGTH] {
    let mut h = [0u8; HEADER_LENGTH];
    h[..4].copy_from_slice(MAGIC);
    h[4..].copy_from_slice(&(body as u32).to_be_bytes());
    h
}

/// Why the inbound side gave up.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Error {
    /// Bytes that are not an RPCS header: the stream cannot be resynchronised.
    Framing,
}

/// One end of the RPCS connection: the envelope, both counters and the inbound byte stream.
#[derive(Debug)]
pub struct Channel {
    envelope: Envelope,
    send_counter: u64,
    receive_counter: u64,
    inbound: Vec<u8>,
    /// Frames that arrived whole but did not authenticate or decode, dropped as .NET drops them.
    pub dropped: u64,
}

impl Channel {
    /// After `ctrl`: both counters at 1.
    pub fn new(envelope: Envelope) -> Self {
        Self::with_counters(envelope, 1, 1)
    }

    pub fn with_counters(envelope: Envelope, send_counter: u64, receive_counter: u64) -> Self {
        Self { envelope, send_counter, receive_counter, inbound: Vec::new(), dropped: 0 }
    }

    pub fn send_counter(&self) -> u64 {
        self.send_counter
    }

    pub fn receive_counter(&self) -> u64 {
        self.receive_counter
    }

    /// Frames and seals one inner plaintext at the send counter, and advances it.
    pub fn seal(&mut self, inner: &[u8]) -> Vec<u8> {
        let header = frame_header(inner.len() + GCM_TAG_LENGTH);
        let sealed = self.envelope.seal(inner, &header, self.send_counter);
        self.send_counter += 1;
        [&header[..], &sealed].concat()
    }

    /// One whole frame: the inner plaintext, advancing the receive counter, or `None` (counter untouched)
    /// if it is malformed or does not authenticate.
    pub fn open(&mut self, frame: &[u8]) -> Option<Vec<u8>> {
        if frame_length(frame)? != frame.len() {
            return None;
        }
        let inner =
            self.envelope.open(&frame[HEADER_LENGTH..], &frame[..HEADER_LENGTH], self.receive_counter)?;
        self.receive_counter += 1;
        Some(inner)
    }

    /// A message with `seq` set to the counter it is sealed under, as the console does.
    pub fn seal_message(&mut self, command: u16, payload: &[u8]) -> Vec<u8> {
        let inner = Message { seq: self.send_counter, command, flags: 0, payload: payload.to_vec() }.encode();
        self.seal(&inner)
    }

    /// [`open`](Self::open), then the inner message, which must carry the counter it was sealed under:
    /// `seq` is plaintext inside the envelope, so a desync the tag cannot see shows here.
    pub fn open_message(&mut self, frame: &[u8]) -> Option<Message> {
        let expected = self.receive_counter;
        let message = Message::decode(&self.open(frame)?)?;
        (message.seq == expected).then_some(message)
    }

    /// Bytes from the connection.
    pub fn on_bytes(&mut self, data: &[u8]) {
        self.inbound.extend_from_slice(data);
    }

    /// The next whole message, `Ok(None)` while one is still arriving. A frame that does not open is
    /// counted in [`Channel::dropped`] and skipped; bytes that are not a frame at all end the channel.
    pub fn poll_message(&mut self) -> Result<Option<Message>, Error> {
        loop {
            if self.inbound.len() < HEADER_LENGTH {
                return Ok(None);
            }
            let length = frame_length(&self.inbound).ok_or(Error::Framing)?;
            if self.inbound.len() < length {
                return Ok(None);
            }
            let frame: Vec<u8> = self.inbound.drain(..length).collect();
            match self.open_message(&frame) {
                Some(m) => return Ok(Some(m)),
                None => self.dropped += 1,
            }
        }
    }
}

#[cfg(all(test, feature = "interop-constants"))]
mod tests {
    use super::*;
    use crate::halyard::v2::Role;

    fn pair() -> (Channel, Channel) {
        let z = [0x42u8; 66];
        let k16 = [7u8; 16];
        (
            Channel::new(Envelope::from_secret(&z, &k16, Role::Client).unwrap()),
            Channel::new(Envelope::from_secret(&z, &k16, Role::Console).unwrap()),
        )
    }

    #[test]
    fn messages_round_trip_and_carry_their_counter() {
        let m = Message { seq: 5, command: ECHO_REPLY, flags: 0, payload: vec![1, 2, 3] };
        let inner = m.encode();
        assert_eq!(&inner[..16], &[0, 0, 0, 0, 0, 0, 0, 5, 0, 0, 0, 3, 0x89, 0x10, 0, 0]);
        assert_eq!(Message::decode(&inner), Some(m.clone()));
        assert!(m.is_reply());
        assert_eq!(Message::decode(&inner[..18]), None, "a short payload");
        assert_eq!(Message::decode(&inner[..15]), None);

        let (mut client, mut console) = pair();
        let frame = client.seal_message(KEEPALIVE, &KEEPALIVE_PAYLOAD);
        assert_eq!(&frame[..4], b"RPCS");
        assert_eq!(frame_length(&frame), Some(frame.len()));
        let got = console.open_message(&frame).unwrap();
        assert_eq!((got.seq, got.command, got.payload), (1, KEEPALIVE, KEEPALIVE_PAYLOAD.to_vec()));
        assert_eq!((client.send_counter(), console.receive_counter()), (2, 2));
    }

    #[test]
    fn a_bad_frame_leaves_the_counter_and_a_split_one_waits() {
        let (mut client, mut console) = pair();
        let mut frame = client.seal_message(PROBE_REPORT, &probe_report_payload(DEFAULT_MTU));
        frame[10] ^= 1;
        assert_eq!(console.open(&frame), None);
        assert_eq!(console.receive_counter(), 1, "untouched by a forgery");
        frame[10] ^= 1;

        let second = client.seal_message(KEEPALIVE, &KEEPALIVE_PAYLOAD);
        console.on_bytes(&frame[..5]);
        assert_eq!(console.poll_message(), Ok(None));
        console.on_bytes(&frame[5..]);
        console.on_bytes(&second);
        let first = console.poll_message().unwrap().unwrap();
        assert_eq!(&first.payload[6..8], &1454u16.to_be_bytes());
        assert_eq!(console.poll_message().unwrap().unwrap().command, KEEPALIVE);
        assert_eq!(console.poll_message(), Ok(None));

        console.on_bytes(b"HTTP/1.1 nope");
        assert_eq!(console.poll_message(), Err(Error::Framing));
    }

    #[test]
    fn a_replayed_counter_is_refused() {
        let (mut client, mut console) = pair();
        let first = client.seal_message(KEEPALIVE, &KEEPALIVE_PAYLOAD);
        assert!(console.open_message(&first).is_some());
        assert!(console.open_message(&first).is_none(), "sealed under counter 1, expected 2");
    }
}
