//! The protocol harness on the Rust engine, the counterpart of .NET's `ProtocolLab`. Each command is a
//! module; `vectors` is the first.
//!
//! **Why the generator lives here and not in `ripcord-kat`.** `ripcord-kat` is the checker: it reads a
//! vector file and recomputes every answer. Kept apart, the generator and the checker each depend only on
//! `ripcord-proto`, and this crate's tests feed what it generates through the checker (a dev-dependency,
//! one direction only), so neither can be built from the other's mistakes. Later commands that drive a
//! console over `ripcord-net` belong here too, which is a dependency the checker should never carry.
#![forbid(unsafe_code)]

pub mod vectors;
