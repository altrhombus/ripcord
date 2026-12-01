//! The private captures folder, for the tests that check a derivation against our own captured ground
//! truth. Nothing in it is ever committed, so a checkout without it skips those tests with a message,
//! as the .NET suite's `Live*VectorTests` do.
//!
//! Where it is looked for, first match wins:
//! 1. `RIPCORD_CAPTURES`, a path to the captures folder itself (a worktree has no junction);
//! 2. `docs/protocol/captures` in the repository this crate is built from (a junction in the main
//!    checkout).

use std::path::PathBuf;

use serde_json::Value;

/// The captures folder, if this machine has one.
pub fn dir() -> Option<PathBuf> {
    let from_env = std::env::var_os("RIPCORD_CAPTURES").map(PathBuf::from);
    let in_repo = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../docs/protocol/captures");
    [from_env, Some(in_repo)].into_iter().flatten().find(|d| d.is_dir())
}

/// A JSON fixture from the captures folder, or `None` (with a SKIP line) when it is absent.
pub fn json(name: &str) -> Option<Value> {
    let Some(path) = dir().map(|d| d.join(name)).filter(|p| p.is_file()) else {
        eprintln!("SKIP: captures fixture {name} not present (set RIPCORD_CAPTURES to the captures folder)");
        return None;
    };
    let text = std::fs::read_to_string(&path).expect("a readable fixture");
    Some(serde_json::from_str(&text).expect("a JSON fixture"))
}

/// `fixture[key]` as an array of objects; empty when absent.
pub fn array(fixture: &Value, key: &str) -> Vec<Value> {
    fixture.get(key).and_then(Value::as_array).cloned().unwrap_or_default()
}

/// A hex string field.
pub fn hex(v: &Value, key: &str) -> Vec<u8> {
    let s = v.get(key).and_then(Value::as_str).unwrap_or_else(|| panic!("no string field {key}"));
    (0..s.len())
        .step_by(2)
        .map(|i| u8::from_str_radix(&s[i..i + 2], 16).unwrap_or_else(|_| panic!("bad hex in {key}")))
        .collect()
}

/// An unsigned number field.
pub fn number(v: &Value, key: &str) -> u64 {
    v.get(key).and_then(Value::as_u64).unwrap_or_else(|| panic!("no number field {key}"))
}
