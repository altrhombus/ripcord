//! The /sess control plane: /sess/rgst (PIN and account registration), /sess/init, /sess/ctrl with its
//! encrypted fields, the launch spec, and the binary control channel's frames. Messages only; the
//! stateful exchanges are sans-IO machines above these. [`v2`] is the v2 control plane's init, init2 and
//! enveloped ctrl.

pub mod account_id;
pub mod ctrl;
pub mod fields;
pub mod http;
pub mod launch_spec;
pub mod regist;
pub mod requests;
pub mod session;
pub mod v2;
