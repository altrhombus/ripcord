//! The LAN commands' argument handling and output: what `protocol-lab <command>` does, with the printer,
//! the pairing store and the network as parameters, so the tests run every command against a loopback
//! console exactly as the binary runs it against a real one.

use std::net::Ipv4Addr;
use std::path::Path;
use std::time::Duration;

use ripcord_proto::RandomSource;

use crate::lan::{self, ConnectOptions, Net, PairRequest, Woken};
use crate::redact::Out;
use crate::store::{PairingStore, Protection};

pub const USAGE: &str = "\
Ripcord protocol-lab: the protocol harness on the Rust engine

Console names, addresses, ids, MACs and keys print as placeholders (docs/README.md, \"Redaction
placeholders\"); add --show-identifiers anywhere to see them raw, for your own terminal and never for a
record. The registration key, the RP-Key and the passcodes are never printed, with or without it.

usage: protocol-lab <command> [options]      protocol-lab <command> --help

  vectors [--out <dir>] [--os-version <major.minor>]
                        write the known-answer vector files (default dir: ports/libripcord/tests/vectors,
                        under the current directory). --os-version overrides the host OS version the
                        rendezvous vectors carry
  check                 whether this build carries the interop constants, and where pairings are kept
  discover [host...]    SRCH for consoles and list each one that answers, awake or resting
  pair <host> <PIN> <account-id>
                        PIN-pair with a console showing Settings > System > Remote Play > Pair Device
  consoles              list the consoles the lab has paired with
  forget <host>         remove the pairing for that address
  wake <host>           wake a paired console from rest and wait until it reports awake
  connect <host>        stream from a paired console: stages, first picture, frames, loss and round
                        trip, then a clean goodbye. Nothing is decoded or rendered

  --store <dir>         where pairings are kept (also RIPCORD_LAB_DIR). By default Ripcord/lab under
                        %APPDATA%, ~/Library/Application Support (the Mac lab's, so pairings carry
                        over) or $XDG_CONFIG_HOME. The registration key, RP-Key and any login passcode
                        are sealed with DPAPI (current user) on Windows, through the in-box Windows
                        PowerShell; elsewhere the file is owner-only (0600)

The LAN only. The account (cloud) commands of the dotnet ProtocolLab and the Mac's ripcord-lab -- signin,
cloud, account pairing, the rendezvous routes -- are not here: the engine has no cloud tier yet. These
commands speak only to the console named, or to the LAN broadcast address for a discover with no host.";

const DISCOVER_HELP: &str = "\
usage: protocol-lab discover [host...] [--wait <ms>] [--ps5|--ps4]

  With no host the SRCH probe is broadcast on the LAN; with hosts it goes to each directly, which is what
  reaches a console on a network that filters broadcast. The probe repeats every 500 ms for the window
  (--wait, default 3000 ms). Both families by default (PS5 on UDP 9302, PS4 on 987).";

const PAIR_HELP: &str = "\
usage: protocol-lab pair <host> <PIN> <account-id> [--v2]

  PIN registration on TCP 9295. Open Settings > System > Remote Play > Pair Device on the console; <PIN> is
  the 8 digits it shows. <account-id> is the PSN account id, 19 decimal digits or 16 hex characters. The
  console is asked first (SRCH) for its family, name and id, and must be awake. The record is saved to the
  pairing store; its registration key and RP-Key are never printed.

  --v2    pair a PS5 as v2: send RP-Hmac under the bundled registration key, and record whether the console
          answers RP-SupportGcm, which is what `connect --v2` then needs. A PS5 answered the engine's RP-Hmac
          (2026-12-16, through the dotnet client's seam); this command itself hasn't met a console [X]";

const WAKE_HELP: &str = "\
usage: protocol-lab wake <host> [--timeout <s>]

  Sends WAKEUP to a paired console (from the vendor's source port where it can be bound) and polls SRCH
  until it reports awake, resending every 5 s. Default budget 30 s.";

const CONNECT_HELP: &str = "\
usage: protocol-lab connect <host> [options]

  The LAN connect sequence to a paired console (/sess/init, /sess/ctrl, sign-in, senkusha, the stream's
  Takion and key agreement), then counting until the bound, then a goodbye.

  --seconds <n>         stream this long once the stream is ready (default 20)
  --frames <n>          stop after this many video frames instead
  --bitrate <kbps>      the bitrate asked for (default 10000)
  --fps <30|60>         default 60
  --1080                1920x1080 rather than 1280x720
  --hevc                allow HEVC (default H.264 only)
  --passcode <digits>   the console's login passcode, when its user is locked (RIPCORD_CONSOLE_PASSCODE
                        works too). Without either, the lab asks on the terminal
  --rest                ask the console to rest as part of the goodbye
  --no-wake             do not check (and wake) the console first
  --v2                  ask for the PS5's v2 control plane (opt-in; it has never streamed on hardware). A
                        rolled token kept with the pairing keys it; without one, the bundled registration
                        key does. A token the session rolls to is saved with the pairing, never printed
  --supports-gcm        treat the console as taking v2 although the pairing doesn't record it, until the
                        engine's PIN pairing records RP-SupportGcm itself
  --verbose             print the engine's debug lines too";

/// What the commands run against.
pub struct Lab {
    pub out: Out,
    pub store: PairingStore,
    pub net: Net,
    /// A fresh CSPRNG source per use.
    pub random: fn() -> RandomSource,
    /// Whether a terminal is there to ask for a passcode.
    pub interactive: bool,
}

/// The store directory with the home directory shown as `~`, so the account name stays off the record.
fn shown_dir(dir: &Path) -> String {
    let full = dir.display().to_string();
    for var in ["USERPROFILE", "HOME"] {
        if let Some(home) = std::env::var_os(var).map(|h| h.to_string_lossy().into_owned())
            && !home.is_empty()
            && let Some(rest) = full.strip_prefix(&home)
        {
            return format!("~{rest}");
        }
    }
    full
}

fn take_value<'a>(rest: &mut impl Iterator<Item = &'a String>, flag: &str) -> Result<&'a String, String> {
    rest.next().ok_or_else(|| format!("{flag} needs a value"))
}

fn number<T: std::str::FromStr>(text: &str, flag: &str) -> Result<T, String> {
    text.parse().map_err(|_| format!("{flag}: {text:?} is not a number"))
}

impl Lab {
    /// Teaches the redactor what this run may print: the stored consoles' names and addresses, every address
    /// on the command line (each is a console's), and the leak guard's denylist.
    pub fn learn(&mut self, args: &[String]) {
        if self.out.show_identifiers {
            return;
        }
        for a in args {
            if a.parse::<Ipv4Addr>().is_ok() {
                self.out.redactor.learn_console_address(a);
            }
        }
        if let Ok((all, _)) = self.store.load() {
            for c in all {
                self.out.redactor.learn_name(&c.name);
                self.out.redactor.learn_console_address(&c.host);
                self.out.redactor.deny(&c.console_id);
            }
        }
        self.out.learn_denylist();
    }

    /// Runs one command (`args[0]`); the exit code.
    pub fn run(&mut self, args: &[String]) -> u8 {
        let command = args.first().map_or("", String::as_str);
        let rest = &args[args.len().min(1)..];
        if rest.iter().any(|a| a == "--help" || a == "-h") {
            let help = match command {
                "discover" => DISCOVER_HELP,
                "pair" => PAIR_HELP,
                "wake" => WAKE_HELP,
                "connect" => CONNECT_HELP,
                _ => USAGE,
            };
            self.out.say(help);
            return 0;
        }
        let result = match command {
            "check" => self.check(),
            "discover" => self.discover(rest),
            "pair" => self.pair(rest),
            "consoles" => self.consoles(),
            "forget" => self.forget(rest),
            "wake" => self.wake(rest),
            "connect" => self.connect(rest),
            "help" | "--help" | "-h" => {
                self.out.say(USAGE);
                return 0;
            }
            "" => Err("no command".to_owned()),
            other => Err(format!("unknown command: {other}")),
        };
        match result {
            Ok(code) => code,
            Err(e) => {
                self.out.warn(&format!("{command}: {e}"));
                if command.is_empty() || e.starts_with("unknown") || e.starts_with("usage") {
                    self.out.warn(USAGE);
                }
                2
            }
        }
    }

    fn check(&mut self) -> Result<u8, String> {
        let bundled = ripcord_proto::halyard::constants_bundled();
        self.out.say("key agreement:     RustCrypto (P-256, P-521)");
        self.out.say(&format!("interop constants: {}", if bundled { "bundled" } else { "ABSENT" }));
        self.out.say(&format!(
            "pairings:          {} ({})",
            shown_dir(&self.store.file()),
            self.store.protection.describe()
        ));
        Ok(if bundled { 0 } else { 1 })
    }

    fn discover(&mut self, args: &[String]) -> Result<u8, String> {
        let mut hosts = Vec::new();
        let mut wait = 3000u64;
        let mut families = vec![true, false];
        let mut rest = args.iter();
        while let Some(a) = rest.next() {
            match a.as_str() {
                "--wait" => wait = number(take_value(&mut rest, "--wait")?, "--wait")?,
                "--ps5" => families = vec![true],
                "--ps4" => families = vec![false],
                other => hosts.push(lan::parse_ipv4(other)?),
            }
        }
        let found = lan::search(&self.net, &families, &hosts, Duration::from_millis(wait))?;
        if found.is_empty() {
            self.out.say(&format!("no console answered within {wait} ms"));
            return Ok(1);
        }
        for f in &found {
            self.out.redactor.learn_name(&f.console.host_name);
            self.out.redactor.learn_console_address(&f.address.to_string());
            self.out.redactor.deny(&f.console.host_id);
        }
        for f in &found {
            let c = &f.console;
            let state = if c.is_awake { "awake" } else { "resting" };
            self.out.say(&format!(
                "{}  {:<15}  {state:<7}  {}  (system {}, id {})",
                c.host_type, f.address, c.host_name, c.system_version, c.host_id
            ));
        }
        Ok(0)
    }

    fn pair(&mut self, args: &[String]) -> Result<u8, String> {
        let v2 = args.iter().any(|a| a == "--v2");
        let args: Vec<&String> = args.iter().filter(|a| *a != "--v2").collect();
        let [host, pin, account] = args[..] else {
            return Err("usage: pair <host> <PIN> <account-id> [--v2]".to_owned());
        };
        let address = lan::parse_ipv4(host)?;
        // Discovery first: it names the console, gives its id and family, and says whether it is awake.
        let found = lan::search(&self.net, &[true, false], &[address], Duration::from_secs(3))?;
        let Some(f) = found.into_iter().find(|f| f.address == address) else {
            return Err(format!("{host} did not answer discovery"));
        };
        self.out.redactor.learn_name(&f.console.host_name);
        self.out.redactor.deny(&f.console.host_id);
        if !f.console.is_awake {
            return Err(format!(
                "{} is resting; turn it on and open its Pair Device screen",
                f.console.host_name
            ));
        }
        self.out.say(&format!("pairing with {} ({}, {host})...", f.console.host_name, f.console.host_type));
        let request = PairRequest {
            host: address,
            pin,
            account_id: account,
            is_ps5: f.is_ps5(),
            name: f.console.host_name.clone(),
            console_id: f.console.host_id.clone(),
            v2,
        };
        let mut random = (self.random)();
        let (paired, saw_arm) = lan::pair(&self.net, &request, &mut random)?;
        self.store.save(&paired)?;
        self.out.say(&format!(
            "paired with {} ({}, {}); arm probe {}; saved to {} ({})",
            paired.name,
            paired.family(),
            paired.host,
            if saw_arm { "answered" } else { "not answered" },
            shown_dir(&self.store.file()),
            self.store.protection.describe()
        ));
        if paired.supports_gcm {
            self.out.say("the console answered RP-SupportGcm: a v2 pairing, ready for connect --v2");
        } else if v2 {
            self.out.say("asked for v2, but the console didn't answer RP-SupportGcm: a v1 pairing");
        }
        Ok(0)
    }

    fn consoles(&mut self) -> Result<u8, String> {
        let (all, problems) = self.store.load()?;
        for p in problems {
            self.out.warn(&format!("note: {p}"));
        }
        if all.is_empty() {
            self.out.say(&format!("no paired consoles in {}", shown_dir(&self.store.file())));
        }
        for c in all {
            self.out.say(&format!("{}  {:<15}  {}  id {}", c.family(), c.host, c.name, c.console_id));
        }
        Ok(0)
    }

    fn forget(&mut self, args: &[String]) -> Result<u8, String> {
        let [host] = args else { return Err("usage: forget <host>".to_owned()) };
        if self.store.forget(host)? {
            self.out.say(&format!("forgot the pairing for {host}"));
            Ok(0)
        } else {
            self.out.say(&format!("no paired console at {host}"));
            Ok(1)
        }
    }

    fn wake(&mut self, args: &[String]) -> Result<u8, String> {
        let mut host = None;
        let mut timeout = 30u64;
        let mut rest = args.iter();
        while let Some(a) = rest.next() {
            match a.as_str() {
                "--timeout" => timeout = number(take_value(&mut rest, "--timeout")?, "--timeout")?,
                other if host.is_none() => host = Some(other.to_owned()),
                other => return Err(format!("unknown argument {other:?}")),
            }
        }
        let host = host.ok_or("usage: wake <host> [--timeout <s>]")?;
        let console = lan::paired(&self.store, &mut self.out, &host)?;
        let started = std::time::Instant::now();
        match lan::wake_if_resting(&self.net, &console, Duration::from_secs(timeout))? {
            Woken::AlreadyAwake => self.out.say(&format!("{} is already awake", console.name)),
            Woken::Woke { wakes_sent, from_vendor_port } => self.out.say(&format!(
                "{} is awake ({:.1} s, {wakes_sent} wake datagram(s), from the {} source port)",
                console.name,
                started.elapsed().as_secs_f64(),
                if from_vendor_port { "vendor's" } else { "an ephemeral" }
            )),
        }
        Ok(0)
    }

    fn connect(&mut self, args: &[String]) -> Result<u8, String> {
        let mut host = None;
        let mut options = ConnectOptions {
            passcode: std::env::var("RIPCORD_CONSOLE_PASSCODE").ok().filter(|p| !p.trim().is_empty()),
            ..Default::default()
        };
        let mut wake = true;
        let mut rest = args.iter();
        while let Some(a) = rest.next() {
            match a.as_str() {
                "--seconds" => options.seconds = number(take_value(&mut rest, "--seconds")?, "--seconds")?,
                "--frames" => options.frames = Some(number(take_value(&mut rest, "--frames")?, "--frames")?),
                "--bitrate" => {
                    options.bitrate_kbps = Some(number(take_value(&mut rest, "--bitrate")?, "--bitrate")?)
                }
                "--fps" => options.fps = Some(number(take_value(&mut rest, "--fps")?, "--fps")?),
                "--1080" => options.full_hd = true,
                "--hevc" => options.allow_hevc = true,
                "--passcode" => options.passcode = Some(take_value(&mut rest, "--passcode")?.clone()),
                "--rest" => options.rest_after = true,
                "--no-wake" => wake = false,
                "--v2" => options.v2 = true,
                "--supports-gcm" => options.supports_gcm = true,
                "--verbose" => options.verbose = true,
                other if host.is_none() && !other.starts_with("--") => host = Some(other.to_owned()),
                other => return Err(format!("unknown argument {other:?}")),
            }
        }
        options.prompt_passcode = options.passcode.is_none() && self.interactive;
        let host = host.ok_or("usage: connect <host> [options]")?;
        let mut console = lan::paired(&self.store, &mut self.out, &host)?;
        if console.device_id.is_empty() {
            // A record from elsewhere: this machine's RP-Did is made once and kept with the pairing.
            let mut id = vec![0u8; 16];
            let mut random = (self.random)();
            random(&mut id);
            console.device_id = id;
            self.store.save(&console)?;
        }
        if wake {
            // A resting console is woken first, as the dotnet client and the Mac lab do on connect.
            match lan::wake_if_resting(&self.net, &console, Duration::from_secs(30)) {
                Ok(Woken::AlreadyAwake) => {}
                Ok(Woken::Woke { wakes_sent, .. }) => {
                    self.out.say(&format!("{} woke ({wakes_sent} wake datagram(s))", console.name))
                }
                Err(e) => return Err(e),
            }
        }
        let family = console.family();
        self.out.say(&format!("connecting to {} ({family}, {host}) on the LAN...", console.name));
        let report = lan::connect(&self.net, &console, &options, &mut self.out, (self.random)())?;
        for line in lan::summary(&report) {
            self.out.say(&line);
        }
        // Commit-on-acceptance: the engine hands the token over only once the console accepted the
        // session's control plane, and the pairing keeps it for the next session (§2). Never printed.
        if let Some(token) = report.v2_next_token {
            console.rolled_token = Some(token.to_vec());
            console.supports_gcm |= report.control_v2;
            self.store.save(&console)?;
            self.out.say("v2: the session rolled the pairing's token; the new one is kept with the pairing");
        }
        Ok(if lan::succeeded(&report) { 0 } else { 1 })
    }
}

/// The lab as the binary runs it: the terminal, the platform's pairing store, the console's ports, the
/// platform CSPRNG. `--show-identifiers` and `--store <dir>` are taken out of `args` here.
pub fn from_command_line(args: &mut Vec<String>) -> Result<Lab, String> {
    let show = args.iter().any(|a| a == "--show-identifiers");
    args.retain(|a| a != "--show-identifiers");
    let mut directory = None;
    if let Some(i) = args.iter().position(|a| a == "--store") {
        if i + 1 >= args.len() {
            return Err("--store needs a directory".to_owned());
        }
        directory = Some(std::path::PathBuf::from(args.remove(i + 1)));
        args.remove(i);
    }
    let directory = directory
        .or_else(crate::store::default_directory)
        .ok_or("no home directory to keep pairings in; pass --store <dir>")?;
    use std::io::IsTerminal;
    Ok(Lab {
        out: Out::terminal(show),
        store: PairingStore::new(directory, Protection::for_platform()),
        net: Net::default(),
        random: lan::system_random,
        interactive: std::io::stdin().is_terminal(),
    })
}
