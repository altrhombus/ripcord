//! Where the lab keeps its pairings: `pairings.json` in a `Ripcord/lab` directory, in the Mac lab's format
//! (`clients/apple/RipcordKit/Pairing/PairingStore.swift`, `PairingFileStore`), so a pairing made by either
//! lab is read by the other on the same Mac.
//!
//! | Platform | Directory |
//! |---|---|
//! | macOS | `~/Library/Application Support/Ripcord/lab` (the Mac lab's own) |
//! | Windows | `%APPDATA%\Ripcord\lab` |
//! | Linux and the rest | `$XDG_CONFIG_HOME/Ripcord/lab`, else `~/.config/Ripcord/lab` |
//!
//! `--store <dir>` or `RIPCORD_LAB_DIR` overrides it.
//!
//! **Secrets at rest.** A record carries the registration key, the companion (RP-Key) and any stored login
//! passcode. On Unix the file is created owner-only (0600) in an owner-only directory (0700), as the Mac lab
//! does. On Windows the three are sealed with DPAPI under the current user, as the dotnet client protects
//! its credentials: the record keeps its public fields in the clear and the secrets in a `protected` field
//! (`dpapi:` and base64), which only this user on this machine can open. The lab reaches DPAPI through the
//! in-box Windows PowerShell (`ProtectedData`), since calling it directly would need `unsafe`, which this
//! crate forbids, and a Windows bindings crate. When that fails nothing is saved: the lab never falls back
//! to writing a secret in the clear.

use std::path::{Path, PathBuf};

use serde_json::{Map, Value, json};

/// A console the lab is paired with. Carries secrets: never print one, and never derive `Debug`.
#[derive(Clone, PartialEq, Eq)]
pub struct PairedConsole {
    pub host: String,
    pub name: String,
    pub console_id: String,
    /// The PSN account the pairing was made for, as the console expects it.
    pub account_id: String,
    pub is_ps5: bool,
    pub registration_key: Vec<u8>,
    pub companion: Vec<u8>,
    /// RP-Did. Empty in a record from elsewhere; the lab makes one on first connect and keeps it.
    pub device_id: Vec<u8>,
    /// A stored login passcode, used for the first sign-in attempt.
    pub login_pin: Option<String>,
    /// The console takes the v2 control plane (`RP-SupportGcm`). Set once a `connect --v2 --supports-gcm`
    /// session ran v2, until the engine's PIN pairing records `RP-SupportGcm` itself [X].
    pub supports_gcm: bool,
    /// v2: the token the last accepted v2 session rolled to, the next session's key. A secret: sealed
    /// with the registration key, never printed.
    pub rolled_token: Option<Vec<u8>>,
}

impl PairedConsole {
    /// Which entry a save replaces: the console's id when it has one, else its address (the Mac's rule).
    fn store_key(&self) -> &str {
        if self.console_id.is_empty() { &self.host } else { &self.console_id }
    }

    pub fn family(&self) -> &'static str {
        if self.is_ps5 { "PS5" } else { "PS4" }
    }
}

/// How the secrets are kept at rest.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Protection {
    /// In the record, in a file only its owner can read (Unix; the Mac lab's way).
    OwnerOnlyFile,
    /// Sealed with DPAPI under the current user (Windows).
    Dpapi,
    /// In the clear: tests only.
    Plain,
}

impl Protection {
    pub fn for_platform() -> Self {
        if cfg!(windows) { Protection::Dpapi } else { Protection::OwnerOnlyFile }
    }

    pub fn describe(self) -> &'static str {
        match self {
            Protection::OwnerOnlyFile => "owner-only file (0600)",
            Protection::Dpapi => "DPAPI, current user",
            Protection::Plain => "UNPROTECTED (test)",
        }
    }
}

pub struct PairingStore {
    pub directory: PathBuf,
    pub protection: Protection,
}

/// The platform's default directory, or `None` when there is no home to put it in.
pub fn default_directory() -> Option<PathBuf> {
    if let Some(d) = std::env::var_os("RIPCORD_LAB_DIR").filter(|d| !d.is_empty()) {
        return Some(PathBuf::from(d));
    }
    let home = || std::env::var_os("HOME").filter(|h| !h.is_empty()).map(PathBuf::from);
    let base = if cfg!(windows) {
        std::env::var_os("APPDATA").filter(|d| !d.is_empty()).map(PathBuf::from)
    } else if cfg!(target_os = "macos") {
        home().map(|h| h.join("Library").join("Application Support"))
    } else {
        std::env::var_os("XDG_CONFIG_HOME")
            .filter(|d| !d.is_empty())
            .map(PathBuf::from)
            .or_else(|| home().map(|h| h.join(".config")))
    };
    base.map(|b| b.join("Ripcord").join("lab"))
}

fn bytes_value(b: &[u8]) -> Value {
    Value::Array(b.iter().map(|&x| Value::from(x)).collect())
}

fn bytes_of(v: Option<&Value>) -> Option<Vec<u8>> {
    match v {
        None | Some(Value::Null) => Some(Vec::new()),
        Some(Value::Array(a)) => a.iter().map(|x| x.as_u64().and_then(|n| u8::try_from(n).ok())).collect(),
        _ => None,
    }
}

fn text_of(o: &Map<String, Value>, key: &str) -> String {
    o.get(key).and_then(Value::as_str).unwrap_or_default().to_owned()
}

const DPAPI_PREFIX: &str = "dpapi:";

impl PairingStore {
    pub fn new(directory: PathBuf, protection: Protection) -> Self {
        Self { directory, protection }
    }

    pub fn file(&self) -> PathBuf {
        self.directory.join("pairings.json")
    }

    /// Every record the file holds. A missing file is no records; an unreadable one is an error, so a
    /// save never overwrites what it could not read. A protected record this user cannot open is skipped
    /// with a note in the error list rather than failing the rest.
    pub fn load(&self) -> Result<(Vec<PairedConsole>, Vec<String>), String> {
        let path = self.file();
        let text = match std::fs::read_to_string(&path) {
            Ok(t) => t,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok((Vec::new(), Vec::new())),
            Err(e) => return Err(format!("could not read {}: {e}", path.display())),
        };
        let value: Value = serde_json::from_str(&text)
            .map_err(|e| format!("{} is not a pairings file: {e}", path.display()))?;
        let Value::Array(items) = value else {
            return Err(format!("{} is not a pairings file: not a list", path.display()));
        };
        // Every sealed blob opened in one go: DPAPI through PowerShell costs a process start.
        let sealed: Vec<String> = items
            .iter()
            .filter_map(|i| i.get("protected").and_then(Value::as_str))
            .filter_map(|p| p.strip_prefix(DPAPI_PREFIX))
            .map(str::to_owned)
            .collect();
        let mut opened = if sealed.is_empty() { Vec::new() } else { dpapi(false, &sealed)? }.into_iter();
        let mut consoles = Vec::new();
        let mut problems = Vec::new();
        for (n, item) in items.iter().enumerate() {
            let Value::Object(o) = item else {
                problems.push(format!("entry {n} is not a record"));
                continue;
            };
            let mut secrets = o.clone();
            if o.get("protected").and_then(Value::as_str).is_some_and(|p| p.starts_with(DPAPI_PREFIX)) {
                match opened.next().flatten().and_then(|b| serde_json::from_slice::<Value>(&b).ok()) {
                    Some(Value::Object(s)) => secrets = s,
                    _ => {
                        problems.push(format!(
                            "entry {n} is sealed for another user or machine and was skipped; pair again"
                        ));
                        continue;
                    }
                }
            }
            let (Some(registration_key), Some(companion), Some(device_id)) = (
                bytes_of(secrets.get("registrationKey")),
                bytes_of(secrets.get("companion")),
                bytes_of(o.get("deviceID")),
            ) else {
                problems.push(format!("entry {n} has a malformed key"));
                continue;
            };
            consoles.push(PairedConsole {
                host: text_of(o, "host"),
                name: text_of(o, "name"),
                console_id: text_of(o, "consoleID"),
                account_id: text_of(o, "accountID"),
                is_ps5: text_of(o, "family") != "PS4",
                registration_key,
                companion,
                device_id,
                login_pin: secrets.get("loginPIN").and_then(Value::as_str).map(str::to_owned),
                supports_gcm: o.get("supportsGCM").and_then(Value::as_bool).unwrap_or(false),
                rolled_token: bytes_of(secrets.get("rolledToken")),
            });
        }
        Ok((consoles, problems))
    }

    /// Adds the console, replacing an existing entry for the same console.
    pub fn save(&self, console: &PairedConsole) -> Result<(), String> {
        let (mut all, _) = self.load()?;
        all.retain(|c| c.store_key() != console.store_key());
        all.push(console.clone());
        self.write(&all)
    }

    /// Removes every entry for this address. `false` when there was none.
    pub fn forget(&self, host: &str) -> Result<bool, String> {
        let (mut all, _) = self.load()?;
        let before = all.len();
        all.retain(|c| c.host != host);
        if all.len() == before {
            return Ok(false);
        }
        self.write(&all)?;
        Ok(true)
    }

    fn write(&self, consoles: &[PairedConsole]) -> Result<(), String> {
        let secrets = |c: &PairedConsole| {
            let mut s = Map::new();
            s.insert("registrationKey".into(), bytes_value(&c.registration_key));
            s.insert("companion".into(), bytes_value(&c.companion));
            if let Some(pin) = &c.login_pin {
                s.insert("loginPIN".into(), Value::from(pin.as_str()));
            }
            if let Some(token) = &c.rolled_token {
                s.insert("rolledToken".into(), bytes_value(token));
            }
            s
        };
        let sealed = if self.protection == Protection::Dpapi {
            let plain: Vec<String> = consoles
                .iter()
                .map(|c| to_base64(Value::Object(secrets(c)).to_string().as_bytes()))
                .collect();
            let out = dpapi(true, &plain)?;
            out.into_iter()
                .map(|b| b.map(|b| String::from_utf8_lossy(&b).into_owned()))
                .collect::<Option<Vec<String>>>()
                .ok_or("DPAPI refused to seal a record; nothing was saved")?
        } else {
            Vec::new()
        };
        let items: Vec<Value> = consoles
            .iter()
            .enumerate()
            .map(|(n, c)| {
                let mut o = Map::new();
                o.insert("host".into(), json!(c.host));
                o.insert("name".into(), json!(c.name));
                o.insert("consoleID".into(), json!(c.console_id));
                o.insert("accountID".into(), json!(c.account_id));
                o.insert("family".into(), json!(c.family()));
                o.insert("deviceID".into(), bytes_value(&c.device_id));
                if c.supports_gcm {
                    o.insert("supportsGCM".into(), Value::Bool(true));
                }
                if let Some(blob) = sealed.get(n) {
                    // Empty where the Mac's decoder expects the fields; the real ones are in the seal.
                    o.insert("registrationKey".into(), json!([]));
                    o.insert("companion".into(), json!([]));
                    o.insert("protected".into(), Value::from(format!("{DPAPI_PREFIX}{blob}")));
                } else {
                    o.extend(secrets(c));
                }
                Value::Object(o)
            })
            .collect();
        let text = serde_json::to_string_pretty(&Value::Array(items)).map_err(|e| e.to_string())?;
        write_private(&self.directory, &self.file(), text.as_bytes())
    }
}

/// Writes through a temporary file created owner-only, then renames, so there is no moment the file is
/// readable by anyone else or half-written.
fn write_private(directory: &Path, file: &Path, data: &[u8]) -> Result<(), String> {
    let fail = |e: std::io::Error| format!("could not save to {}: {e}", directory.display());
    create_private_dir(directory).map_err(fail)?;
    let temporary = directory.join(".pairings.json.new");
    let _ = std::fs::remove_file(&temporary);
    {
        use std::io::Write;
        let mut f = open_private(&temporary).map_err(fail)?;
        f.write_all(data).map_err(fail)?;
        f.sync_all().map_err(fail)?;
    }
    std::fs::rename(&temporary, file).map_err(fail)
}

#[cfg(unix)]
fn create_private_dir(directory: &Path) -> std::io::Result<()> {
    use std::os::unix::fs::DirBuilderExt;
    std::fs::DirBuilder::new().recursive(true).mode(0o700).create(directory)
}

#[cfg(not(unix))]
fn create_private_dir(directory: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(directory)
}

#[cfg(unix)]
fn open_private(path: &Path) -> std::io::Result<std::fs::File> {
    use std::os::unix::fs::OpenOptionsExt;
    std::fs::OpenOptions::new().write(true).create_new(true).mode(0o600).open(path)
}

#[cfg(not(unix))]
fn open_private(path: &Path) -> std::io::Result<std::fs::File> {
    std::fs::OpenOptions::new().write(true).create_new(true).open(path)
}

const B64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub(crate) fn to_base64(data: &[u8]) -> String {
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let b = [chunk[0], *chunk.get(1).unwrap_or(&0), *chunk.get(2).unwrap_or(&0)];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        for k in 0..4 {
            if k <= chunk.len() {
                out.push(B64[((n >> (18 - 6 * k)) & 63) as usize] as char);
            } else {
                out.push('=');
            }
        }
    }
    out
}

#[cfg(any(windows, test))]
pub(crate) fn from_base64(text: &str) -> Option<Vec<u8>> {
    let t = text.trim().trim_end_matches('=');
    let mut out = Vec::with_capacity(t.len() * 3 / 4);
    let mut acc = 0u32;
    let mut bits = 0;
    for c in t.bytes() {
        let v = B64.iter().position(|&x| x == c)? as u32;
        acc = (acc << 6) | v;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((acc >> bits) as u8);
            acc &= (1 << bits) - 1;
        }
    }
    Some(out)
}

/// DPAPI (CurrentUser scope, with an entropy label of the lab's own) over each base64 line, through the
/// in-box Windows PowerShell. Seals when `protect`, opens otherwise. The data goes over standard input,
/// never on a command line. One entry per input, `None` where that entry could not be processed.
#[cfg(windows)]
fn dpapi(protect: bool, items: &[String]) -> Result<Vec<Option<Vec<u8>>>, String> {
    use std::io::Write;
    use std::process::{Command, Stdio};

    let verb = if protect { "Protect" } else { "Unprotect" };
    // Each line in, one line out: base64, or an empty line for an entry that failed.
    let script = format!(
        "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.Security; \
         $e=[Text.Encoding]::UTF8.GetBytes('Ripcord protocol-lab pairing'); \
         foreach($l in [Console]::In.ReadToEnd().Split([char]10)){{ $l=$l.Trim(); if($l.Length -eq 0){{continue}}; \
         try{{ [Console]::Out.WriteLine([Convert]::ToBase64String([Security.Cryptography.ProtectedData]::{verb}(\
         [Convert]::FromBase64String($l),$e,'CurrentUser'))) }} catch {{ [Console]::Out.WriteLine('') }} }}"
    );
    let root = std::env::var_os("SystemRoot").map_or_else(|| PathBuf::from(r"C:\Windows"), PathBuf::from);
    let exe = root.join("System32").join("WindowsPowerShell").join("v1.0").join("powershell.exe");
    let mut child = Command::new(&exe)
        .args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", &script])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|e| format!("DPAPI is reached through Windows PowerShell, which did not start: {e}"))?;
    {
        let mut stdin = child.stdin.take().ok_or("no stdin to Windows PowerShell")?;
        stdin.write_all(items.join("\n").as_bytes()).map_err(|e| e.to_string())?;
    }
    let output = child.wait_with_output().map_err(|e| e.to_string())?;
    if !output.status.success() {
        return Err("DPAPI through Windows PowerShell failed; nothing was read or saved".to_owned());
    }
    let text = String::from_utf8_lossy(&output.stdout);
    let lines: Vec<&str> = text.lines().collect();
    if lines.len() != items.len() {
        return Err("DPAPI through Windows PowerShell answered the wrong number of entries".to_owned());
    }
    Ok(lines
        .iter()
        .map(|l| {
            let l = l.trim();
            if l.is_empty() { None } else { from_base64(l) }
        })
        .map(|b| if protect { b.map(|b| to_base64(&b).into_bytes()) } else { b })
        .collect())
}

#[cfg(not(windows))]
fn dpapi(_protect: bool, items: &[String]) -> Result<Vec<Option<Vec<u8>>>, String> {
    if items.is_empty() {
        return Ok(Vec::new());
    }
    Err("this pairings file was sealed with DPAPI on Windows and cannot be opened here".to_owned())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("ripcord-lab-store-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        d
    }

    fn sample(host: &str, id: &str) -> PairedConsole {
        PairedConsole {
            host: host.into(),
            name: "Test Console".into(),
            console_id: id.into(),
            account_id: "1".into(),
            is_ps5: true,
            registration_key: b"1a2b3c4d".to_vec(),
            companion: vec![0x3c; 16],
            device_id: vec![7; 16],
            login_pin: Some("0000".into()),
            supports_gcm: false,
            rolled_token: None,
        }
    }

    #[test]
    fn base64_round_trips() {
        for n in 0..20 {
            let data: Vec<u8> = (0..n).map(|i| (i * 37 + 5) as u8).collect();
            assert_eq!(from_base64(&to_base64(&data)).unwrap(), data);
        }
        assert_eq!(to_base64(b"any carnal pleas"), "YW55IGNhcm5hbCBwbGVhcw==");
    }

    #[test]
    fn records_save_replace_and_forget_in_the_mac_format() {
        let dir = temp("plain");
        let store = PairingStore::new(dir.clone(), Protection::Plain);
        assert!(store.load().unwrap().0.is_empty(), "no file is no records");
        store.save(&sample("127.0.0.1", "A")).unwrap();
        store.save(&sample("127.0.0.2", "B")).unwrap();
        let mut replaced = sample("127.0.0.3", "A");
        replaced.name = "Moved".into();
        store.save(&replaced).unwrap();
        let (all, problems) = store.load().unwrap();
        assert!(problems.is_empty());
        assert_eq!(all.len(), 2);
        assert!(all.iter().any(|c| c.host == "127.0.0.3" && c.name == "Moved"));
        assert!(all[0].registration_key == b"1a2b3c4d" && all[0].login_pin.as_deref() == Some("0000"));

        // The Mac lab's field names, so a pairing carries over.
        let text = std::fs::read_to_string(store.file()).unwrap();
        for key in [
            "\"host\"",
            "\"consoleID\"",
            "\"accountID\"",
            "\"family\"",
            "\"registrationKey\"",
            "\"deviceID\"",
        ] {
            assert!(text.contains(key), "{key}");
        }

        assert!(store.forget("127.0.0.2").unwrap());
        assert!(!store.forget("127.0.0.2").unwrap());
        assert_eq!(store.load().unwrap().0.len(), 1);
        let _ = std::fs::remove_dir_all(dir);
    }

    #[cfg(unix)]
    #[test]
    fn the_file_is_owner_only() {
        use std::os::unix::fs::PermissionsExt;
        let dir = temp("mode");
        let store = PairingStore::new(dir.clone(), Protection::OwnerOnlyFile);
        store.save(&sample("127.0.0.1", "A")).unwrap();
        let mode = std::fs::metadata(store.file()).unwrap().permissions().mode() & 0o777;
        assert_eq!(mode, 0o600);
        let _ = std::fs::remove_dir_all(dir);
    }

    /// Runs Windows PowerShell locally; nothing leaves the machine.
    #[cfg(windows)]
    #[test]
    fn dpapi_seals_the_secrets_and_opens_them_again() {
        let dir = temp("dpapi");
        let store = PairingStore::new(dir.clone(), Protection::Dpapi);
        store.save(&sample("127.0.0.1", "A")).unwrap();
        let text = std::fs::read_to_string(store.file()).unwrap();
        assert!(text.contains("dpapi:"), "sealed");
        assert!(!text.contains("0000") && !text.contains("49,"), "no secret in the clear");
        let (all, problems) = store.load().unwrap();
        assert!(problems.is_empty(), "{problems:?}");
        assert_eq!(all[0].registration_key, b"1a2b3c4d");
        assert_eq!(all[0].companion, vec![0x3c; 16]);
        assert_eq!(all[0].login_pin.as_deref(), Some("0000"));
        let _ = std::fs::remove_dir_all(dir);
    }
}
