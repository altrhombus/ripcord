//! LAN discovery and wake. Spec: `docs/protocol/xbox-smartglass-lan.md`.
//! UDP 5050, big-endian, no cryptography; a 6-byte header (type, payload length, version) per body.

use crate::{parse_sg_string, sg_string};

pub const PORT: u16 = 5050;
pub const MULTICAST: &str = "239.255.255.250";

pub const TYPE_DISCOVERY_REQUEST: u16 = 0xDD00;
pub const TYPE_DISCOVERY_RESPONSE: u16 = 0xDD01;
pub const TYPE_WAKE: u16 = 0xDD02;

/// The 6-byte `DiscoveryMessageHeader`: type, payload length, version (all `u16` big-endian).
fn header(msg_type: u16, payload_len: u16, version: u16) -> [u8; 6] {
    let mut h = [0u8; 6];
    h[0..2].copy_from_slice(&msg_type.to_be_bytes());
    h[2..4].copy_from_slice(&payload_len.to_be_bytes());
    h[4..6].copy_from_slice(&version.to_be_bytes());
    h
}

/// A discovery request (type `0xDD00`). Body: flags `u32`, device type `u16`, min and max version `u16`.
/// [`Default`] is the 16-byte probe our console answered (all zero but `max_ver = 2`).
#[derive(Clone, Copy, Debug)]
pub struct DiscoveryRequest {
    pub flags: u32,
    pub device_type: u16,
    pub min_ver: u16,
    pub max_ver: u16,
    pub version: u16,
}

impl Default for DiscoveryRequest {
    fn default() -> Self {
        Self { flags: 0, device_type: 0, min_ver: 0, max_ver: 2, version: 0 }
    }
}

impl DiscoveryRequest {
    pub fn to_bytes(&self) -> Vec<u8> {
        let mut body = Vec::with_capacity(10);
        body.extend_from_slice(&self.flags.to_be_bytes());
        body.extend_from_slice(&self.device_type.to_be_bytes());
        body.extend_from_slice(&self.min_ver.to_be_bytes());
        body.extend_from_slice(&self.max_ver.to_be_bytes());
        let mut out = header(TYPE_DISCOVERY_REQUEST, body.len() as u16, self.version).to_vec();
        out.extend_from_slice(&body);
        out
    }
}

/// A parsed discovery response (type `0xDD01`): flags, device type, the name and device id (SG-strings),
/// and the trailing bytes, which carry the console's EC P-256 SmartGlass certificate.
#[derive(Clone, Debug)]
pub struct DiscoveryResponse {
    pub version: u16,
    pub flags: u32,
    pub device_type: u16,
    pub name: Vec<u8>,
    pub device_id: Vec<u8>,
    pub certificate: Vec<u8>,
}

impl DiscoveryResponse {
    pub fn parse(data: &[u8]) -> Option<Self> {
        let msg_type = u16::from_be_bytes(data.get(0..2)?.try_into().ok()?);
        if msg_type != TYPE_DISCOVERY_RESPONSE {
            return None;
        }
        let version = u16::from_be_bytes(data.get(4..6)?.try_into().ok()?);
        let mut off = 6;
        let flags = u32::from_be_bytes(data.get(off..off + 4)?.try_into().ok()?);
        off += 4;
        let device_type = u16::from_be_bytes(data.get(off..off + 2)?.try_into().ok()?);
        off += 2;
        let (name, o1) = parse_sg_string(data, off)?;
        let (device_id, o2) = parse_sg_string(data, o1)?;
        let certificate = data.get(o2..)?.to_vec();
        Some(Self { version, flags, device_type, name, device_id, certificate })
    }
}

/// A wake request (type `0xDD02`); body is the target device id as one SG-string.
/// Our own console does not honor this on the LAN (`[W]`); waking is cloud-mediated.
pub fn build_wake(device_id: &[u8], version: u16) -> Vec<u8> {
    let body = sg_string(device_id);
    let mut out = header(TYPE_WAKE, body.len() as u16, version).to_vec();
    out.extend_from_slice(&body);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_probe_is_the_sixteen_byte_request() {
        // 6-byte header + 10-byte body; header type 0xDD00, payload length 10, max_ver 2.
        let bytes = DiscoveryRequest::default().to_bytes();
        assert_eq!(bytes.len(), 16);
        assert_eq!(&bytes[0..2], &0xDD00u16.to_be_bytes());
        assert_eq!(&bytes[2..4], &10u16.to_be_bytes());
        assert_eq!(&bytes[14..16], &2u16.to_be_bytes());
    }

    #[test]
    fn response_round_trips_through_parse() {
        let mut msg = header(TYPE_DISCOVERY_RESPONSE, 0, 0).to_vec();
        msg.extend_from_slice(&7u32.to_be_bytes()); // flags
        msg.extend_from_slice(&1u16.to_be_bytes()); // device type
        msg.extend_from_slice(&sg_string(b"name"));
        msg.extend_from_slice(&sg_string(b"device-id"));
        msg.extend_from_slice(b"\xde\xad\xbe\xef"); // stand-in certificate bytes
        let r = DiscoveryResponse::parse(&msg).expect("parse");
        assert_eq!(r.flags, 7);
        assert_eq!(r.device_type, 1);
        assert_eq!(r.name, b"name");
        assert_eq!(r.device_id, b"device-id");
        assert_eq!(r.certificate, b"\xde\xad\xbe\xef");
    }

    #[test]
    fn wake_carries_the_id_as_one_sg_string() {
        let w = build_wake(b"device-id", 0);
        assert_eq!(&w[0..2], &0xDD02u16.to_be_bytes());
        assert_eq!(&w[6..8], &(b"device-id".len() as u16).to_be_bytes());
    }
}
