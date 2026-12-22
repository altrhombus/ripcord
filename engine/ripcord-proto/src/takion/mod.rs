//! Takion, the SCTP-over-UDP transport. The name is the vendor's own codename, retained as protocol
//! terminology (docs/architecture.md, "Naming").

pub mod chunks;
pub mod connection;
pub mod control;
pub mod negotiator;
pub mod sealer;
pub mod senkusha;
