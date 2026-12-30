//! The connect/session phase: framing, message typing, and the connect-request builder.
//! Spec: `docs/protocol/xbox-smartglass-session.md`. Record cryptography is a seam ([`crate::crypto`]).

use crate::crypto::{Crypto, CryptoError};
use crate::sg_string;

/// The shared constant every standard session message carries (the connection-level category).
pub const MESSAGE_CATEGORY: u16 = 0xD00D;

/// The 12-bit message type codes of the standard session messages, from their constructors.
/// The two high bits of the on-wire type word are flags (meaning `[X]`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u16)]
pub enum MessageType {
    ConsoleStatus = 0x01e,
    StartChannelRequest = 0x026,
    StartChannelResponse = 0x027,
    StopChannel = 0x028,
    Disconnect = 0x02a,
    Gamepad = 0xf0a,
}

impl MessageType {
    /// The 16-bit message-type word: the 12-bit code in the low bits. The two flag bits (12, 13) are
    /// left clear; their meaning is `[X]`.
    pub fn word(self) -> u16 {
        self as u16 & 0x0fff
    }
}

/// The connect-layer message type codes (ConnectRequest, ConnectResponse, Disconnect). These are a
/// different family from the standard messages above and their numeric values are not yet derived.
pub const CONNECT_REQUEST_TYPE: Option<u16> = None; // [X] to derive from the ConnectRequest constructor

/// The 8-byte connection header (all big-endian). Serializer at vendor rva 0xf1380.
#[derive(Clone, Copy, Debug)]
pub struct ConnectionHeader {
    pub message_type: u16,
    pub unprotected_len: u16,
    pub protected_len: u16,
    pub version: u16,
}

impl ConnectionHeader {
    pub fn to_bytes(&self) -> [u8; 8] {
        let mut h = [0u8; 8];
        h[0..2].copy_from_slice(&self.message_type.to_be_bytes());
        h[2..4].copy_from_slice(&self.unprotected_len.to_be_bytes());
        h[4..6].copy_from_slice(&self.protected_len.to_be_bytes());
        h[6..8].copy_from_slice(&self.version.to_be_bytes());
        h
    }

    pub fn parse(data: &[u8]) -> Option<Self> {
        Some(Self {
            message_type: u16::from_be_bytes(data.get(0..2)?.try_into().ok()?),
            unprotected_len: u16::from_be_bytes(data.get(2..4)?.try_into().ok()?),
            protected_len: u16::from_be_bytes(data.get(4..6)?.try_into().ok()?),
            version: u16::from_be_bytes(data.get(6..8)?.try_into().ok()?),
        })
    }
}

/// A connect request. The unprotected payload is plaintext so the console can key the session before
/// decrypting; the protected payload is encrypted under the derived session key.
pub struct ConnectRequest {
    pub message_type: u16,
    pub version: u16,
    // Unprotected payload fields.
    pub device_id: Vec<u8>,         // a uuid
    pub client_public_key: Vec<u8>, // the client's ephemeral ECDH public key
    pub iv: Vec<u8>,                // 16 bytes
    // Protected payload fields.
    pub user_hash: Vec<u8>,
    pub xsts_token: Vec<u8>,
    pub sequence: Option<(u32, u32, u32)>, // (number, begin, end); only when version > 1
}

impl ConnectRequest {
    /// The unprotected payload: device id, client public key, then the raw IV.
    pub fn unprotected_payload(&self) -> Vec<u8> {
        let mut p = Vec::new();
        p.extend_from_slice(&self.device_id);
        p.extend_from_slice(&self.client_public_key);
        p.extend_from_slice(&self.iv);
        p
    }

    /// The protected payload before encryption: user hash and XSTS token as SG-strings, then the
    /// three sequence `u32`s when the header version is greater than 1.
    pub fn protected_plaintext(&self) -> Vec<u8> {
        let mut p = Vec::new();
        p.extend_from_slice(&sg_string(&self.user_hash));
        p.extend_from_slice(&sg_string(&self.xsts_token));
        if self.version > 1
            && let Some((n, b, e)) = self.sequence
        {
            p.extend_from_slice(&n.to_be_bytes());
            p.extend_from_slice(&b.to_be_bytes());
            p.extend_from_slice(&e.to_be_bytes());
        }
        p
    }

    /// Assemble the full framed message: header, unprotected payload, encrypted protected payload, HMAC.
    /// With [`crate::crypto::StubCrypto`] this returns the seam error, by design.
    pub fn build(&self, crypto: &dyn Crypto) -> Result<Vec<u8>, CryptoError> {
        let unprotected = self.unprotected_payload();
        let record = crypto.protect(&self.iv, &self.protected_plaintext())?;
        let header = ConnectionHeader {
            message_type: self.message_type,
            unprotected_len: unprotected.len() as u16,
            protected_len: record.ciphertext.len() as u16,
            version: self.version,
        };
        let mut msg = header.to_bytes().to_vec();
        msg.extend_from_slice(&unprotected);
        msg.extend_from_slice(&record.ciphertext);
        msg.extend_from_slice(&record.mac);
        Ok(msg)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::crypto::StubCrypto;

    #[test]
    fn header_round_trips() {
        let h = ConnectionHeader { message_type: 2, unprotected_len: 10, protected_len: 32, version: 3 };
        let p = ConnectionHeader::parse(&h.to_bytes()).unwrap();
        assert_eq!(p.message_type, 2);
        assert_eq!(p.protected_len, 32);
        assert_eq!(p.version, 3);
    }

    #[test]
    fn message_type_word_masks_to_twelve_bits() {
        assert_eq!(MessageType::ConsoleStatus.word(), 0x01e);
        assert_eq!(MessageType::Gamepad.word(), 0xf0a);
    }

    #[test]
    fn build_stops_at_the_crypto_seam() {
        let req = ConnectRequest {
            message_type: 0,
            version: 2,
            device_id: vec![0u8; 16],
            client_public_key: vec![0u8; 65],
            iv: vec![0u8; 16],
            user_hash: b"user".to_vec(),
            xsts_token: b"token".to_vec(),
            sequence: Some((1, 1, 1)),
        };
        // Cleartext framing is assembled regardless; the seam is what is missing.
        assert_eq!(req.unprotected_payload().len(), 16 + 65 + 16);
        assert!(req.build(&StubCrypto).is_err());
    }
}
