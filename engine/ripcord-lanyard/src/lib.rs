//! The Lanyard (Xbox) SmartGlass protocol lab.
//!
//! Built from Ripcord's own specs: `docs/protocol/xbox-smartglass-lan.md` (discovery, wake) and
//! `docs/protocol/xbox-smartglass-session.md` (the connect phase). Discovery and wake are complete;
//! the connect phase is scaffolding whose record cryptography waits behind [`crypto`]'s seam.

pub mod connect;
pub mod crypto;
pub mod discovery;

/// A SmartGlass string: a `u16` big-endian length (excluding the trailing null), the bytes, then one
/// `0x00`. Used by discovery, wake, and the connect-phase string fields.
pub fn sg_string(bytes: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(bytes.len() + 3);
    out.extend_from_slice(&(bytes.len() as u16).to_be_bytes());
    out.extend_from_slice(bytes);
    out.push(0);
    out
}

/// Read a SmartGlass string at `off`, returning the bytes (without the null) and the offset past it.
pub fn parse_sg_string(buf: &[u8], off: usize) -> Option<(Vec<u8>, usize)> {
    let len = u16::from_be_bytes(buf.get(off..off + 2)?.try_into().ok()?) as usize;
    let start = off + 2;
    let bytes = buf.get(start..start + len)?.to_vec();
    Some((bytes, start + len + 1)) // skip the trailing null
}
