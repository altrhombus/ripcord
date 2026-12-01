//! `protocol-lab <command>`: the protocol harness on the Rust engine.
#![forbid(unsafe_code)]

use std::path::PathBuf;
use std::process::ExitCode;

use ripcord_protocol_lab::vectors;

const USAGE: &str = "\
Ripcord protocol-lab

Commands:
  vectors [--out <dir>] [--os-version <major.minor>]
      write the known-answer vector files (default dir: ports/libripcord/tests/vectors, under the
      current directory). --os-version overrides the host OS version the rendezvous vectors carry.";

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let result = match args.first().map(String::as_str) {
        Some("vectors") => run_vectors(&args[1..]),
        Some(other) => Err(format!("unknown command: {other}")),
        None => Err("no command".to_owned()),
    };
    match result {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("error: {e}");
            eprintln!("{USAGE}");
            ExitCode::FAILURE
        }
    }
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
