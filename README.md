# Ripcord

**Your PlayStation, on more screens than you'd think.**

Ripcord is an independent PlayStation Remote Play client. It connects to your own PS5 or PS4, at home or
across the internet, and puts the game on the screen in front of you: a Windows PC, a Mac, and (because it
seemed like a good idea at the time) a PlayStation 3.

It's written from scratch, with no vendor code. [Provenance](#provenance) says how.

> **Not affiliated with Sony Interactive Entertainment.** "PlayStation", "PS5", "PS4" and "Remote Play" are
> their trademarks, used here only to describe compatibility. See [`NOTICE`](NOTICE).

---

## What it does

The Windows app is the main one, and the one heading for 1.0. It has been played on real PS5 and PS4
consoles.

- **Play at home or away.** Up to 1080p at 60 frames a second on your home network. Sign in to PlayStation
  Network and it reaches your console across the internet too, with no port forwarding.
- **Pair the way you like.** Type the code your console shows, or sign in and pick the console from your
  account.
- **It wakes the console for you.** A console in rest mode is woken when you connect, and a profile with a
  passcode is asked for it.
- **Use the controller you already have.** An Xbox pad, a DualSense over USB or Bluetooth, or the keyboard
  with your own key bindings. Pick up a different one mid-game and it just works.
- **HDR from a PS5,** on an HDR display or converted for an ordinary one.
- **A Windows 11 app that looks like one.**
- **No telemetry.** Ripcord talks to your console, to PlayStation Network if you sign in, and to public STUN
  servers when you play over the internet. That's it. See [`PRIVACY.md`](PRIVACY.md).

### On other screens

- **Mac.** A library of your consoles, pairing by sign-in or code, a stream window, Picture in Picture,
  recording, a menu bar extra, widgets and Shortcuts actions. Its command-line tool has streamed from a real
  PS5; the app itself hasn't met a console yet. iPhone, iPad and Apple TV share its code and build, but
  haven't run on a device ([the plan](docs/ios-plan.md)).
- **PlayStation 3.** Yes, really: a PS3 that runs homebrew streams 720p at 60 frames a second from a PS5 or
  PS4, on your home network. It pairs with the PS3's own on-screen keyboard, and its home screen looks at
  home on the XMB. See [`ports/ripcord-ps3`](ports/ripcord-ps3).
- **New 3DS.** The first port, and it streams a PS5. See [`ports/ripcord-3ds`](ports/ripcord-3ds).

## Where things stand

| Client | State |
|---|---|
| **Windows** | Streams PS5 and PS4, at home and over the internet. Heading for **1.0**: no download yet |
| **PlayStation 3** | Streams 720p60 from a PS5 or PS4. Builds from source; the `ps3-v1.1` package is waiting on a console run |
| **New 3DS** | Streams a PS5 |
| **macOS** | Streams from its command-line tool; the app is waiting for its first run against a console |
| **iPhone, iPad, Apple TV** | Builds for all three; not yet run on a device |
| **PS Vita** | Under way, not yet in the repository |
| **Linux** | Planned |

### What doesn't work yet

- **A Windows download.** Build from source for now; the release zip is part of 1.0.
- **DualSense extras:** haptics, adaptive triggers, the lightbar, motion and touchpad swipes. The buttons,
  sticks, triggers, PS button and touchpad click all work.
- **Two players.** Two controllers at once act as one player.
- **Playing away from home without signing in.** Internet play goes through your PlayStation Network account,
  and a PS5 has to be linked to it (pair by sign-in, or link it afterwards). With more than one PS4, only
  one can be woken from away.
- **Some networks.** Internet play needs a direct path between you and the console. Most home networks allow
  one; some phone hotspots and guest networks don't, or not every time. IPv6-only networks aren't supported.
- **A console paired by typed address** isn't followed when your router gives it a new address. Every other
  way of pairing is.
- **Dragging the window between an HDR display and an SDR one** mid-stream hasn't been checked. Start the
  stream on the display you'll watch it on.
- **Xbox consoles.** They're named in the app so the design has room for them, and there's nothing behind
  that yet.
- **Languages other than English.**

One more thing to weigh. Signing in uses your PlayStation Network account from software Sony didn't make
and doesn't support. Sony decides what it allows on its network, and Ripcord can't promise how it treats an
unofficial client. If that's a concern, play on your own network without signing in: pairing by code and
local streaming need no account.

### Your first ten minutes on Windows

There's no download yet, so this describes the zip that 1.0 will ship.

- **Windows 11, 25H2 or later.** An older Windows 11 may start it, but that isn't supported.
- **Unzip it somewhere it can stay,** not Downloads, and run `Ripcord.exe` from the `Ripcord` folder.
- **SmartScreen will warn you** the first time, because the zip isn't signed yet. Choose **More info**, then
  **Run anyway**.
- **Smart App Control blocks it outright.** It can be on by default on a new PC, and it refuses unsigned apps
  with no way round. Ripcord won't start on that PC until it's signed, which is planned.
- **Windows Firewall may ask about Ripcord** the first time it looks for your console. Allow it, at least on
  private networks. If the search finds nothing, check whether your network is set to Public.
- **Turn on Remote Play on the console first.** Ripcord notices when it's off and tells you where the setting
  is, but it can't flip it for you.
- **Pairing by code** needs the console awake, on the same network, with its 8-digit code on screen. The app
  tells you where to find it. **Pairing by sign-in** needs no code.
- **Waking from rest** needs the console's rest-mode network options turned on.
- **If your PS5 has HDR on,** choose **Best picture** when Ripcord first asks. It needs Microsoft's HEVC Video
  Extensions: many PCs have them already, and they're in the Microsoft Store otherwise. Without them, Ripcord
  falls back to the most compatible picture and says so.
- **Xbox controllers need nothing installed.** **About**, beside Settings, says whether controller support
  loaded.
- **An Xbox pad has no PS button,** and Windows keeps the Guide button for itself. The on-screen controls have
  a PS button for exactly this.

### What's next

1. **1.0 for Windows:** a download a stranger can install, pair and play with.
2. **The Mac app's first run against a console,** then its first release.
3. **iPhone, iPad and Apple TV** on real devices.
4. **A Linux client.**
5. **Pairing a console port from your desktop,** so a PS3 never needs its own keyboard dance.

[`ROADMAP.md`](ROADMAP.md) is the whole backlog, and [`docs/README.md`](docs/README.md) maps the rest of the
documentation.

---

## Building

### Windows (the dotnet client)

Windows 11 with the .NET 10 SDK, the Windows App SDK, a C++ toolchain (Visual Studio's Desktop C++
workload, or MSBuild) and a stable Rust toolchain (`rustup`): the build compiles the Rust engine,
`ripcord_engine.dll`, and ships it beside the app. **x64 and ARM64** are both first-class: an ARM64 machine
builds and runs everything natively, and either can cross-build the other once the target is installed
(`rustup target add aarch64-pc-windows-msvc`, or `x86_64-pc-windows-msvc`). The two native C++/WinRT projects
need MSBuild, not `dotnet build`:

```
msbuild Ripcord.slnx -restore -p:Platform=x64        # or -p:Platform=ARM64
dotnet run --project clients/windows/src/Ripcord.App/Ripcord.App.csproj
```

To make the self-contained release build (it carries its own .NET and Windows App SDK runtimes):

```
msbuild Ripcord.slnx -restore -p:Platform=x64 -p:Configuration=Release
dotnet publish clients/windows/src/Ripcord.App/Ripcord.App.csproj -c Release -p:Platform=x64
```

If `ripcord_engine.dll` is missing, the app says so and stops.

Build Release for handhelds: Debug builds of the native DLLs link the Visual C++ debug runtime, which a
machine without Visual Studio doesn't have. From WSL, pass `--artifacts-path` to keep build output off the
mounted tree.

### macOS, iPhone, iPad and Apple TV

macOS 26, Xcode and a stable Rust toolchain. The Xcode project builds the engine itself.
[`clients/apple/README.md`](clients/apple/README.md) has signing and release notes.

```
cd clients/apple
xcodebuild -project Ripcord.xcodeproj -scheme Ripcord -derivedDataPath build build        # the app
xcodebuild -project Ripcord.xcodeproj -scheme RipcordLab -derivedDataPath build build     # ripcord-lab
```

### The engine, the C core, and the tests

```
cd engine && cargo test --workspace --all-features                  # the Rust engine
make -C ports/libripcord/tests                                            # the C core
dotnet test clients/windows/tests/Ripcord.Protocol.Halyard.Tests/Ripcord.Protocol.Halyard.Tests.csproj
dotnet test clients/windows/tests/Ripcord.Presentation.Tests/Ripcord.Presentation.Tests.csproj
dotnet test clients/windows/tests/Ripcord.Protocol.Halyard.Native.Tests/Ripcord.Protocol.Halyard.Native.Tests.csproj
```

The .NET suites need no console, GPU or Windows, and run anywhere, Linux and WSL included. A few tests check
against real captures that aren't published. They skip themselves in a clean clone, so a green run doesn't
need them. The console ports build with their own toolchains; each port's README explains how.

---

## Layout

| Where | What |
|---|---|
| `clients/windows` | The dotnet client: the WinUI 3 app, its libraries, tests and tools |
| `clients/apple` | The Mac app, `ripcord-lab`, and iPhone, iPad and Apple TV |
| `engine/` | The Rust engine every first-class client runs on |
| `ports/` | The console ports, and the portable C core they share (`libripcord`) |
| `docs/` | The documentation, with the protocol specification in [`docs/protocol/`](docs/protocol/) |
| `tools/` | Repository tooling |

[`docs/architecture.md`](docs/architecture.md) has the project-by-project layout and the codenames
(`Halyard`, `Takion`, `Senkusha`) used throughout.

---

## Provenance

Ripcord is an interoperability implementation: it connects your own client to your own console, under your
own account. The protocol was worked out from the authors' own installed copies of the vendor client, the
authors' own captures of their own console and account, and public references (RFCs, NIST test vectors,
platform documentation). Where a value is an assumption rather than something our own evidence established,
it carries an `[X]` tag next to it in [`docs/protocol/`](docs/protocol/). Vendor code is cited by address only;
no vendor source, symbol names or log strings are reproduced.

Two generic values recovered from the vendor client are committed on purpose: about 4 KB of protocol
constants the console computes against (a registration-authentication key among them), and the application
OAuth credential the vendor's own client signs in with. Each is identical for every user and console, each can
be left out of a build (`-p:BundleInteropConstants=false`, `-p:BundleOAuthClient=false`), and nothing tied to
any user, console or account is included. [`NOTICE`](NOTICE) describes the methods and both values in full,
and [`docs/protocol-research-log.md`](docs/protocol-research-log.md) lists the captures, analyses and
references the specs cite.

*Nothing here is legal advice, and Ripcord makes no claim about how any law applies to it.*

---

## Reporting a problem

Open an issue saying what you did and what happened. If Ripcord crashed, attach
`%LocalAppData%\Ripcord\state\crash.log`; for a stream that misbehaved, the newest `session-trace-*.csv` from the
same folder, or the diagnostics file **F8** saves there. Read a file before you attach it:
[`PRIVACY.md`](PRIVACY.md) says what each one can contain. Security problems go to [`SECURITY.md`](SECURITY.md)
instead.

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md). Contributions need a DCO sign-off and the pull request template's
three confirmations about where protocol detail came from; `CONTRIBUTING.md` explains why.

---

## AI assistance disclosure

Ripcord is developed with heavy use of AI coding assistants, in its protocol research, implementation, tests
and documentation. Commits name the model in a `Co-Authored-By` trailer; seven lack it by mistake (two of
2026-08-02, two 3DS port commits of 2026-08-18, three of 2026-09-09) and were AI-assisted like the rest.

The assistant works under the rules in [`CONTRIBUTING.md`](CONTRIBUTING.md), the same as every contributor: it
is not used to obtain implementation detail from another Remote Play implementation, not its source,
constants, byte layouts or naming. A language model may have another implementation in its training data and
can reproduce it fluently without being asked, so the method is **derive first, then confirm against our own
evidence**: a value that can't be traced to a capture, our own analysis or a public reference is marked `[X]`
and derived properly.

---

## Licence

[Apache-2.0](LICENSE). See [`NOTICE`](NOTICE) for the interoperability and non-affiliation statement.

Apache-2.0 was chosen for its patent grant between contributors, and because it is compatible with Microsoft
Store distribution.
