//! The connect-phase record cryptography, as a seam. Spec: `docs/protocol/xbox-smartglass-session.md`.
//!
//! The AES mode and the handshake's KDF call-site inputs are `[X]`, and a real session needs an XSTS
//! token, so this is a seam: [`StubCrypto`] returns [`CryptoError::Unimplemented`] until a hardware
//! session resolves them. Swap in a real [`Crypto`] then.

use std::error::Error;
use std::fmt;

#[derive(Debug)]
pub enum CryptoError {
    /// The record cryptography is not implemented: it depends on `[X]` facts that need a console.
    Unimplemented(&'static str),
}

impl fmt::Display for CryptoError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            CryptoError::Unimplemented(what) => write!(f, "crypto not implemented: {what}"),
        }
    }
}

impl Error for CryptoError {}

/// A protected record: the AES-encrypted protected payload (padded to a 16-byte block) followed by its
/// trailing HMAC. The connect builder appends this after the cleartext header and unprotected payload.
pub struct ProtectedRecord {
    pub ciphertext: Vec<u8>,
    pub mac: Vec<u8>,
}

/// The record-protection seam for the connect phase.
pub trait Crypto {
    /// Encrypt `plaintext` as the protected payload under `iv`, and append its HMAC.
    fn protect(&self, iv: &[u8], plaintext: &[u8]) -> Result<ProtectedRecord, CryptoError>;
}

/// The no-op stub: every call reports that the real cryptography is unresolved.
pub struct StubCrypto;

impl Crypto for StubCrypto {
    fn protect(&self, _iv: &[u8], _plaintext: &[u8]) -> Result<ProtectedRecord, CryptoError> {
        Err(CryptoError::Unimplemented("AES mode and KDF call-site inputs are [X]; needs a hardware session"))
    }
}
