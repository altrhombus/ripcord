# Ripcord documentation

Start here to find the right file. Ripcord's documents are split by the question each one answers, not by
topic, so several cover the same subject from different angles.

## Which document answers which question

| Your question | Read |
|---|---|
| What is this, does it work, can I run it? | [`README.md`](../README.md) |
| What does it collect, and what does it keep? | [`PRIVACY.md`](../PRIVACY.md) |
| How is the code arranged, and what rules keep it that way? | [`architecture.md`](architecture.md) |
| What does the app look like, and what decides that? | [`design.md`](design.md) |
| What does each of Ripcord's own screens look like when it's finished, and how will we know? | [`showcase-plan.md`](showcase-plan.md) |
| What is the macOS client, what is it built on, and in what order? | [`macos-plan.md`](macos-plan.md) |
| What about iPhone, iPad, Apple TV and Apple Watch? | [`ios-plan.md`](ios-plan.md) |
| What do the iPhone, iPad and Apple TV apps look like? | [`clients/apple/RipcordMobile/DESIGN.md`](../clients/apple/RipcordMobile/DESIGN.md) |
| What does the Mac app look like, and what decides that? | [`clients/apple/DESIGN.md`](../clients/apple/DESIGN.md) |
| How do I build, test and release the Mac app? | [`clients/apple/README.md`](../clients/apple/README.md) |
| Which protocol engine does each client run, and how does the project get to one? | [`engine-plan.md`](engine-plan.md) |
| How do I build and test the Rust engine, and where does it differ from .NET and C? | [`engine/README.md`](../engine/README.md) |
| What did the engine's measurement runs show? | [`engine/BRINGUP.md`](../engine/BRINGUP.md) |
| **What is left to do?** | [`ROADMAP.md`](../ROADMAP.md) |
| **What are the sources behind each part of the spec?** | [`protocol-research-log.md`](protocol-research-log.md) |
| How does the PS5 Remote Play protocol actually work? | [`protocol/`](protocol/) |
| How does the v2 control plane (the PS5's GCM scheme) work, and how far is it implemented? | [`protocol/ps5-v2-control-plane.md`](protocol/ps5-v2-control-plane.md) |
| How would an Xbox (Lanyard) backend work, and where does that stand? (research-stage) | [`protocol/xbox-remoteplay-landscape.md`](protocol/xbox-remoteplay-landscape.md) |
| What do our own Xbox Remote Play captures show about the session and media? (observed) | [`protocol/xbox-remoteplay-transport.md`](protocol/xbox-remoteplay-transport.md) |
| In what order would I build a client from the spec? | [`protocol/IMPLEMENTATION.md`](protocol/IMPLEMENTATION.md) |
| My client gets this far and then fails; what does that symptom usually mean? | [`protocol/failure-signatures.md`](protocol/failure-signatures.md) |
| The dotnet client or a build fails in a way I half recognise; what does that symptom usually mean? | [`failure-signatures.md`](failure-signatures.md) |
| How would a console port pair through a desktop? (design, for review) | [`port-pairing.md`](port-pairing.md) |
| How should adding, linking and reaching a console work, wherever it is? (design, agreed, being built) | [`console-flow.md`](console-flow.md) |
| What is the portable C core the console ports share? | [`ports/libripcord/README.md`](../ports/libripcord/README.md) |
| How do I build or run a console port? | [The console ports](#the-console-ports), below |
| How do I contribute, and what must I attest to? | [`CONTRIBUTING.md`](../CONTRIBUTING.md) |

### Where each kind of record goes

- **A protocol finding:** its spec in [`protocol/`](protocol/), with its marker and date.
- **The evidence behind a finding:** an `*Evidence:*` line on its spec section, naming rows in
  [`protocol-research-log.md`](protocol-research-log.md), the index of what each capture, analysis and
  reference is.
- **A symptom and its cause:** the failure-signature tables
  ([`protocol/failure-signatures.md`](protocol/failure-signatures.md),
  [`failure-signatures.md`](failure-signatures.md)).
- **Open work:** [`ROADMAP.md`](../ROADMAP.md).
- **Landed work:** the commit message.

### The console ports

`ports/` is documented in its own tree, not here: a port's setup depends on its toolchain, and a second copy
under `docs/` would go stale. [`architecture.md`](architecture.md) has the layering and the rule about what
may be shared with `clients/`; these answer "what is it, and how do I build it".

| Document | Answers |
|---|---|
| [`ports/libripcord/README.md`](../ports/libripcord/README.md) | What the portable C99 core holds, and what the platform seam does and does not ask of an OS |
| [`ports/ripcord-3ds/README.md`](../ports/ripcord-3ds/README.md) | The 3DS port: status, layout, building |
| [`ports/ripcord-3ds/BRINGUP.md`](../ports/ripcord-3ds/BRINGUP.md) | Its dated bring-up record: what was measured on hardware |
| [`ports/ripcord-3ds/SETUP.md`](../ports/ripcord-3ds/SETUP.md) | Building it and getting it onto a console |
| [`ports/ripcord-3ds/HARDWARE-PROBES.md`](../ports/ripcord-3ds/HARDWARE-PROBES.md) | What each on-device probe measured |
| [`ports/ripcord-ps3/README.md`](../ports/ripcord-ps3/README.md) | The PS3 port: status, installing, building, licensing |
| [`ports/ripcord-ps3/BRINGUP.md`](../ports/ripcord-ps3/BRINGUP.md) | Its dated bring-up record: what was measured on hardware |
| [`ports/ripcord-ps3/SETUP.md`](../ports/ripcord-ps3/SETUP.md) | Toolchain, packaging, and the fast iteration loop |
| [`ports/ripcord-ps3/DECODE.md`](../ports/ripcord-ps3/DECODE.md) | The decoder investigation — why the console's own decoder, what it accepts, and the values no SDK header states |
| [`ports/ripcord-ps3/SHELL-DESIGN.md`](../ports/ripcord-ps3/SHELL-DESIGN.md) | The shell's design plan — what the on-console interface should be, and what nine comments in `source/ui/` argue with |

## What is deliberately not here

`docs/protocol/captures/`, the "captures folder", is gitignored and never published. It holds raw packet
captures, the working lab notebook with unredacted values, vendor↔ours name mappings, and
provenance-audit findings. Documents in the published tree cite it by filename so the trail is followable
by anyone who has their own captures, but its contents do not ship.

**Don't cite commit hashes in these documents.** A hash that no longer resolves looks checkable and isn't.
Cite a date and a document section instead, and let `git log` find the change. The repository was recreated
on 2026-11-17 with rewritten history, so hashes and pull request numbers from before then point at nothing.

**`README.md` states no test counts.** They go stale, so the test run is the source:

```
dotnet test clients/windows/tests/Ripcord.Protocol.Halyard.Tests/Ripcord.Protocol.Halyard.Tests.csproj
dotnet test clients/windows/tests/Ripcord.Presentation.Tests/Ripcord.Presentation.Tests.csproj
```

The published documents are written to stand alone without the captures folder. Values tied to a particular
console, account or session are redacted to stable placeholders; public IPv4 addresses are replaced with
[RFC 5737](https://www.rfc-editor.org/rfc/rfc5737) documentation addresses. Two more conventions apply.
**Private addresses are never taken from a real network either:** where a test or an
example needs one, it comes from a synthetic LAN (`10.0.0.0/24`, `172.31.0.0/24` or `192.168.1.0/24`), or
from an allowlist entry that says why not. And the one IPv6 endpoint value is replaced with a synthetic ULA
rather than an RFC 3849 documentation address, because what the socket hands you is a ULA and the form is the
interoperability fact. `PublishedTreeSweepTests` enforces the address rule in every spelling the protocol
uses (dotted, the Host header's padded columns, and byte arrays), and the leak guard below checks each commit
against the real values themselves. A value in the published tree that identifies real hardware or a real
account is a bug: report it as one, privately, per [`SECURITY.md`](../SECURITY.md).

## Redaction placeholders

The canonical set. A value tied to one console, account, session or network is replaced with the narrowest
of these that fits, so a reader can tell what was removed without seeing it:

| Placeholder | Stands for |
|---|---|
| `<redacted>` | anything with no more specific form below |
| `<registkey-wire>` / `<registkey-hex>` / `<registkey-dec>` | the three encodings of one registration key |
| `<ps4-registkey>` / `<ps4-companion>` | the PS4 equivalents |
| `<handshake-key>` | a session handshake key |
| `<duid>` | a device unique id |
| `<console-ip>` / `<client-ip>` | an address that identifies real hardware |
| `<passcode>` | the console's 8-digit pairing passcode or 4-digit login PIN |
| `<hostname>` / `<fqdn>` | a name that identifies real hardware |
| `<base64>` | a base64 value whose content is per-account or per-session |

`PublishedTreeSweepTests` enforces the absence of the values; this table is what to replace them with.
`ripcord-lab`, `ProtocolLab` and the engine's `protocol-lab` print these placeholders instead of the real
values by default (`IdentifierRedactor`), so a run's output can be copied into a record as it stands.
`--show-identifiers` prints the raw values, for your own terminal only.

## The leak guard

`PublishedTreeSweepTests` recognises a value by its shape, so it runs anywhere, CI included, but it cannot
know which values are real: the list of real ones is itself personal. The leak guard is the half that does
know, and it runs only where the captures folder exists, which is the owner's machine.

- **`tools/leak-guard/build-denylist.py`** reads the captures folder's own files and writes
  `docs/protocol/captures/leak-denylist.tsv`: the addresses, console names, account and online ids, SSIDs,
  MACs, emails and long hex values the captures hold, less anything the committed tree already carries.
  The list stays in the captures folder. Run it again after adding a capture; the guard warns when it is stale.
- **`tools/leak-guard/check.py`**, from the hooks in `.githooks`, refuses a commit whose added lines or
  message carry one of those values, and a push whose outgoing commits do. Addresses are matched in every
  spelling the protocol uses and hex through any separators. A refusal names the file, line and kind of
  value, never the value.
- **Turning it on** is one command in a clone that has the captures folder: `git config core.hooksPath .githooks`.
  `git commit --no-verify` skips the commit-time checks, and the push check still runs.
  `check.py --history` checks every local branch and tag by hand. GitHub keeps every pull request's commits
  reachable, so that scan does not cover what is published. `tools/leak-guard/test_check.py` tests the
  checker against a synthetic captures folder, and CI runs it, since CI has no real one.
- **When a refusal is wrong**, for a synthetic fixture that happens to match or a server address you mean
  to cite, record an exception: `python3 tools/leak-guard/check.py --allow CATEGORY VALUE "reason"`. It goes in
  `docs/protocol/captures/leak-allow.tsv`, beside the denylist and just as uncommitted, and takes effect at
  once. `LEAK_GUARD_SHOW=1` makes a refusal name the value on your own terminal, for a line long enough
  that the kind alone does not say which.

## Layout

```
docs/
  README.md                    this file
  architecture.md              how the code is arranged
  protocol-research-log.md     provenance: the index of evidence the specs cite
  protocol/                    the wire-protocol specification
    README.md                  spec index and provenance
    IMPLEMENTATION.md          build order and definition of done
    ps5-*.md                   PlayStation (Halyard) specification
    xbox-remoteplay-landscape.md  Xbox (Lanyard) research-stage landscape and plan
    xbox-remoteplay-transport.md  Xbox (Lanyard) observed session/media, from our captures
    dualsense-hid-report.md    controller HID report formats
    *.proto                    schemas, compiled into the build
    captures/                  CAPTURES FOLDER — gitignored, never published
```

Port documentation is not under `docs/`. It lives beside each port in `ports/*/`; see
[The console ports](#the-console-ports) for why.
