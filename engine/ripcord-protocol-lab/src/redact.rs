//! Everything the LAN commands print goes through an [`IdentifierRedactor`], so a hardware run's output is
//! already safe to paste into the journal: console names, addresses, account ids, MACs, host ids and keys
//! come out as the placeholders `docs/README.md` lists ("Redaction placeholders"). `--show-identifiers`
//! prints them raw, for your own terminal only.
//!
//! The rules are those of the dotnet client's `IdentifierRedactor` and the Mac's, ported without a regex
//! crate. By shape: IPv4 addresses, dotted or in the Host header's padded columns, except the loopback,
//! unspecified, broadcast, multicast, documentation and synthetic-LAN ones, which identify nothing;
//! 19-digit numbers, an account id's shape; and hex of 12 or more digits with a letter or a separator in
//! it, which is every MAC, host id, device id and key. By value: the names and console addresses it has been
//! taught, the values it is told to deny, and the `PS5-123` shape of a default console name. An untaught
//! name of ordinary shape passes, which is why the lab teaches it every name it meets.
//!
//! **Secrets are a separate matter.** The registration key, the RP-Key (companion), the pairing PIN and the
//! login passcode are never handed to the printer at all, with or without `--show-identifiers`: redaction
//! is the second line, not the first. (The dotnet lab's `register` still prints the record; ROADMAP.md
//! wants it routed through the redactor. This lab follows the stricter Mac lab.)

use std::collections::BTreeSet;
use std::io::Write;
use std::path::{Path, PathBuf};

/// The placeholders, as `docs/README.md` lists them.
pub const HOSTNAME: &str = "<hostname>";
pub const REDACTED: &str = "<redacted>";
pub const CONSOLE_IP: &str = "<console-ip>";
pub const CLIENT_IP: &str = "<client-ip>";

#[derive(Clone, Debug, Default)]
pub struct IdentifierRedactor {
    /// Lowercased, for a case-insensitive match.
    names: BTreeSet<String>,
    denied: BTreeSet<String>,
    console_addresses: BTreeSet<String>,
}

fn is_word(c: char) -> bool {
    c.is_alphanumeric() || c == '_'
}

fn eq_fold(a: char, b: char) -> bool {
    a == b || a.to_lowercase().eq(b.to_lowercase())
}

impl IdentifierRedactor {
    pub fn new() -> Self {
        Self::default()
    }

    /// A name that identifies real hardware; it becomes `<hostname>`.
    pub fn learn_name(&mut self, name: &str) {
        let n = name.trim();
        if n.chars().count() >= 2 {
            self.names.insert(n.to_lowercase());
        }
    }

    /// A console's address, so it reads `<console-ip>` rather than `<client-ip>`.
    pub fn learn_console_address(&mut self, address: &str) {
        let a = address.trim();
        if !a.is_empty() {
            self.console_addresses.insert(a.to_owned());
        }
    }

    /// A value that must never appear, whatever its shape; it becomes `<redacted>`.
    pub fn deny(&mut self, value: &str) {
        let v = value.trim();
        if v.chars().count() >= 3 {
            self.denied.insert(v.to_lowercase());
        }
    }

    pub fn redact(&self, line: &str) -> String {
        if line.is_empty() {
            return String::new();
        }
        let mut s = self.learned(line);
        s = default_names(&s);
        s = self.addresses(&s);
        s = account_shaped(&s);
        hex_runs(&s)
    }

    /// The taught names and denied values, longest first, as whole words: not inside a longer word, and
    /// not preceded by a dot or a dash.
    fn learned(&self, line: &str) -> String {
        if self.names.is_empty() && self.denied.is_empty() {
            return line.to_owned();
        }
        let mut all: Vec<(Vec<char>, bool)> = self
            .names
            .iter()
            .map(|n| (n.chars().collect(), self.denied.contains(n)))
            .chain(
                self.denied.iter().filter(|d| !self.names.contains(*d)).map(|d| (d.chars().collect(), true)),
            )
            .collect();
        all.sort_by_key(|a| std::cmp::Reverse(a.0.len()));
        let chars: Vec<char> = line.chars().collect();
        let mut out = String::with_capacity(line.len());
        let mut i = 0;
        'outer: while i < chars.len() {
            let before_ok = i == 0 || !(is_word(chars[i - 1]) || chars[i - 1] == '.' || chars[i - 1] == '-');
            if before_ok {
                for (needle, denied) in &all {
                    let end = i + needle.len();
                    if end <= chars.len()
                        && chars[i..end].iter().zip(needle).all(|(&a, &b)| eq_fold(a, b))
                        && (end == chars.len() || !(is_word(chars[end]) || chars[end] == '-'))
                    {
                        out.push_str(if *denied { REDACTED } else { HOSTNAME });
                        i = end;
                        continue 'outer;
                    }
                }
            }
            out.push(chars[i]);
            i += 1;
        }
        out
    }

    /// Dotted quads, also with the Host header's padding (`192.  0.  2.104`).
    fn addresses(&self, line: &str) -> String {
        let c: Vec<char> = line.chars().collect();
        let mut out = String::with_capacity(line.len());
        let mut i = 0;
        while i < c.len() {
            let starts = c[i].is_ascii_digit() && (i == 0 || !(c[i - 1].is_ascii_digit() || c[i - 1] == '.'));
            if starts && let Some((end, octets)) = quad(&c, i) {
                let original: String = c[i..end].iter().collect();
                match octets {
                    Some(o) if !benign(o) => {
                        let dotted = format!("{}.{}.{}.{}", o[0], o[1], o[2], o[3]);
                        out.push_str(if self.console_addresses.contains(&dotted) {
                            CONSOLE_IP
                        } else {
                            CLIENT_IP
                        });
                    }
                    _ => out.push_str(&original),
                }
                i = end;
                continue;
            }
            out.push(c[i]);
            i += 1;
        }
        out
    }
}

/// A digit run of 1 to 3 starting at `i`; anything longer is not an octet.
fn octet(c: &[char], i: usize) -> Option<usize> {
    let n = c[i..].iter().take_while(|x| x.is_ascii_digit()).count();
    (1..=3).contains(&n).then_some(i + n)
}

/// `(\d{1,3})\. {0,2}` three times and a fourth octet, not followed by a digit or a dot. The octets are
/// `None` when one is over 255, which leaves the text as it was.
#[allow(clippy::type_complexity)]
fn quad(c: &[char], start: usize) -> Option<(usize, Option<[u8; 4]>)> {
    let mut i = start;
    let mut values = [0u32; 4];
    for (k, v) in values.iter_mut().enumerate() {
        let end = octet(c, i)?;
        *v = c[i..end].iter().collect::<String>().parse().ok()?;
        i = end;
        if k < 3 {
            if c.get(i) != Some(&'.') {
                return None;
            }
            i += 1;
            let spaces = c[i..].iter().take_while(|&&x| x == ' ').count();
            if spaces > 2 {
                return None;
            }
            i += spaces;
            if !c.get(i).is_some_and(char::is_ascii_digit) {
                return None;
            }
        }
    }
    if c.get(i).is_some_and(|x| x.is_ascii_digit() || *x == '.') {
        return None;
    }
    let octets = values.iter().all(|&v| v <= 255).then(|| values.map(|v| v as u8));
    Some((i, octets))
}

/// Addresses that identify nothing: loopback, unspecified, broadcast, multicast, the RFC 5737
/// documentation ranges, and this project's synthetic LANs (docs/README.md).
fn benign(o: [u8; 4]) -> bool {
    match o[0] {
        127 | 0 => true,
        255 => o[1] == 255 && o[2] == 255 && o[3] == 255,
        224..=239 => true,
        10 => o[1] == 0 && o[2] == 0,
        172 => o[1] == 31 && o[2] == 0,
        192 => (o[1] == 168 && o[2] == 1) || (o[1] == 0 && o[2] == 2),
        198 => o[1] == 51 && o[2] == 100,
        203 => o[1] == 0 && o[2] == 113,
        _ => false,
    }
}

/// `\bPS[45]-\d{3}\b`: the name a console has before anybody renames it.
fn default_names(line: &str) -> String {
    let c: Vec<char> = line.chars().collect();
    let mut out = String::with_capacity(line.len());
    let mut i = 0;
    while i < c.len() {
        let fits = i + 7 <= c.len()
            && (i == 0 || !is_word(c[i - 1]))
            && c[i] == 'P'
            && c[i + 1] == 'S'
            && (c[i + 2] == '4' || c[i + 2] == '5')
            && c[i + 3] == '-'
            && c[i + 4..i + 7].iter().all(char::is_ascii_digit)
            && (i + 7 == c.len() || !is_word(c[i + 7]));
        if fits {
            out.push_str(HOSTNAME);
            i += 7;
        } else {
            out.push(c[i]);
            i += 1;
        }
    }
    out
}

/// Exactly nineteen digits in a run: an account id's shape.
fn account_shaped(line: &str) -> String {
    let c: Vec<char> = line.chars().collect();
    let mut out = String::with_capacity(line.len());
    let mut i = 0;
    while i < c.len() {
        if c[i].is_ascii_digit() {
            let n = c[i..].iter().take_while(|x| x.is_ascii_digit()).count();
            if n == 19 {
                out.push_str(REDACTED);
            } else {
                out.extend(&c[i..i + n]);
            }
            i += n;
        } else {
            out.push(c[i]);
            i += 1;
        }
    }
    out
}

/// `(?<![0-9A-Za-z])(?:0[xX])?[0-9A-Fa-f](?:[:-]?[0-9A-Fa-f]){11,}(?![0-9A-Za-z])`, redacted when the match
/// holds a letter or a separator: twelve or more plain decimal digits are a count or a timestamp far more
/// often than an id, and pass.
fn hex_runs(line: &str) -> String {
    let c: Vec<char> = line.chars().collect();
    let mut out = String::with_capacity(line.len());
    let mut i = 0;
    while i < c.len() {
        if (i == 0 || !c[i - 1].is_ascii_alphanumeric())
            && let Some(end) = hex_match(&c, i)
        {
            let m = &c[i..end];
            if m.iter().any(|x| x.is_ascii_alphabetic() || *x == ':' || *x == '-') {
                out.push_str(REDACTED);
            } else {
                out.extend(m);
            }
            i = end;
            continue;
        }
        out.push(c[i]);
        i += 1;
    }
    out
}

/// The end of the longest match at `start`, as the regex's backtracking would find it.
fn hex_match(c: &[char], start: usize) -> Option<usize> {
    let after_ok = |end: usize| c.get(end).is_none_or(|x| !x.is_ascii_alphanumeric());
    let attempt = |from: usize| -> Option<usize> {
        if !c.get(from).is_some_and(char::is_ascii_hexdigit) {
            return None;
        }
        let mut i = from + 1;
        let mut digits = 1;
        let mut best = None;
        loop {
            if digits >= 12 && after_ok(i) {
                best = Some(i);
            }
            let next = match c.get(i) {
                Some(x) if x.is_ascii_hexdigit() => i,
                Some(':' | '-') if c.get(i + 1).is_some_and(char::is_ascii_hexdigit) => i + 1,
                _ => break,
            };
            i = next + 1;
            digits += 1;
        }
        best
    };
    let prefixed = c.get(start) == Some(&'0') && matches!(c.get(start + 1), Some('x' | 'X'));
    prefixed.then(|| attempt(start + 2)).flatten().or_else(|| attempt(start))
}

/// Where the leak guard's denylist lives, relative to a repository root.
const DENYLIST: [&str; 4] = ["docs", "protocol", "captures", "leak-denylist.tsv"];

/// The leak guard's denylist (tools/leak-guard), found by walking up from `starts`. On the owner's machine it
/// names the real values; the shape rules already cover every hex, account-id and address entry, so only
/// the words are read: names, SSIDs, the online id, emails, and an account id's non-hex forms.
pub fn find_denylist(starts: &[PathBuf]) -> Option<PathBuf> {
    for start in starts {
        let mut dir: Option<&Path> = Some(start.as_path());
        while let Some(d) = dir {
            let candidate: PathBuf = DENYLIST.iter().fold(d.to_path_buf(), |p, part| p.join(part));
            if candidate.is_file() {
                return Some(candidate);
            }
            dir = d.parent();
        }
    }
    None
}

impl IdentifierRedactor {
    pub fn load_denylist(&mut self, text: &str) {
        for line in text.lines().filter(|l| !l.starts_with('#')) {
            let Some((kind, value)) = line.split_once('\t') else { continue };
            match kind {
                "name" => self.learn_name(value),
                "ssid" | "online-id" | "email" => self.deny(value),
                "account-id" if !value.chars().all(|c| c.is_ascii_hexdigit()) => self.deny(value),
                _ => {}
            }
        }
    }
}

/// Where the lab prints: every line through the redactor unless `--show-identifiers` was given.
pub struct Out {
    pub redactor: IdentifierRedactor,
    pub show_identifiers: bool,
    stdout: Box<dyn Write>,
    stderr: Box<dyn Write>,
}

impl Out {
    pub fn new(show_identifiers: bool, stdout: Box<dyn Write>, stderr: Box<dyn Write>) -> Self {
        Self { redactor: IdentifierRedactor::new(), show_identifiers, stdout, stderr }
    }

    /// The terminal: standard output and standard error.
    pub fn terminal(show_identifiers: bool) -> Self {
        Self::new(show_identifiers, Box::new(std::io::stdout()), Box::new(std::io::stderr()))
    }

    /// What a line becomes when printed.
    pub fn shown(&self, line: &str) -> String {
        if self.show_identifiers { line.to_owned() } else { self.redactor.redact(line) }
    }

    pub fn say(&mut self, line: &str) {
        let shown = self.shown(line);
        let _ = writeln!(self.stdout, "{shown}");
        let _ = self.stdout.flush();
    }

    /// A prompt, with no newline, flushed so it shows before the lab waits.
    pub fn prompt(&mut self, text: &str) {
        let shown = self.shown(text);
        let _ = write!(self.stdout, "{shown}");
        let _ = self.stdout.flush();
    }

    pub fn warn(&mut self, line: &str) {
        let shown = self.shown(line);
        let _ = writeln!(self.stderr, "{shown}");
        let _ = self.stderr.flush();
    }

    /// Teaches the redactor the leak guard's denylist, when one is found from the current directory or the
    /// executable's. Nothing to learn when identifiers are shown anyway.
    pub fn learn_denylist(&mut self) {
        if self.show_identifiers {
            return;
        }
        let mut starts = Vec::new();
        if let Ok(d) = std::env::current_dir() {
            starts.push(d);
        }
        if let Some(d) = std::env::current_exe().ok().and_then(|e| e.parent().map(Path::to_path_buf)) {
            starts.push(d);
        }
        if let Some(text) = find_denylist(&starts).and_then(|p| std::fs::read_to_string(p).ok()) {
            self.redactor.load_denylist(&text);
        }
    }
}

#[cfg(test)]
mod tests {
    //! The identifying inputs are assembled at run time rather than written down, so this file holds no
    //! value shaped like a real address, key or account id (as IdentifierRedactorTests.cs does).
    use super::*;

    fn dotted(o: [u32; 4]) -> String {
        o.map(|x| x.to_string()).join(".")
    }

    fn hex(start: u32, count: u32) -> String {
        (start..start + count).map(|i| format!("{:02x}", i & 0xff)).collect()
    }

    #[test]
    fn an_address_is_redacted_in_either_form_and_the_console_is_told_apart() {
        let mut r = IdentifierRedactor::new();
        let (console, client) = (dotted([172, 20, 0, 5]), dotted([172, 20, 0, 9]));
        r.learn_console_address(&console);
        assert_eq!(
            r.redact(&format!("registering with {console} from {client}")),
            "registering with <console-ip> from <client-ip>"
        );
        let padded = [172, 20, 0, 5].map(|x: u32| format!("{x:>3}")).join(".");
        assert_eq!(r.redact(&format!("Host: {padded}:9295")), "Host: <console-ip>:9295");
        assert_eq!(r.redact(&format!("peer {}", dotted([99, 1, 2, 3]))), "peer <client-ip>");
        assert_eq!(
            r.redact("192.0.2.4.5 and 192.0.2.1234 and 300.1.1.1"),
            "192.0.2.4.5 and 192.0.2.1234 and 300.1.1.1"
        );
    }

    #[test]
    fn addresses_that_identify_nothing_print_as_they_are() {
        let r = IdentifierRedactor::new();
        let line = "127.0.0.1 0.0.0.0 255.255.255.255 224.0.0.251 10.0.0.7 172.31.0.1 192.168.1.20 \
                    192.0.2.104 198.51.100.1 203.0.113.9 Host: 192.  0.  2.104:9295 version 10.0.26100.0";
        assert_eq!(r.redact(line), line);
    }

    #[test]
    fn keys_ids_and_macs_are_redacted_whatever_their_separators() {
        let r = IdentifierRedactor::new();
        let (key, mac) = (hex(0x10, 16), hex(0xa0, 6));
        let colons: Vec<&str> = (0..6).map(|i| &mac[i * 2..i * 2 + 2]).collect();
        let colons = colons.join(":");
        assert_eq!(r.redact(&format!("key {key}")), "key <redacted>");
        assert_eq!(r.redact(&format!("key 0x{}", key.to_uppercase())), "key <redacted>");
        assert_eq!(r.redact(&format!("key {key}f")), "key <redacted>");
        assert_eq!(r.redact(&format!("mac {colons} and {mac}")), "mac <redacted> and <redacted>");
        assert_eq!(r.redact(&format!("id {mac}-zz")), "id <redacted>-zz", "the regex's backtracking");
        assert_eq!(r.redact(&format!("id {mac}zz")), format!("id {mac}zz"), "inside a longer word");
        assert_eq!(r.redact("202122232425"), "202122232425", "plain decimal passes");
    }

    #[test]
    fn an_account_id_is_redacted_but_ordinary_numbers_are_not() {
        let r = IdentifierRedactor::new();
        let account = (1_000_000_000_000_000_000u64 + 4242).to_string();
        assert_eq!(r.redact(&format!("account {account}")), "account <redacted>");
        let plain = "5749 packets, 1727553600000 ms, 1920x1080 at 60";
        assert_eq!(r.redact(plain), plain);
    }

    #[test]
    fn learned_names_denied_values_and_default_names() {
        let mut r = IdentifierRedactor::new();
        r.learn_name("Den Box");
        r.deny("hunter-ssid");
        assert_eq!(r.redact(&format!("found den box and PS5-{}", 123)), "found <hostname> and <hostname>");
        assert_eq!(r.redact("wifi Hunter-SSID"), "wifi <redacted>");
        assert_eq!(r.redact("the den boxer"), "the den boxer", "a name inside a longer word is not the name");
        assert_eq!(r.redact("XPS5-1234"), "XPS5-1234");
    }

    #[test]
    fn the_denylist_teaches_words_only() {
        let mut r = IdentifierRedactor::new();
        let text = "# a comment\nname\tAttic Console\nssid\tsome-network\nemail\tsomeone@example.test\n\
                    account-id\tAbCdEfGh+0=\naccount-id\tabcdef\nmac\tignored\n";
        r.load_denylist(text);
        assert_eq!(r.redact("Attic Console on some-network"), "<hostname> on <redacted>");
        assert_eq!(r.redact("mail someone@example.test"), "mail <redacted>");
        assert_eq!(r.redact("id AbCdEfGh+0="), "id <redacted>");
        assert_eq!(r.redact("abcdef ignored"), "abcdef ignored");
    }

    #[test]
    fn show_identifiers_prints_raw() {
        let mut out = Out::new(true, Box::new(std::io::sink()), Box::new(std::io::sink()));
        out.redactor.learn_name("Den Box");
        let key = hex(0x10, 16);
        assert_eq!(out.shown(&format!("Den Box {key}")), format!("Den Box {key}"));
        out.show_identifiers = false;
        assert_eq!(out.shown(&format!("Den Box {key}")), "<hostname> <redacted>");
    }
}
