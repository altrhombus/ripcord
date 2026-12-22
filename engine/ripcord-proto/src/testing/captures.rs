//! The private captures folder, for the tests that check a derivation against our own captured ground
//! truth. Nothing in it is ever committed, so a checkout without it skips those tests with a message.
//!
//! Where it is looked for, first match wins:
//! 1. `RIPCORD_CAPTURES`, a path to the captures folder itself (a worktree has no junction);
//! 2. `docs/protocol/captures` in the repository this crate is built from (a junction in the main
//!    checkout).
//!
//! `RIPCORD_REQUIRE_CAPTURES=1` turns a skip into a failure, for a machine that should have them.
//!
//! Compare captured bytes with `assert!(a == b)`, never `assert_eq!`: a failure must not print them.

use std::path::PathBuf;

use serde_json::Value;

/// The captures folder, if this machine has one.
pub fn dir() -> Option<PathBuf> {
    let from_env = std::env::var_os("RIPCORD_CAPTURES").map(PathBuf::from);
    let in_repo = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../docs/protocol/captures");
    [from_env, Some(in_repo)].into_iter().flatten().find(|d| d.is_dir())
}

/// Says a test is skipping for want of `what`, or fails it under `RIPCORD_REQUIRE_CAPTURES`.
pub fn skip(what: &str) {
    let required = std::env::var_os("RIPCORD_REQUIRE_CAPTURES").is_some_and(|v| v != "0" && !v.is_empty());
    assert!(!required, "{what}, and RIPCORD_REQUIRE_CAPTURES is set");
    eprintln!("SKIP: {what} (set RIPCORD_CAPTURES to the captures folder)");
}

/// A JSON fixture from the captures folder, or `None` (with a SKIP line) when it is absent.
pub fn json(name: &str) -> Option<Value> {
    let Some(path) = dir().map(|d| d.join(name)).filter(|p| p.is_file()) else {
        skip(&format!("captures fixture {name} not present"));
        return None;
    };
    let text = std::fs::read_to_string(&path).expect("a readable fixture");
    Some(serde_json::from_str(&text).expect("a JSON fixture"))
}

/// `fixture[key]` as an array of objects; empty when absent.
pub fn array(fixture: &Value, key: &str) -> Vec<Value> {
    fixture.get(key).and_then(Value::as_array).cloned().unwrap_or_default()
}

/// `fixture[key]` as the values of an object; empty when absent.
pub fn members(fixture: &Value, key: &str) -> Vec<Value> {
    fixture.get(key).and_then(Value::as_object).map(|o| o.values().cloned().collect()).unwrap_or_default()
}

/// A string field.
pub fn string<'a>(v: &'a Value, key: &str) -> &'a str {
    v.get(key).and_then(Value::as_str).unwrap_or_else(|| panic!("no string field {key}"))
}

/// A hex string field.
pub fn hex(v: &Value, key: &str) -> Vec<u8> {
    hex_text(string(v, key))
}

/// A hex string that is itself an array element.
pub fn hex_text(s: &str) -> Vec<u8> {
    (0..s.len()).step_by(2).map(|i| u8::from_str_radix(&s[i..i + 2], 16).expect("hex digits")).collect()
}

/// A hex string field holding one 16-byte key, IV or nonce.
pub fn block(v: &Value, key: &str) -> [u8; 16] {
    hex(v, key).try_into().unwrap_or_else(|_| panic!("{key} is not 16 bytes"))
}

/// The first subfolder of the captures folder holding every file in `names`, or `None` (with a SKIP
/// line) when there is none.
pub fn folder_with(names: &[&str]) -> Option<PathBuf> {
    let mut folders: Vec<PathBuf> = match dir().map(std::fs::read_dir) {
        Some(Ok(entries)) => entries.flatten().map(|e| e.path()).filter(|p| p.is_dir()).collect(),
        _ => Vec::new(),
    };
    folders.sort();
    let found = folders.into_iter().find(|f| names.iter().all(|n| f.join(n).is_file()));
    if found.is_none() {
        skip(&format!("no captures subfolder holds {names:?}"));
    }
    found
}

/// An unsigned number field.
pub fn number(v: &Value, key: &str) -> u64 {
    v.get(key).and_then(Value::as_u64).unwrap_or_else(|| panic!("no number field {key}"))
}

/// A dotted IPv4 address field.
pub fn ipv4(v: &Value, key: &str) -> [u8; 4] {
    let s = string(v, key);
    crate::net::candidates::parse_ipv4(s).unwrap_or_else(|| panic!("no IPv4 address in {key}"))
}
