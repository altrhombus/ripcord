//! `protocol-lab <command>`: the protocol harness on the Rust engine.
#![forbid(unsafe_code)]

use std::path::PathBuf;
use std::process::ExitCode;

use ripcord_protocol_lab::{commands, vectors};

const VECTORS_HELP: &str = "\
usage: protocol-lab vectors [--out <dir>] [--os-version <major.minor>]

  Writes the known-answer vector files (default dir: ports/libripcord/tests/vectors, under the current
  directory). --os-version overrides the host OS version the rendezvous vectors carry.";

fn main() -> ExitCode {
    let mut args: Vec<String> = std::env::args().skip(1).collect();
    // `vectors` prints file paths and counts only, and its output is unchanged from before the LAN commands.
    if args.first().map(String::as_str) == Some("vectors") {
        if args.iter().any(|a| a == "--help" || a == "-h") {
            println!("{VECTORS_HELP}");
            return ExitCode::SUCCESS;
        }
        return match run_vectors(&args[1..]) {
            Ok(()) => ExitCode::SUCCESS,
            Err(e) => {
                eprintln!("error: {e}");
                eprintln!("{VECTORS_HELP}");
                ExitCode::FAILURE
            }
        };
    }
    let mut lab = match commands::from_command_line(&mut args) {
        Ok(lab) => lab,
        Err(e) => {
            eprintln!("error: {e}");
            return ExitCode::from(2);
        }
    };
    if args.is_empty() {
        lab.out.say(commands::USAGE);
        return ExitCode::from(2);
    }
    lab.learn(&args);
    ExitCode::from(lab.run(&args))
}

fn run_vectors(args: &[String]) -> Result<(), String> {
    let mut out = vectors::default_dir();
    let mut os_version = vectors::host_os_version();
    let mut rest = args.iter();
    while let Some(arg) = rest.next() {
        match arg.as_str() {
            "--out" => out = PathBuf::from(rest.next().ok_or("--out needs a directory")?),
            "--os-version" => {
                let v = rest.next().ok_or("--os-version needs <major.minor>")?;
                os_version = vectors::parse_os_version(v).ok_or_else(|| format!("bad --os-version {v:?}"))?;
            }
            other => return Err(format!("unknown argument {other:?}")),
        }
    }

    if !vectors::constants_bundled() {
        return Err(
            "no bundled interop constants in this build (--no-default-features?); cannot emit vectors."
                .to_owned(),
        );
    }
    let files = vectors::generate(os_version)?;
    std::fs::create_dir_all(&out).map_err(|e| format!("could not create {}: {e}", out.display()))?;
    for file in &files {
        let path = out.join(file.name);
        std::fs::write(&path, &file.text).map_err(|e| format!("could not write {}: {e}", path.display()))?;
        println!("wrote {}", path.display());
        println!("{}", file.summary);
    }
    Ok(())
}
