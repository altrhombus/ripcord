//! The Halyard protocol as pure state machines.
//!
//! **Sans-IO**: nothing in this crate owns a socket, reads a clock or starts a thread. A host hands it
//! bytes and the current time, and gets back bytes to send, frames and events. See
//! `docs/engine-plan.md` for why that shape was chosen on its own merits.
//!
//! Ported from `libripcord` (this project's own C core), which is itself a port of the .NET reference
//! in `clients/windows/src/Ripcord.Protocol.Halyard*`. The .NET side stays the reference for derivations, and
//! `protocol-lab vectors` generates the known-answer files `ripcord-kat` checks this crate against.
#![forbid(unsafe_code)]

pub mod base64;
pub mod connect;
pub mod crypto;
pub mod dgram;
pub mod discovery;
pub mod halyard;
pub mod input;
pub mod net;
pub mod sess;
pub mod stream;
pub mod takion;
#[cfg(any(test, feature = "scripted-console"))]
pub mod testing;

/// The host's CSPRNG, for the machines that draw bytes as they go rather than being handed them: it
/// fills the slice. The known-answer transcripts substitute a counting source.
pub type RandomSource = Box<dyn FnMut(&mut [u8]) + Send>;

/// The host's CSPRNG as a host supplies it: fills the slice and returns true, or returns false when it
/// cannot. A platform's CSPRNG can fail, and a refused draw must end the work rather than become key
/// material (`connect::Session::with_fallible_random`).
pub type FallibleRandom = Box<dyn FnMut(&mut [u8]) -> bool + Send>;
