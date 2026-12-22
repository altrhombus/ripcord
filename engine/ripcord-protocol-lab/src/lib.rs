//! The protocol harness on the Rust engine, for Windows, macOS and Linux. `vectors` generates the
//! known-answer vectors; the LAN commands (`discover`, `pair`, `wake`, `connect`, and `consoles`/`forget`
//! for the stored pairings) drive a console over `ripcord-net`.
//!
//! The generator is kept apart from the checker (`ripcord-kat`): each depends only on `ripcord-proto`,
//! and this crate's tests feed what it generates through the checker (a dev-dependency, one direction
//! only).
//!
//! **The lab holds no protocol.** Every datagram's bytes and every protocol decision are the engine's;
//! the lab owns the discovery and wake sockets, the pairing file, and the printing, which is redacted by
//! default ([`redact`]).
#![forbid(unsafe_code)]

pub mod commands;
pub mod lan;
pub mod redact;
pub mod store;
pub mod vectors;
