# Ripcord roadmap

This is what's left to do. Finished work comes off the list; the commit records it.

`[X]` means what it means everywhere else here: assumed, never confirmed against a console.

---

## 1.0 is back on

1.0 was paused from 2026-11-30 while the dotnet client moved onto the Rust engine. That move is done: the
engine is the only one the app runs, and the managed engine is deleted (the tag `managed-engine-final` is on
the last commit that had it). What it left open is under "The Rust engine" below. Most of 1.0's hardware
checks need running again on the engine.

## 1.0: the short version

The bar: someone other than the owner downloads Ripcord, pairs their own PS5 or PS4, and plays without
hitting a known bug. 1.0 is the dotnet client's. The console ports version on their own (a `ps3-v*` tag is the
PS3 port's release, not Ripcord's).

What's left, in order:

1. **The person-driven pass:** one checklist covering connect, the HUD, pairing, the first-run setup, input,
   the HDR display drag, Light theme, high contrast, scale and text size, and Narrator. The first part ran on
   2026-10-02.
2. **Tag a release candidate.** A `v1.0-rc1` tag builds the x64 and ARM64 zips into a draft release, which
   nobody sees until it's published. Those are what the next two steps install.
3. **Smoke-check it on ARM64.** The full run passed on 2026-10-05 from a local build, so the CI-built ARM64 zip
   only needs to start and stream on the Surface.
4. **Install it on a clean machine.** Pair, stream, sign in, and use an Xbox pad on a PC that has never had
   GameInput installed, from the zip CI built. It's also the first fresh install of the first-run setup. On a
   PC that can decode HEVC it preselects HEVC with HDR, and Skip setup leaves the defaults (1080p60 at
   20 Mbps, H.264). Try both.
5. **Tag `v1.0`,** with `SECURITY.md`'s version row and the release notes.

Everything else in this file can wait.

---

## Where things stand

| Client | State |
|---|---|
| **Windows** (the dotnet client) | Streams PS5 and PS4, on the LAN and over the internet. Heading for 1.0 |
| **PlayStation 3** | Streams 720p60 from a PS5 or PS4. Builds from source; `ps3-v1.1` is a draft until it has run on a console |
| **New 3DS** | Streams a PS5 |
| **macOS** | On the Rust engine. Streams from `ripcord-lab`; the app itself hasn't met a console yet |
| **iPhone, iPad, Apple TV** | Builds for all three; hasn't run on a device yet |
| **PS Vita** | Under way, not yet in the repository |

CI is green on every job, the nightly engine run (Miri plus the fuzzers) passes daily, and the engine
measures 0.92 µs a packet on Windows x64.

Out of scope: PS Plus cloud streaming, and Xbox Cloud Gaming (xCloud), each a hosted instance and not your
own console.

---

## The 1.0 checklist

1.0 ships when every line is true.

- [ ] A tagged release with x64 and ARM64 zips, and install steps checked on a machine without the SDK. The
      release job exists; nothing has been tagged yet.
- [ ] Ripcord's own HDR-to-SDR tone-map is right on every GPU and display path. A mid-session drag between
      displays is left (see Blocking 1.0).
- [ ] The 1.0 pass has been driven by a person, and whatever it finds is fixed or listed.
- [ ] No user-visible control is inert.
- [ ] `SECURITY.md` names a supported version, and private vulnerability reporting is on. The version table is
      written.
- [ ] The README states the limits a first-time user meets in their first ten minutes. Written; check it
      against the release candidate.

Already true: CI passes on a clean clone for every job; the GMAC window boundary
and the non-P521 curve gap are resolved; the ARM64 build starts, pairs and streams with both pads; the three
known defects (an Xbox pad beside a DualSense, HDR from the wrong display, a two-line console name) are fixed
and confirmed on hardware; and the defaults are 1080p60 at 20 Mbps, H.264 and no HDR, with HEVC and HDR a choice
in Settings.

**Decided.** The zip leads and an MSIX is optional. Signing is still open: a self-signed package asks each
user to trust a certificate as administrator, so Azure Artifact Signing is the one to try. The account tier
(sign-in, the account's console list, cloud wake and account pairing) is part of 1.0. The package requires
Windows 11 25H2 (build 26200). Every release ships an x64 zip and an ARM64 one.

**Out of 1.0, and said so in the release notes:** DualSense output (haptics, adaptive triggers, lightbar,
gyro, touchpad drag), the latency and quality polish below, WAN relay, trimming, translations, and a
purchased signing certificate.

---

## Blocking 1.0

### Packaging

- [ ] **Ripcord's HDR-to-SDR tone-map, on every GPU.** The Intel and NVIDIA GPUs match each other and the
      console's own screenshot, and it looks right on the Surface at 200%. A mid-session drag between an HDR
      and an SDR display is left.
- [ ] **The first-run setup, driven by a person:** the whole setup from Settings > Advanced > Run setup again,
      with a pad and without, pairing from it, Back on every step, and the picture question alone on an install
      that already has a console.
- [ ] **Clean-machine check.** Install the zip on a machine that has never had the SDK, then pair and stream.
      Sign in too: the web view's profile moved to `%LocalAppData%\Ripcord\WebView2`. Windows Sandbox is a
      clean Windows every launch, good for "does it start with nothing installed", though it won't pass pads
      or the GPU through.

### The couch, and the failure path

From the UX audit of 2026-12-28.

- [ ] **A pad-only player has no app controls in a stream.** Full screen, diagnostics and the on-screen PS
      button need a keyboard or mouse, and an Xbox pad cannot send the PS button at all. One answer: the exit
      hold opens a small pad-driven menu.
- [ ] **"Pair it again" needs a button, and a failed connect needs focus on its recovery action.** The
      refused-connect and incomplete-pairing messages tell the player to remove the console and pair it
      again, with nothing to press; reword them when the button exists. After a failure the first press is
      wasted, because focus is not on Try again.
- [ ] **Each stream writes a trace file, and Settings does not say so.** The last 20 are kept on this PC. Give
      it a Settings row: what it is, where it is, off, and clear.
- [ ] **The exit hint names the PS5's Create button whatever pad is held.** A DualShock 4 has Share.

### Discovery and the console list

- [ ] **The console list shows a reachable console as away or offline** (seen 2026-10-22). A previously paired
      console showed as "away" and a freshly re-paired one as "offline", while the same session's capture has
      its mDNS responses, the SRC3 probe and a successful LAN connect. Re-pairing also left two entries instead
      of updating one. Connectivity is fine; the status display is wrong, and it is not related to v2. One
      candidate, unconfirmed: a single lost SRCH, which the reachability probe read as silence. Since
      2026-12-16 the dotnet client sends SRCH three times per window. Next: see whether it still happens, and
      if so bisect the scan and console-list status path.
- [ ] **A PS4 that is not the account's primary answers the scan only while awake** (seen 2026-12-28), so it is
      offered as a console to add only then. Find whether it answers nothing at rest or something we don't read.

---

## After 1.0

### The dotnet client

- [ ] **Smaller things the hardware pass is likely to find more of.** Regression screenshots of the session
      page (light, dark, high contrast); eyeballing the stream in high contrast, and transparency-off; Narrator
      over the card grid; two open judgements (the connect screen's 112 px reserved gap, and whether the
      diagnostics strip should rise to a letterboxed picture's edge).
- [ ] **The rest of the 2026-12-28 UX audit**, largest first:
      - Flows: the consoles list never re-probes, and an offline card's action slot reads "Can't reach it";
        code pairing asks for a numeric account id with no way to find one signed out, and cannot be
        cancelled; settings errors sit in the collapsed Advanced section; Sign out and Reset to defaults act at
        once; a missing WebView2 gives no way forward; a
        desktop shortcut breaks on rename and a failed `--play` is silent.
      - Keyboard and pad: sign-in cannot be finished with a pad; forms don't submit on Enter; key rebinding has no Esc cancel; the soft
        keyboard is append-only with no echo; shortcuts are not named in tooltips and there is no Alt+Enter;
        Undo lasts 12 s with no Ctrl+Z.
      - Look: with transparency off the backdrop is removed, not left to fall back; the touch bar, exit hint
        and leave-progress have no fade; the pointer never hides over the stream; the sign-in dialog is larger
        than a `ContentDialog` allows; dialogs over the stream follow the Windows theme; key-binding rows have
        no gap; two page headings sit 2 px left of their content; the add-console results show an address and
        a raw system number.
      - Wording: about sixty more strings in the pattern of the ones already reworded, and messages still
        hard-coded in `Ripcord.Presentation.Halyard`.
      - Ideas: the connect animation in reverse on leaving; the console's name in a windowed stream's title
        bar; a compact always-on-top view; Xbox glyphs in the hint bar.
- [ ] **Leftovers from the showcase review** (2026-10-09): the failure screen wasn't looked at; at 225% text
      "Can't reach it" breaks onto two lines on the hero, and in the smallest window Settings opens with its
      title half scrolled away; the discovery row's system version (audit 6).
- [ ] **The title bar's gap at 200% scale** is WinUI's
      ([microsoft-ui-xaml#10344](https://github.com/microsoft/microsoft-ui-xaml/issues/10344)). Check each
      Windows App SDK release for the fix, and don't work around it before then.
- [ ] **Let people arrange their console list.** The list keeps pairing order (since 2026-12-16). Drag to
      reorder, with a keyboard and gamepad way to move a card too, saved through the store, which already
      keeps an updated console in its place.
- [ ] **Ask about signing in before the console scan?** Signed in, the account already knows your consoles,
      so finding them could become picking one. Decide when the Xbox backend reshapes setup.
- [ ] **A two-word name trims on a regular card at 150% text** ("Bedroom PS4" shows as "Bedroom…"): at that
      size the card has room for one line of name. Nothing is lost (the status line is kept, and the full name
      is in the tooltip). A design call: taller cards, or a smaller name at large text sizes.
- [ ] **Pad focus inside dialogs.** Directional focus doesn't reach into `ContentDialog`s: the rename dialog
      and `LoginPinDialog`.
- [ ] **The page renames** from the app plan: `ConsolesPage` → `HomePage`, `AddConsolePage` → `PairPage`,
      `KeyBindingsPage` → `ControlsPage`. After the hardware pass, so they don't move what it's checking.
- [ ] **A keyframe the decoder couldn't start from** is invisible today: the controller counts encoded frames,
      not decoded ones. Needs a decoded-frame count from `D3D12VideoDecodePipeline`.
- [ ] **Does the console card rejoin the tile?** A dark-theme look decision for a real screen (~30 minutes).
- [ ] **HDR through a second GPU.** Render on a GPU that doesn't drive the display, and HDR presents black
      while SDR comes through fine. Why is `[X]`; the guess is the SwapChainPanel's 10-bit format through the
      copy between GPUs, and an FP16 scRGB back buffer is the experiment. Until then that case is tone-mapped
      to SDR by Ripcord (since 2026-10-03), so nobody sees black, and Auto doesn't go there.
- [ ] **HDR set-ups nobody's tried yet:** a machine with only an NVIDIA GPU, and Auto on a laptop with a
      monitor on the dGPU's own port (every port on the test laptop, dock included, goes through the iGPU).
- [ ] **HDR changes the app doesn't notice:** turning "Use HDR" on or off mid-session without moving the
      window, and Settings while it's open.
- [ ] **The copied diagnostics report leaves out where zero-copy fell back.** The F3 panel says; the text
      doesn't.
- [ ] **Two WinUI mysteries with workarounds in place** `[X]`: why XY focus drops a candidate once focus has
      come from the title bar (`FocusPilot`'s straight-line fallback), and why full screen leaves the content
      host a pixel down (`ContentBridge`).
- [ ] **Why a discovery family went quiet** on 2026-08-05 is still unexplained. The spinner fix stays.
- [ ] **`MFStartup` from an STA** is the suspected exact cause of the 2026-08-06 Settings crash `[X]`. The
      native-class guard holds either way.
- [ ] **Smaller hardening from the reviews:** an audio device change keeping the old format, pointer-only
      on-screen buttons, and GameInput's microsecond timestamps where the input writer expects `DateTime`
      ticks (now mixed, since its neutral frame uses `DateTime` ticks). Details in the captures-folder reviews.
- [ ] **Threading, from the second review:** `InputRouter`'s lock and `SessionController`'s gate are both
      taken on the UI thread, and the decode pipeline's lock is held across decode bursts. The rule that held
      for the observables ("no lock the UI thread can contend") needs applying, not `SpinGate` everywhere.
      Also: only `MainWindow` guards work queued after close (the dispatcher itself should), the composite
      can publish merged frames out of order, GameInput replays one connection event where it now has several
      pads, and its poll timer isn't waited for on dispose.
- [ ] **A race in adding a console:** `AddConsoleFlow`'s scan cancellation (`_scanCts`) is read and replaced
      across threads.
- [ ] **A test for the session page's input wiring,** or move it into Presentation. The pads went unwired
      for two months with nothing noticing.
- [ ] **Trimming.** The app code trims clean; CsWinRT's ABI layer still produces 37 warnings that need
      understanding first. Buys download size only.
- [ ] **The Windows App SDK metapackage brings unused AI, ML and Search components** into the publish (~45 MB
      of the 270 MB on 2.2; 2.5 added Search). Reference the component packages instead.
- [ ] **Follow a console paired by typed address.** `UseTypedAddress` records no `HostId` and no reported
      name, so that pairing can't be relocated after a DHCP change.

### Sign-in and the cloud tier

- [ ] **One console, wherever it is** ([`docs/console-flow.md`](docs/console-flow.md), agreed 2026-12-16). Steps
      1 to 3 are built (2026-12-16). Next:
      - [ ] **Step 4:** built (changes 1–5) and run on hardware (2026-12-17): H1, H2 and H4 passed, so
            change 6 isn't needed. The fixes from that run (fail fast when the console never joins, plain progress
            on an account connect, one try at a last address, learning and saving a host id) are rechecked on
            hardware. The Link dialog has never been opened.
      - [ ] **A first Play that never got a passcode verdict** (2026-12-17): once in four Add-then-Play
            runs, not repeated. Watch for it.
      - [ ] **The console sometimes ignores a connect shortly after a session** `[X]`: four times 2–24 s after,
            yet once joined 15 s after a stream ended. Find what separates them before building a wait for it.
      - [ ] **Hardware:** pairing through the account from a network that maps per destination; an "Added" row on
            the add page landing on its card; the Link dialog, which only a console renamed since pairing offers.
      - [ ] **Open in the design, each `[X]`** (`docs/console-flow.md`): whether a console always offers a
            LOCAL candidate; whether it refuses a second registration from the same PC or retires the old
            credential, and whether re-pairing repairs `80108b26`; whether a code-paired PS4's account route
            holds across runs; whether to shorten the 30 s join wait or re-send the command.
      - [ ] **A console at its sign-in screen** says so in seconds, from a capture of the vendor client against one.
      - [x] **A PS4 pairs through the account, without a code: the key.** Done 2026-12-21, confirmed on hardware
            (paired and streamed). The 403 `80108b09` was the PS4 account material wrap: the engine applied the
            console's unwrap as the client's wrap (non-involutive), corrupting the field IV and so the first
            block, the `Client-Type:` header. Fixed to `((material - i) - 0x29) ^ table`; the seed context key
            and transport key were right.
      - [ ] **Does a PS4 go to rest when the session ends?** After streaming, "put to rest" left the PS4 awake
            (observed 2026-12-21). It is not a cloud call (the session DELETE is a bare teardown); the standby
            signal rides the encrypted stream (9295–9297), which our own capture didn't record. Capture a
            full-stream PS4 session to see whether we send a standby the PS4 refuses, or never send one. Then
            wire it on the PS4 teardown path if it's missing. `[X]`.

- [ ] **`PersistRefreshed` does DPAPI and disk I/O under the token provider's lock,** and `_account` is read
      from other threads without a fence. Neither has bitten; both are worth tidying.

- [ ] **Sign in without the telemetry permission.** The sign-in asks for `sbahn:pc.telemetry.publish`, copied
      with the official client's other scopes, though Ripcord never publishes anything. Drop it and check that
      sign-in, the console list, wake and the internet route still work. `PRIVACY.md` says this meanwhile.
- [ ] **An honest User-Agent.** Cloud calls send the vendor client's own, and whether PSN requires it is `[X]`.
- [ ] **A build where you supply the OAuth credential.** The `client.json` override exists; should a published
      build ship without the bundled one?
- [ ] **The account-pairing flag check,** which needs a console with remote play or rest-mode wake switched
      off, then switched back.

### Streaming quality and the protocol

- [ ] **v2 (the PS5 GCM control plane): get the stream up.** It is in the engine and opt-in
      (`Config::control_v2`, the ABI's `control_v2`; `RIPCORD_V2_HANDSHAKE` in the dotnet client, LAN, PS5).
      On hardware it stops after `/sess/ctrl`: no RPCS session id came in 5 s, and the console's
      `SESSION_REPLY` failed its signature check
      ([`docs/protocol/ps5-v2-control-plane.md`](docs/protocol/ps5-v2-control-plane.md)). Next: pair by PIN,
      connect with `RIPCORD_V2_HANDSHAKE=1` as the pairing's first session, capture it, and see what the
      console acks for the version offer and why the signature fails; then connect again on the kept token.
- [ ] **Do the senkusha probes succeed, or fall back silently?** `MtuConfirmed` answers the MTU half in two
      minutes; the echo half needs a new signal, since the RTT always has a fallback behind it.
- [ ] **Capture `BANDWIDTH_COMMAND`**, the one senkusha piece never seen (absent from two LAN captures). Try
      automatic quality, a bad Wi‑Fi link, or an internet session.
- [ ] **Is there any way to steer the console's bitrate mid-session?** Not `CONNECTION_QUALITY`: it runs
      console to client, and the vendor client never sends one (2026-10-02, `stream_control.proto`). What the
      vendor client does send is `CORRUPT_FRAME` about once a second. A capture of it on real hardware (not a
      VM, which corrupted frames on its own) under added loss would show whether that, or anything else, moves
      the console's rate.
      Then remove Ripcord's unused send path (`ConnectionQualityReporter` and the stream's send).
- [ ] **Make a reconnect start from the recommendation.** The adaptive controller works out a lower quality
      under loss, and nothing acts on it: a reconnect starts at the configured settings. Start the next session's
      launchSpec from the recommendation, and bring back the setting ("Adapt quality automatically") and the
      diagnostics panel's adaptive line with it. Both were hidden for 1.0 on 2026-10-02; the stored setting is
      kept for this.
- [ ] **The PS4's 16-byte MTU frame after the passcode.** We never send it and both families stream anyway.
      Drive a locked PS4 to a stream to be sure.
- [ ] **The presented/decoded ratio under pure network loss**, from any lossy session's trace.
- [ ] **What a PS4 needs beyond the single resolution `[X]`.** The one that refused the ladder was never sent
      the single entry without its own session id, the empty `encryptedKey` and the LAN probe report. One run
      with each off would say. `ps5-remoteplay-v1-spec.md` §4.3.
- [ ] **The MTU the launch spec declares.** The vendor declared 1454 on a network where our probe confirmed
      1382 and we declared that. Whether the vendor's is a measurement or a ceiling is `[X]`.
- [ ] **Check resolution against bitrate.** The console grants resolution by bitrate `[X]` (two runs,
      `ps5-remoteplay-v1-spec.md` §4.3), and the default is 20,000 kb/s. Measure what a default session
      actually gets.
- [ ] **Latency polish, only if measurement says so:** D3D12-native decode, PTS-based A/V sync, an early demuxer
      flush, `CODECAPI_AVLowLatencyMode`, the unused `LatencyMode`, GHASH aggregation, caching the GMAC key per
      rotation window, and the A/V loop's allocation churn.
- [ ] **`AdaptiveBandwidthController` blames the network for loss we caused ourselves** (a full A/V queue).
- [ ] **WAN relay.** Rendezvous, push, STUN and cloud wake are done. A relayed session is unseen `[X]`: whether
      one exists, and how its address would be delivered; and what the vendor client's ICE/DTLS flow carries
      (`ps5-network-architecture.md`).

### Controllers

- [ ] **DualSense over Bluetooth, full report `0x31`.** The layout, its CRC and the activation by feature report
      `0x05` come from the public layout, not our capture `[X]`. Capture one. Same for the DualSense Edge id.
- [ ] **A pad and the keyboard together**, which the merge handles in tests but no two real devices have tried,
      and keyboard play on the Ally.
- [ ] **Unconfirmed input values:** motion full scale, orientation packing, and the history parser's last 35%.
      None affect streaming today.
- [ ] **DualSense output:** haptics, adaptive triggers, lightbar, gyro calibration, touchpad drag.
- [ ] **Read a DualSense through GameInput 4, beside our own reader.** The interop still uses the v3 API. v4
      adds touch surfaces and system buttons as readings, and the 4.1 notes name the DualSense's touchpad
      button. Log what a DualSense over USB, one over Bluetooth and a DualShock 4 report through it. If it
      matches our reader for input, retire the reader and keep `dualsense-hid-report.md` for output.

### The Rust engine

- [ ] **Write `docs/session-contract.md`,** the table from the engine's stages, end reasons and stats clocks to
      what a person must be told (`docs/engine-plan.md`, "What each client must agree on").
- [ ] **Windows ARM64 per-packet figure** (x64 is done). `engine/README.md` has the three commands.
- [ ] **The probes and rate control against a console,** and the rendezvous route on the engine.
- [ ] **Every LAN connect waits ~2.2 s for an arm-probe reply that doesn't come.** Sending from 9295 (since
      2026-12-16) did not change that on hardware: neither console answered a probe from any port, and both
      accepted TCP 9295 in <25 ms without one (`ps5-local-discovery.md`, "The arm probe's source port and
      timing"). Next: connect after the 200 ms settle without waiting for the reply, keeping the full wait only
      as a retry after a refused connect, in the engine and the C core. And find what earns the vendor its
      reply `[X]`, and whether a resting console needs the probe.
- [ ] **Protocol questions carried from the C core,** each `[X]`: the opener's request word (0x40), a login prompt
      after the 1 s window, the console refusing TCP 9295 for a few seconds after a rendezvous session (once),
      servicing the 9303 association, registering on every connect, and PS4's account route.
- [ ] **Which capture shows the client's signaling `ACCEPT`?** The 2026-08-07 re-read found the client sending
      `OFFER` and `RESULT` only, yet it does answer the console's `OFFER` with an `ACCEPT` `[X]`
      (`ps5-cloud-session-api.md`, "Candidate exchange / signaling"). Check it against a capture.
- [ ] **Does a client OFFER posted before the console's always draw TERMINATE,** and does a session created
      before the push channel connects always answer `404`? Both `[X]`: no recorded run backs either
      (`ps5-cloud-session-api.md`, "Candidate exchange" and "Create / join").
- [ ] **RPCS `0x00fe`: teardown or heartbeat?** The engine ends a v2 session on it; v1's `0x00fe` and the
      vendor's `0x01fe` reply say heartbeat (`ps5-v2-control-plane.md` §9).
- [ ] **Is `data3` the control companion?** `ps5-cloud-session-api.md` reads the v2 `remotePlay` command's
      `data3` that way; no capture has confirmed it.
- [ ] **27 or 26 control-frame senders?** `ps5-session-transport.md` ("The client's frame senders") counts 27
      wrappers of `FUN_1020a0a0`; our own readings disagree by one. Settle it against a capture.
- [ ] **The vendor's version offer omits 7, 8 and 12,** which its static table holds (v1 spec §8). Why is `[X]`.
- [ ] **Does a console refuse an account-route `/sess/rgst` without `RP-SupportCmd` and `RP-Hmac`,** and does a
      PS5 accept the all-zero `RP-Hmac`? Both `[X]` (v1 spec §2.0.1).
- [ ] **The engine drops a 9303 chunk of type `0x26`** as unknown, neither delivering nor acking it. One
      capture has a console sending one as data (`ps5-session-transport.md`, chunk types); its two extra header
      bytes are `[X]`.
- [ ] **What accelerometer value should a pad with no motion sensor send?** The engine sends `0x7fff` in all
      six fields; our capture supports that for the gyro only (v1 spec §6.3).
- [ ] **Windows onto the engine: what is left.** All four seams passed on x64
      hardware; pairing and streaming passed on ARM64 for both families. Left on ARM64: the LAN wake, the
      account route, and seam 1's address-change step, none run there by name. Left out of seam 3: v2
      sessions.
- [ ] **A console going into rest mode still answers discovery as awake,** so a connect in that window skips
      the wake, times out once (17-20 s) and only then wakes it. Seen on both families and both engines.
- [ ] **The Apple clients send SRCH once per window** (`LANDiscovery.swift`), so one lost datagram reads as a
      console that isn't there. The dotnet client repeats it three times per window since 2026-12-16
      (`HalyardSearchClient.SendsPerWindow`); do the same there.
- [ ] **A powered-off console's failure misleads.** It says "This console is on your network", retries for about
      a minute, and ends by pointing at the firewall or another device streaming. When the console never
      answered discovery, say it looks off or unreachable, and fail sooner.
- [ ] **The pairing trace doesn't record PIN pairing;** it covers connects, the account route
      and the passcode prompt.
- [ ] **The v2 control plane in the engine: what is left.** The derivations, `v2-control.kat`, the LAN sequence, the v2 packet layout and the v2 PIN registration (`PinParams::v2`, off by
      default; `protocol-lab pair --v2`) are in, and `protocol-lab connect --v2` keeps the rolled token with the
      pairing. A PS5 answers the engine's PIN `RP-Hmac` with `RP-SupportGcm` (2026-12-16), so the dotnet client
      and the Mac now ask for v2 when pairing a PS5. None of it has streamed. Still to do: v2 on the rendezvous
      route, and every `[X]` the hardware run settles:
      RPCS's send schedule, whether 0x0033 gates the stream, the v2 input header's bytes 1 to 11 and the loss
      report's counters, a locked console on v2, and whether v2's console-to-client control packets verify at
      v1's offsets (a v2 session counts failures instead of dropping; enforce the check once that is
      settled), and whether the bandwidth probe keeps v1's shape (§10).
- [ ] **v2 questions no run has asked,** each `[X]` (`ps5-v2-control-plane.md`): how the console learns
      `handshakeKey` when the launch spec carries none (§5); what it does when the rolled key disagrees, and
      where the vendor commits it (§2); the bit meanings of `RP-SupportCmd`, `RP-Feature` and the other
      enumerated values (§4).
- [ ] **Slices per picture at 720p.** The 640x368 dumps give a mean of 2.0 to 2.3; whether that scales with
      macroblock count is `[X]` (`ps5-av-stream.md`).
- [ ] **Show the engine's `verify_dropped` count** in the diagnostics overlay, so a burst of rejected control
      packets is visible. The stats carry it; no client reads it.
- [ ] **`protocol-lab`'s LAN commands on hardware.** `discover`, `pair`, `wake` and `connect` are in, on
      Windows, macOS and Linux, tested on loopback only; run them against a console and compare with the
      dotnet lab.

### The Mac, iPhone, iPad and Apple TV

- [ ] **The Apple clients cannot reach a PS4 through the account.** They have no PS4 wake call and address
      every signaling message and command to `PS5` (`CloudClient.swift`); the dotnet client does both
      (`ps5-cloud-session-api.md`).
- [ ] **The Mac's sign-in has the dotnet client's token bugs** (fixed there on 2026-10-01): `restore()`
      clears the store on any service error, a 503 included; a background refresh is never stored; a restore
      whose account lookup fails, the network included, keeps the spent token; and nothing stops two restores
      at once spending one token. Port the fix and `HalyardAccountGatewayTests` to `AccountGateway.swift` and
      its `TokenProvider`, and clear only on 400 `invalid_grant`.

- [ ] **The Mac app's first hardware session:** the library's states, pairing both routes, launch timing,
      capture, the inspector, latency beside the dotnet client's. Then recording, PiP, HDR end to end, and
      widgets and intents under a signed build `[X]`.
- [ ] **The Mac on the engine, on hardware:** the account route, `pair` and `account-pair`.
- [ ] **Internet play in the Mac app,** a pad attached, passkey sign-in, and the Keychain under the app's own
      signature.
- [ ] **The first `macos-v*` release.** Six secrets and a Developer ID; the signing steps have never run.
- [ ] **iPhone, iPad and Apple TV on real devices**, signing, and the rest of
      [`docs/ios-plan.md`](docs/ios-plan.md).

### Console ports and libripcord

- [ ] **Run the `ps3-v1.1` package on a PS3, then publish it.** The tag built a draft release. The shared
      core's frame layout and recovery and its input cadence changed after `ps3-v1.0` and haven't run on the
      console.
- [ ] **The PS3 port reconnects on its own** after a stall, with bounded attempts and backoff, like
      `SessionController`'s watchdog.
- [ ] **Pair a port from the desktop app.** Design note for review: [`docs/port-pairing.md`](docs/port-pairing.md).
- [ ] **Build the new socket code for the console SDKs** `[X]`: `select()`, `suseconds_t`, `rc_udp_open_bound`.
- [ ] **An inert build for the C ports**, without the interop constants, if a port ever needs one.
- [ ] **Split the portable orchestration out of `ports/ripcord-3ds/source/connect/main.c`** into the core.
- [ ] **Nothing in CI builds the 3DS port.**
- [ ] **The C core sends the literal session key to every console.** The engine sends the id the console issued,
      in `sessionKey` and field 7 (`ps5-remoteplay-v1-spec.md` §4.3). Port it once a PS4 is known to need it.

### Decisions and checks

- [ ] **Repository security:** branch protection on `main`, secret scanning and push protection, Dependabot,
      and actions pinned by SHA.
- [ ] **The release, beyond the zip.** Sign the exe: Smart App Control, on by default on some new PCs and
      fresh Windows 11 installs, blocks an unsigned app outright, which makes this the biggest obstacle to a
      stranger downloading and playing. Artifact Signing can sign an exe inside a zip, not only an MSIX. Also
      check in CI that the notices are fresh, not only present. Only `dotnet publish` makes the self-contained
      build (`msbuild -t:Publish` doesn't set `_IsPublishing`).
- [ ] **`halyard_client.c` has no production consumer** (second review). Freeze it or delete it. The rest of
      what that review found untracked (the engine's re-entrancy and its `free` case, the CSPRNG refusal, the
      build script reaching into the C# tree, `overflow-checks` in release) has landed.
- [ ] **The Mac reads the engine's new end reason as `.none`.** `RIPCORD_CLIENT_END_RANDOM_REFUSED` (ABI 6) has
      no `SessionEndReason` case yet, so a refusal by `SecRandomCopyBytes` (not seen in practice) would end a
      session with no reason given.

- [ ] **Verify the review's store and market claims** before acting on any of them.
- [ ] **Signing the MSIX:** try Azure Artifact Signing.
- [ ] **Bring the Vita port onto `main`,** or retire it. It was built against an older core. Hardware checks
      owed:
      - [ ] whether the loader honours `sceUserMainThreadStackSize`;
      - [ ] whether `sceKernelGetRandomNumber` short-fills past 64 bytes (P-521 keys are 66);
      - [ ] whether `bind()` to port 0 is accepted `[X]`.

---

## The Xbox backend (Lanyard)

Research stage. Scope, which sources may and may not be used, the open-question agenda and the derivation plan
are in [`docs/protocol/xbox-remoteplay-landscape.md`](docs/protocol/xbox-remoteplay-landscape.md); the backend
is already reserved as `ConsolePlatform.Lanyard`. The target is consumer Xbox Remote Play (the user's own
console); Xbox Cloud Gaming (xCloud) is out of scope, as PS Plus cloud streaming is.

Captures of our own console, the vendor app and our own client are in hand. Remote Play signaling is read
([`docs/protocol/xbox-remoteplay-transport.md`](docs/protocol/xbox-remoteplay-transport.md)): cloud-brokered
WebRTC. The legacy SmartGlass LAN companion is documented separately
([`xbox-smartglass-lan.md`](docs/protocol/xbox-smartglass-lan.md),
[`-session.md`](docs/protocol/xbox-smartglass-session.md), [`-360.md`](docs/protocol/xbox-smartglass-360.md)),
with a research lab (`engine/ripcord-lanyard`); its discovery is confirmed on our own console `[W]`, the rest
`[C]`/`[X]`.

Microsoft publishes part of the substrate as Open Specifications (`MS-RDPEUDP` and siblings), usable as public
references. Third-party reimplementations (OpenXbox, Greenlight, xbox-xcloud-player) are off-limits, as any
other project's code is, and the laundered-provenance risk is sharper here because that work is in model
training data.

In order:

- [x] **Phase 0:** capture of our own console and the vendor app on our own network, and our own copy of the
      client for analysis. Leak guard and redaction placeholders apply from the first capture.
- [x] **Phase 1:** discovery and wake. Remote Play has no LAN discovery and a cloud-mediated wake; the legacy
      SmartGlass companion's discovery is confirmed `[W]` and its wake derived `[C]` (not honored here).
- [ ] **Phase 2:** pairing and authorization, and the seam for it.
  - There is no client pairing or console-registration handshake `[C]`: authorization is the account sign-in the
    client already holds (MSA sign-in, then a streaming bearer minted at `/v2/login/user`, presented on the
    `sessions/home` session create). Nothing new to build beyond the Xbox Live sign-in; see the transport doc's
    `[W]` authorization. The seam is that sign-in, not a protocol handshake.
- [ ] **Phase 3:** transport and the control channel. Cross-check against a Microsoft Open Specification only
      if a capture shows one applies.
  - The `mid:2` SCTP association carries several labelled data channels `[C]`
    (`docs/protocol/xbox-remoteplay-control.md`): besides the binary input channel, a control channel and a
    message channel, both compact UTF-8 JSON (a `(route, payload)` over a `/streaming/*` route vocabulary on the
    message channel; device-connect events on the control channel), sent as text with a 16 KiB message cap. Still
    `[X]`: the JSON envelope's field layout and the per-route payload shapes.
- [ ] **Phase 4:** crypto, media and input, the stream itself.
  - The input messages on the dedicated binary input channel are derived `[C]`
    (`docs/protocol/xbox-remoteplay-input.md`): the gamepad frame (40 bytes, two button bitmaps, float axes), the
    pointer, keyboard and touch messages, and the inbound rumble report (`0x80`, mapped to the actuators). The
    channel frames messages as `[u16 type][body]` (unreliable-preferred, versioned); the inbound side also decodes
    type `0x10` server metadata. The Xbox/Nexus button has no send path and is never sent as input. Still `[X]`:
    each outbound kind's `[u16 type]` value and the ~60 Hz queued/batch framing, and the `0x10` metadata's meaning.

---

## Never commit

Captures, key material and vendor binaries stay in the gitignored captures folder, `docs/protocol/captures/`.
That includes the live vectors in `registration_crypto_vectors.json` and `control_crypto_vectors.json`, which
carry our own console's registration key, live nonces, the real MachineGuid and an account id. Publishing those
exposes our own console and account for no interop benefit, and it can't be taken back.
