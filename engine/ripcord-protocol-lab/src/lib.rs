//! The protocol harness on the Rust engine, the counterpart of .NET's `ProtocolLab` and the Mac's
//! `ripcord-lab`, and the one lab that runs on Windows, macOS and Linux. `vectors` generates the
//! known-answer vectors; the LAN commands (`discover`, `pair`, `wake`, `connect`, and `consoles`/`forget`
//! for the stored pairings) drive a console over `ripcord-net`.
//!
//! **Why the generator lives here and not in `ripcord-kat`.** `ripcord-kat` is the checker: it reads a
//! vector file and recomputes every answer. Kept apart, the generator and the checker each depend only on
//! `ripcord-proto`, and this crate's tests feed what it generates through the checker (a dev-dependency,
//! one direction only), so neither can be built from the other's mistakes. The console commands need
//! `ripcord-net`, which is a dependency the checker should never carry.
//!
//! **The lab holds no protocol.** Every datagram's bytes and every protocol decision are the engine's;
//! the lab owns the discovery and wake sockets (as each host does), the pairing file, and the printing,
//! which is redacted by default ([`redact`]).
#![forbid(unsafe_code)]

pub mod commands;
pub mod lan;
pub mod redact;
pub mod store;
pub mod vectors;
