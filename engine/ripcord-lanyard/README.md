# ripcord-lanyard

The Lanyard (Xbox) SmartGlass protocol lab. Lanyard is Ripcord's codename for the Xbox backend
(`ConsolePlatform.Lanyard`); this crate is a research harness, not a client, and nothing links it.

It is built only from Ripcord's own specifications in `docs/protocol/`:

- `xbox-smartglass-lan.md` — LAN discovery (confirmed on our own console, `[W]`) and wake.
- `xbox-smartglass-session.md` — the Xbox Live-authenticated connect/session phase (`[C]`).

## What runs

- **Discovery and wake are complete.** They carry no cryptography, so the lab builds, sends and parses them
  end to end. The discovery probe matches the one our console answered.
- **The connect phase is scaffolding.** The framing, message typing and connect-request field order are in
  place, but two inputs are unresolved (`[X]` in the spec) and cannot be settled without a console:
  - the AES mode of the record cipher, and
  - an Xbox Live XSTS token for the handshake.

  So the record protection sits behind a `Crypto` seam (`src/crypto.rs`) whose stub returns
  `Unimplemented`. A connect attempt builds the cleartext framing and then stops at that seam. Filling it
  in is a hardware-session task.

## Commands

```
cargo run -p ripcord-lanyard --bin lanyard-lab -- probe-bytes            # print the discovery probe
cargo run -p ripcord-lanyard --bin lanyard-lab -- discover [targets...]  # probe and listen for a response
cargo run -p ripcord-lanyard --bin lanyard-lab -- wake <device-id> [targets...]
cargo run -p ripcord-lanyard --bin lanyard-lab -- connect-bytes          # show the connect framing up to the crypto seam
```
