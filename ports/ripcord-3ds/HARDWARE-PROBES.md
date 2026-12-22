# Hardware probe run sheet

Everything from Phase 3 onward (discovery, the `/sess/init` → `/sess/ctrl` exchange, the Takion transport) was
verified, before these probes, only against transcribed spec examples, captured vectors and agreement with
Ripcord's own reference implementation. That checks internal consistency, not that a real PS5 accepts any of
it. This sheet closes that gap, and its tables record what has since met hardware.

The probes are ordered by dependency. Probe 2 is worthless if probe 1 fails, and probe 4 (section 3b)
supersedes probe 3.

---

## 0. Before you leave the desk

### 0.1 Build

```sh
cd ports/ripcord-3ds
make                 # expect: ripcord-3ds{,-linktest,-discovery,-session,-takion}.3dsx
```

If `make` errors about `DEVKITPRO`, you missed `source /etc/profile.d/devkit-env.sh`.

### 0.2 SD card layout

Copy these onto the 3DS SD card. Keep each `.3dsx` and its config file in the same directory: every program
resolves its config and its log relative to its own path (`rc_program_dir`), and a split layout fails with
"could not open pairing.txt".

```
sdmc:/3ds/ripcord/
    ripcord-3ds-discovery.3dsx
    ripcord-3ds-session.3dsx      + pairing.txt
    ripcord-3ds-takion.3dsx       + takion.txt
```

Launch from the Homebrew Launcher, not from a forwarder or a CIA install. The log files depend on `argv[0]`
being the `.3dsx` path. Without it they fall back to the root of `sdmc:/`.

### 0.3 `pairing.txt` — and where its values come from

The session probe needs a real pairing record. This port cannot pair, and it cannot read the desktop client's
`consoles.json`, which is encrypted at rest. Pair from the lab tool, which prints the two values you need:

```sh
dotnet run --project clients/windows/tools/Ripcord.ProtocolLab -- register <consoleIp> <passcode> <accountId> [clientIdHex] [ps4|ps5]
```

On success it prints `registkey (hex)` and `companion (RP-Key)`. Transcribe both:

```
host=192.168.1.42
platform=ps5
registkey=1a2b3c4d5e6f0011
companion=00112233445566778899aabbccddeeff
```

| Field | Required | Notes |
|---|---|---|
| `host` | yes | The console's LAN address |
| `registkey` | yes | Hex. **Max 8 bytes / 16 hex characters** |
| `companion` | yes | Hex, **exactly 16 bytes / 32 hex characters** |
| `platform` | no | `ps5` (default) or `ps4` |
| `deviceid` | no | Hex, up to 16 bytes; defaults to all-zero |
| `osmajor` / `osminor` | no | Default 10 / 0 |
| `bitrate` | no | Default 10000 |
| `streamingtype` | no | Default 0 |

> An over-long `registkey` or `companion` is reported as `pairing.txt is missing host, registkey and/or a
> 16-byte companion`, which reads like a missing field. If the fields are visibly present, count hex
> characters first.

### 0.4 `takion.txt`

```
host=192.168.1.42
port=9297
```

Read section 3 before filling this in: that probe cannot succeed against a console, and 9297 is the senkusha
port, not the stream port.

### 0.5 Network

- 3DS and console on the same LAN segment. Discovery uses the limited broadcast address (`255.255.255.255`),
  which does not cross subnets.
- Disable AP/client isolation on the router. It blocks broadcast between wireless clients and produces a
  clean, misleading "no consoles responded".
- Don't run the desktop Ripcord client, the vendor client or a PS Remote Play app against the same console
  during a probe.

---

## 1. Probe 1 — discovery (`ripcord-3ds-discovery.3dsx`)

Everything downstream depends on the console answering here. Run it twice, once with the console awake and
once with it resting: the console answers differently (`200 Ok` or `620 Server Standby`) and this port parses
both.

No config file. It broadcasts SRCH for both families, PS5 on UDP 9302 and PS4 on UDP 987, and lists what
answers within a 4-second window, deduplicated by host-id. START exits.

**Expected on success:**

```
broadcasting SRCH (PS5 9302 + PS4 987)

  [PS5] MyConsoleName        192.168.1.42   id=... sw=... awake=yes

1 console(s) found.
```

For each of the two runs, record the whole line: `host-type`, `host-name`, `address`, `host-id`,
`system-version` and `awake`.

**What each outcome means:**

| Result | Reading |
|---|---|
| Both runs list the console, `awake` differs correctly | Phase 3 is confirmed on real hardware. Proceed. |
| Awake works, resting shows nothing | Either the console doesn't answer at rest (check its power setting for "stay connected to the internet"), or the standby response parse is wrong. Grab the raw bytes before concluding. |
| `no consoles responded` on both | Almost certainly network, not protocol — recheck §0.5 before suspecting the parser. |
| `bind() failed: 22` | **Fixed 2026-08-12** — the socket bound port 0, which SOC rejects with `EINVAL`. Rebuild and recopy `ripcord-3ds-discovery.3dsx`; it now binds a fixed port and logs `bound local port 9310`. |
| Something answers but a field is blank or garbled | **This is the interesting failure.** It means the wire format differs from `docs/protocol/ps5-local-discovery.md`. Note exactly which field. |

Do not continue to probe 2 until an awake console shows up here with the address matching your `pairing.txt`
`host`.

---

## 2. Probe 2 — the control plane (`ripcord-3ds-session.3dsx`)

The first end-to-end use of the Phase 0 crypto against real console output.

The console must already be awake. This port does not implement the LAN wake exchange, so the probe fails to
connect to a resting console. Wake it from a controller or the desktop client first.

The program arms the control listener (UDP `SRC3`/`SRC2` to port 9295, since the console does not hold TCP
9295 open continuously), connects, sends `GET /sess/init`, derives the control key from the returned
`RP-Nonce` plus your companion, reconnects, sends `GET /sess/ctrl` with five encrypted `RP-*` headers, then
enters the persistent binary control channel.

Stay in the binary channel for at least 60 seconds. Missing or malformed heartbeat replies make a real console
reset the session roughly 15–30 seconds in, so a shorter run has not tested them.

Controls: Y requests rest mode, START exits.

The four checkpoints, in order. Record which one you reach:

1. `control listener armed (got RES3)`: the arm probe works. Non-fatal if absent: the probe arms the console
   whether or not the reply reaches you, so the run continues either way.
2. `/sess/init -> 200`: the console accepted a plaintext `RP-Registkey` and returned an `RP-Nonce`.
3. `/sess/ctrl -> 200`: all five encrypted fields decrypted correctly on the console, so the control-plane
   crypto is confirmed against real hardware.
4. `session ready (N-byte session id)`: the binary channel is live and framing is correct.

**Triage:**

| Where it stops | Most likely cause |
|---|---|
| `could not open .../pairing.txt` | §0.2 layout, or launched outside HBL |
| `pairing.txt is missing host, registkey and/or a 16-byte companion` | Check hex lengths first — see the callout in §0.3 |
| `TCP connect for /sess/init failed` | Console asleep, wrong `host`, or the arm probe never landed |
| `/sess/init -> 4xx` | The registration key is rejected — stale or wrong pairing record. Re-pair. |
| `/sess/init` OK but no usable `RP-Nonce` | Header present but not 16 bytes after base64 — a real spec finding, capture it |
| `/sess/ctrl -> 4xx` after `/sess/init -> 200` | **The most valuable failure on this sheet.** The nonce and companion produced a key the console disagrees with — i.e. the codec-selector assumption (hardcoded 2), the KDF, or the field cipher is wrong. Record the exact status code. |
| Reaches the channel, then `ctrl connection closed by console` after ~15–30 s | Heartbeat handling. Note the elapsed time and any `ctrl message type 0x....` lines just before. |
| `console requests sign-in` | Expected and not a bug — this build does not implement the login submission. |

Any `ctrl message type 0x....` line is a message type this port does not model. Write down every one, with its
byte count.

---

## 3. Probe 3 — Takion (`ripcord-3ds-takion.3dsx`)

This probe cannot succeed against a console, and a failure here says nothing about `takion_handshake.c`. Probe
4 (section 3b) is the hardware test of Takion. Three reasons:

1. Nothing is listening. The console opens its stream UDP listeners only between `/sess/ctrl` and the stream,
   so a standalone INIT has no recipient, whatever the port.
2. The default port is the wrong one. 9297 is the senkusha port. The A/V stream port is 9296, one below it.
3. A real console gates the INIT. It expects the binary control channel's session-ready frame and a keyless
   senkusha probe first, and this program does neither.

The expected outcome is `handshake did not complete (5 attempts x 1000 ms)`. If the handshake does complete,
record the local and peer verification tags and whether anything arrives in the 10-second poll window. If it
fails, record only that it failed, and do not open a bug against the handshake codec on that basis.

> First run (2026-08-12): an ARM11 data abort with nothing logged past the banner. `takion_reliable_channel`
> is 49.6 KB and was a stack local, against libctru's 32 KB main-thread stack, so the frame overflowed in the
> function prologue. It is now `static`, and the build enforces `-Wframe-larger-than=8192`. Rebuild and recopy
> `ripcord-3ds-takion.3dsx` before re-running.

---

## 3b. Probe 4 — the connect flow (`ripcord-3ds-connect.3dsx`)

Run this one. It supersedes probe 3 for anything below the control plane, because it is the only program that
carries a live session to the stream ports. It reads the same `pairing.txt` and writes `connect.log`.

The sequence, and what each line means:

| Log line | Meaning |
|---|---|
| `/sess/init -> 200`, `/sess/ctrl -> 200` | Control plane, already confirmed on 2026-08-12 |
| `control plane up; checking the sign-in gate` | Waiting 1 s for a PIN prompt |
| `console requires a sign-in PIN` | **Stop.** A locked console silently drops every Takion INIT, so nothing past here can work. Sign in on the console itself and re-run. This build cannot enter a PIN. |
| `session ready` | `SESSION_ID` seen — the console is willing to stream |
| `senkusha: established` | The 9297 bring-up handshake completed |
| `senkusha: SESSION_REPLY - bring-up complete` | The console answered the keyless exchange |
| `stream: Takion ESTABLISHED` | **New ground.** The 9296 handshake worked — this is the first hardware evidence Takion is correct |
| `stream: SESSION_REQUEST N bytes (curve P-521), fragmenting` | Our request, >1000 bytes so it fragments |
| `stream: SESSION_REPLY` | The console accepted the launch spec and our ECDH key |
| `STREAM KEYS DERIVED` | **Reached 2026-08-12.** Takion, the protobuf, the launch spec and the ECDH agreement all accepted by a real PS5. A 203-byte SESSION_REPLY whose signature verified. |
| `stream: GMAC sealing enabled` | Everything sent from here carries a tag — including SACKs |
| `stream: STREAM_INFO` | The console sent the SPS/PPS parameter sets. **Proves our sealing is correct**, since it would not have got this far otherwise |
| `stream: STREAM_INFO_ACK sent` | A/V should start within a second or two |
| `FIRST A/V PACKET ... GMAC VERIFIED` | **The next milestone.** Real media, authenticating with the derived receive key |
| `media window: N video, M audio, 0 GMAC verify failure(s)` | The stream-plane crypto is correct against real traffic — 2,808 host cases' worth of layer finally seeing a real packet |

> Log output is on the bottom screen. The top screen is the video output and belongs to MVD.

The decoder is off until you press X. MVD decode runs on the same thread as the receive loop, so if it costs
more than the inter-packet gap it starves the socket, and the resulting packet loss looks like a network
problem. Run the window with decode off, toggle it on and compare the packet counts.

| Log line | Meaning |
|---|---|
| `MVD ready: 640x360 H.264 -> BGR565 240x400` | The decoder initialised at the resolution the **console** chose |
| `MVD needs a New 3DS` | Expected on an original 3DS — there is no video decode block at all |
| `FIRST DECODED PICTURE` | MVD rendered into the framebuffer. **Not yet seen** — the first hardware attempt failed with an unaligned input buffer (see below) |
| `MVD: N picture(s), M NAL unit(s) fed, P parameter set(s)` | `P` should be small and non-zero: SPS/PPS arrive before every IDR and MVD answers `MVD_STATUS_PARAMSET`, which is success, not failure |

**Where it stops in the media phase:**

| Symptom | What is implicated |
|---|---|
| No `STREAM_INFO` within 15 s | **Sealing.** The keys are agreed by definition at that point, so suspect tag offset 5, keystream offset 9, the tag+keystream_offset-zeroed AAD, or the position advancing by 16-byte-aligned length rather than by 1. |
| `STREAM_INFO_ACK sent` then no media | The Takion heartbeat replies, the 200 ms loss report, or their sealing. The console stops sending if they lapse. |
| A/V arrives but `GMAC verify failure(s)` non-zero | The receive-direction key (direction 3), the per-packet nonce derivation, or the A/V AAD rule — which differs from control's: A/V zeroes **only** the tag, not the keystream offset, and takes the keystream offset **from the packet** rather than choosing it. **One isolated failure is not this** — 1 in 3,879 was seen once on 2026-08-12 and never again in 11,448 packets, which is a corrupted datagram, not a crypto fault. The first four failures now log their rotation window; clustering at a boundary would be the shape that *is* a bug. |
| Frames assemble but **every** NAL unit errors | Seen 2026-08-12: 1105 fed, 1105 errors, result `0xd96170ca`. The input buffer was `linearAlloc`'d rather than `linearMemAlign(size, 0x40)` — MVD reads through physical addresses and refuses an unaligned one. *All* units failing is the signature of a rejected buffer; a bad bitstream fails *some*. Fixed. |
| `0 picture(s)` with **0 process errors** and N render errors | Seen 2026-08-12, result `0xd961710d`. The bitstream decoded perfectly and had nowhere to go: the top screen was 24-bit BGR8 (`gfxInitDefault`) while MVD emits 16-bit BGR565, *and* `consoleInit(GFX_TOP)` had given that framebuffer to the text console. Fixed by `gfxInit(GSP_RGB565_OES, GSP_BGR8_OES, false)` with the console on the bottom screen, as the devkitPro example does. **Zero process errors with non-zero render errors is the signature** — it means the decode path is right and the output path is wrong. |
| Frames assemble but **some** MVD units error | A raw result code with a non-zero `parameter set(s)` count means the SPS/PPS path works and the bitstream is the problem. Zero parameter sets means the units never reached the decoder at all. |
| `MVD wants a 400x240 stream; console gave 640x360` | Expected. This is currently where the video path stops — see below. |
| `DISCONNECT from console: <reason>` | The console hung up and said why. Asking for a non-standard 400x240 resolution reproducibly triggers this within a second of sealing. |
| Picture decodes but looks wrong | The output geometry, which is the least-certain part of `rc_mvd.c`. The framebuffer is transposed (240x400 in memory for a 400x240 screen) and the official example's source is already screen-sized, so it never answers what MVD does with a 640x360 input. Vary `MVD_OUTPUT_WIDTH`/`HEIGHT` and the input dimensions before suspecting the decode path. |

(Superseded: the rows above that say no picture has been seen, and that the video path stops at the 400x240
mismatch, predate 2026-08-13. A picture was reached then. See [`SETUP.md`](SETUP.md), "Phase 6e".)

### Where the video path stands (2026-08-12)

(Superseded as a status: a picture was reached on 2026-08-13 with 0 process errors and 0 render errors. See
[`SETUP.md`](SETUP.md), "Phase 6e". What follows is the state on 2026-08-12 and the constraints found on the
way.)

On 2026-08-12 frames assembled, MVD accepted every NAL unit and `mvdstdRenderVideoFrame` returned
`MVD_STATUS_OK`, but no pixels were visible. Established over those runs:

- **MVD does not scale.** Input 640x360 with output 240x400 gave one render error per keyframe.
- **A render can report success and write nothing.** Input == output == 640x360 into a page-aligned linear
  buffer of our own left all 524,288 pixels zero, with the configured output address verified equal to the
  buffer's physical address on hardware. A CPU-drawn test square in the same frame did appear, so the
  framebuffer, cache-flush and swap paths were fine.
- **The console will not send a screen-sized stream.** Asking for 400x240 produced two `DISCONNECT` messages
  within a second of sealing, twice.

**Resolution negotiation.** A six-candidate probe (`proberesolutions=1`) found that the console encodes only
its standard ladder: 640x360 accepted, 960x540 clamped down to 640x360, and 320x180 / 480x270 / 512x288 /
400x240 all refused. The console's `DISCONNECT` reason says its video capture failed to initialise, with
result code `-5`: a capability limit and not a policy, so no launch spec changes it. Alignment is not the
criterion: 400x240 and 512x288 are both macroblock-aligned and still refused. Resampling on this side is
therefore mandatory, and the per-frame scale is a fixed cost in the CPU budget.

(Unresolved: this probe saw 960x540 clamped to 640x360, while failure-signature rows below record 960x540 on
the wire ("Loss appears at 960x540", and the `0xD86170CC` row). This file does not record what changed between
them. The bitrate observations in [`SETUP.md`](SETUP.md), "Phase 6f" and item 4 of "Architectural research
still owed", disagree with each other as well. Both sides are kept.)

**Reading a working player settled the call sequence.** `Core-2-Extreme/Video_player_for_3DS` is GPL-3.0 and
this tree is Apache-2.0, so it was read for facts and nothing was copied. (The independence rule covers other
implementations of the PS5 protocol, not Nintendo hardware or its documentation, 3dbrew included.) It does
four things this port did not:

1. **`MVDSTD_SetConfig` before every `ProcessVideoFrame`**, not only at render time. An output address applied
   only at render is applied after MVD has written the picture.
2. **The NAL unit keeps its 3-byte start-code prefix.** This port was stripping it.
3. **Frame completion is detected by sentinel pixels in the output buffer**, not by the status code.
4. **The first unit after init is fed twice.**

Two of the four did not survive hardware ([`SETUP.md`](SETUP.md), "Phase 6e"). Point 1 became once per access
unit, after the parameter sets and before the first slice: re-applying the config between the slices of one
picture keeps a keyframe from completing. Point 3 was retired: the sentinel pixels were written into the
picture the next frame predicts from and corrupted it, and MVD's result codes proved reliable, so the render
result is the signal. Points 2 and 4 stand.

What else those runs established:

- **Pass the config pointer to `mvdstdRenderVideoFrame`.** The reference player passes NULL and relies on the
  previously-set config. libctru's header documents that as supported, but its compiled code (`cmp r0, #0`
  branching to `mvn r0, #0`) returns `0xFFFFFFFF` for a NULL config before touching the hardware. That call
  shape produced 1,753 instant render errors in one run.
- **Do not call `mvdstdSetupOutputBuffers`.** 3dbrew: "once this command is used, each rendered frame will be
  written into the output buffers specified by the entry-list **instead of** the output buffers from
  configuration". It diverts output away from the config path, which is the path the working player uses. On
  hardware it returned `MVD_STATUS_OK`, renders succeeded and the registered buffer stayed entirely zero, with
  the buffer sized to a macroblock-aligned height (368 rows for a 360-row frame) and with transposed
  dimensions alike.
- **MVD reports success as `0x17000`, not 0.** Testing `!= 0` wasted a run.
- **Linear buffers must be in the 0x30\* region.** 3dbrew, `MVD_Services`: *"Linear memory virtual addresses
  must be in the 0x30\* region; the system doesn't support the 0x14\* region."* Which mapping `linearAlloc`
  returns depends on the kernel and how the process was launched, and a buffer in the unsupported mapping is
  refused silently while the render still reports success. The build logs the buffer's virtual address and its
  region. The buffer in these runs was at `0x3016c000`, the supported mapping, so this was not the fault here.
- **`FRAMEREADY` does not mean pixels exist.** Every unit returned it, render reported success, and the pixels
  were in neither the entry-list buffer, the config-addressed buffer nor the screen. The instrumented return
  values of `ProcessNALUnit`:

```
ProcessNALUnit said: OK 0, FRAMEREADY 1237, NALUPROCFLAG 0, other 0
```

Two further routes were listed:

- **MVD input cropping** (`enable_cropping` + `input_crop_*`): render a 400x240 window of the 640x360 frame
  straight to the framebuffer, the one output target MVD was proven to write. Documented fields. It would show
  the middle of the picture, not the whole of it.
- **A PICA200 scaling pass**, which needs the decoded frame to land in a buffer first.

**Where it stops, and what that implicates.** Each step narrows the suspect list:

| Last line reached | What is implicated |
|---|---|
| `senkusha: handshake did not complete` | Takion handshake, or the session isn't as ready as `SESSION_ID` suggested |
| senkusha OK, `stream: Takion handshake did not complete` | Port 9296 may be wrong for this firmware — the spec says the stream port is in principle negotiable and one capture used 9297. Trying 9297 is the documented alternative. |
| `stream: Takion ESTABLISHED` then nothing | **Seen on 2026-08-12, and it was a fragmentation bug, not the request contents** — continuations went out on channel 0 (fixed; see SETUP.md Phase 6b). The run now always logs a timeout line with a count of reliable messages received. **0 messages** = the console ignored the request: suspect the launch spec's OFB counter (0, unpinned), then the omitted `adaptiveStreamMode:"resize"`, then the protobuf. **Non-zero** = it is talking to us about something else; log the types. |
| `SESSION_REPLY rejected` | We got a reply but its `ecdhSignature` did not verify, or it was on the wrong curve. Do not dismiss this — it is also what a MITM looks like. |

It does not send REST_MODE, so the console is left awake for the next run.

## Failure signatures

What a specific mistake looks like on this console, whichever probe shows it. The tables above are ordered
by where a run stops; these are ordered by what you see or hear, and do not repeat their rows.

### Platform and threads

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| An ARM11 data abort with nothing logged past the banner | A large struct declared as a local against libctru's 32 KB main-thread stack, so the frame overflows in the function prologue before the body runs. `takion_reliable_channel` is about 49.6 KB, `stream_demux` about 2 MB, and a prepared GMAC key is over the 8 KB frame limit | File scope, `static` or the heap. The build passes `-Wframe-larger-than=8192`, which flags all three | Section 3, the first-run callout |
| The console hard-locks with `scalethread=1` | The frame scale was threaded onto core 2, and that hard-locked the console three times. Per 3dbrew, core 2 needs an exheader flag that belongs to the Homebrew Launcher host and not to this program | Leave `scalethread=0`. Audio decodes on the receive thread for the same reason | `ports/libripcord/session/halyard_pairing_file.h` |
| A uniform mid-grey field with real content only in the macroblocks written so far, with `scalethread=1` | The scale thread reads MVD's output buffer while core 0 keeps feeding MVD, which decodes the next picture into that same buffer | Leave `scalethread=0`. The decoder now alternates two output buffers so the worker never reads the one being written (`source/media/rc_mvd.c`); whether `scalethread=1` is safe with that in place is **[X]**. A grey field has other recorded causes as well | [`SETUP.md`](SETUP.md), Phase 6e |
| The profile report adds up to 153% of one core | The demux timer contains the MVD feed and render timers, because the demuxer invokes the video-frame callback synchronously | Close the outer stage with `rc_profile_stop_nested`, so every row is exclusive | `source/util/rc_profile.h` |
| Every profile figure is three times too large | `osSetSpeedupEnable(true)` triples the ARM11 clock and the system tick with it, so the tick rate is not the libctru constant | Call `rc_profile_calibrate` | `source/util/rc_profile.h` |
| A data abort writing 40 bytes below SP on a plain register push, in a session with packet loss | The 32 KB stack was exhausted by cumulative call depth with every frame under the limit, which `-Wframe-larger-than` cannot catch. The deepest path is the audio loss-concealment chain, which runs only when a packet is lost | `rc_stack.c` defines `__stacksize__` as 128 KB. Anything large still belongs in `.bss` or on the heap | `source/util/rc_stack.c` |
| `SESSION_REPLY` fails on every attempt | `rc_log` held a 512-byte format buffer as a local, and it is called just before the stack-hungry P-521 verification on the 32 KB main-thread stack | The format buffer is static. A second logging thread needs a lock, not a local | `ports/libripcord/util/rc_log.c` |
| The whole console goes down hard enough to need the power button held, with a scale worker running | `gfxGetFramebuffer` and `gfxFlushBuffers` were called from the worker while the receive core called `gfxSwapBuffers`. libctru's gfx API is not thread-safe | The receive core resolves the framebuffer and passes it in. The worker makes no gfx or GSP call and flushes with the kernel cache syscalls | `source/media/rc_mvd.c` |
| A lock-up on the first frame, with a scale worker running | `rc_log` was called from the worker. It writes to the console and to a file on the SD card, which puts two threads inside newlib stdio and the filesystem with no lock between them | Capture the values on the worker and log them on the receive core | `source/media/rc_mvd.c` |
| Demux reports 2684 us/call against about 750, and the receive core reads 64% busy against about 27% | The inline blit runs inside `rc_mvd_decode_frame`, which runs inside the demux callback. The scale stage was missing from the nested-stage list, so scaling was counted twice | Keep the scale stage in the nested list | `source/util/rc_profile.c` |
| The profile headline reads 74% when the receive core is at 47% | With the scale on core 2, every stage was added up as a share of one core | The headline is per core, and the receive core gets its own line | `source/util/rc_profile.c` |

(Unresolved: two rows above give different causes for a hard lock with the scale on a second thread. One says
core 2 needs an exheader flag that this program does not have. The other says gfx calls were made from the
worker. Which of them it was is not settled, and [`SETUP.md`](SETUP.md), "Architectural research still owed",
records a probe in which `threadCreate` succeeded on core 2. Both rows are kept.)


### Network

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| `bind() failed: 22` before a packet goes out | The socket bound port 0, which the SOC service rejects with `EINVAL`. The same call is accepted on the PS3 and on Unix | Bind a fixed port | Section 1, "What each outcome means" |
| Packet drops that appear first in the busiest bursts and look like a Wi-Fi ceiling | The buffer handed to `socInit` was undersized or misaligned | Use `rc_soc_init`, which owns a 1 MiB buffer aligned to 0x1000 | [`SETUP.md`](SETUP.md), section 6 |
| High unit loss on a link that is fine | The stream socket had not set `SO_RCVBUF`, so the figure measured the port's own buffer overrun. With it set, the same link lost one unit in 5,489 | Set `SO_RCVBUF` before trusting a loss figure | `ports/libripcord/session/halyard_pairing_file.h` |
| `pairing.txt is missing host, registkey and/or a 16-byte companion` with all three fields present | A hex value is too long. The decoder returns "bad" for malformed and for over-long input, and the loader reports the three required fields in one message | Count hex characters: `registkey` is at most 8 bytes, `companion` exactly 16 | Section 0.3, the callout |
| The console resets the session 15 to 30 seconds in, during a Takion handshake | The plain connect call blocks for its whole retry budget and the control channel's heartbeats go unanswered | Use `takion_channel_connect_ticked` and answer heartbeats from the tick | Section 2, "Triage" |
| GMAC verification costs 1,264 us for a packet of about 1,100 bytes, about 22% of one core across a stream | A bit-serial GF(2^128) multiply | The multiply is byte-indexed from tables built once per key, not per packet | [`SETUP.md`](SETUP.md), "Optimisation results, measured on hardware" |
| Loss appears at 960x540 | 540p costs roughly 2.25 times the decode and scale of 360p, on the core that also runs the receive loop. At 640x360 and 60 fps that core is already at 84% | Drop `fps` to 30 | `ports/libripcord/session/halyard_pairing_file.h` |
| In the link test every stage's p99 jitter lands within a few hundred microseconds of 16,850 or 33,400 us, whatever the target rate | The socket drain shared a loop with `gspWaitForVBlank`, so packets bunched for up to 16.7 ms between drains. The figure is the loop's cadence, not the network's | Poll the socket continuously and redraw the HUD on its own clock | `source/linktest/main.c` |
| Loss that looks like a link ceiling and is identical with decode on or off | The receive loop read one datagram per 2 ms sleep. That caps the rate at 500 packets a second, and a keyframe is a burst of a dozen or more units | Drain until the socket is empty, bounded per tick, then sleep | `source/connect/main.c` |

### Stream, control and input

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| `control channel closed by console` at about 70 seconds under a real game, in a session healthy in every other respect | `service_control` drained one control message per call and fell behind | Drain up to `CONTROL_DRAIN_LIMIT` messages per call | `source/connect/main.c` |
| Runs at 60 fps go black at about 29 seconds with `control channel closed by console` | One outer iteration drains up to 64 packets. At 60 fps that is about 200 ms of decode and scale between two chances to answer `HEARTBEAT_REQ` | Service the control channel from inside the packet drain as well, every sixteenth packet | `source/connect/main.c` |
| `control channel closed by console` with nothing else to go on | Two different faults end this way: the loop stopped answering `HEARTBEAT_REQ`, or the console hung up for a reason of its own | Read the logged gap since the last heartbeat. A few seconds means the console was still talking up to the close; tens of seconds means this side went deaf first | `source/connect/main.c` |
| The picture never recovers after a loss, and a session shows one keyframe | H.264 resynchronises only at an IDR, the console does not send one unprompted, and no `IDR_REQUEST` was sent | Send `IDR_REQUEST` on a loss event, rate-limited | `source/connect/main.c` |
| Under a real game the console never backs off: 60,066 units lost against 39,177 received, with every IDR request adding another keyframe burst | Loss reports went out with `lost` left at zero, so every 200 ms the console was told the link is perfect. The meaning of `lost` is `[X]` | Report `lost` as well as `received`, from `stream_demux_take_packet_stats` | `source/connect/main.c`; `ports/libripcord/takion/takion_control_sealer.h` |
| `/sess/init -> 403` or `ECONNRESET` on a back-to-back session, which looks exactly like a rejected resolution | The next connect found the previous session still tearing down. A 2 s gap was not enough | The resolution probe waits 5 s between sessions | `source/connect/main.c` |
| The reported bits/pixel is 2.25 times too low | It was divided by the requested 960x540 while 640x360 was on the wire. The console declines a resolution silently | Divide by the dimensions `STREAM_INFO` reported | `source/connect/main.c` |
| A `dumpvideo=1` capture has 332 `frame_num` discontinuities across 941 pictures and still looks perfect on a PC | Each frame was written to the SD card on the receive thread, which stalled the drain and lost 2,168 units. ffmpeg conceals such gaps silently | The dump buffers in RAM and is written after the media window. The replay prints `frame_num gap(s)` on load; trust that line | `source/connect/main.c`; `source/mvdreplay/main.c` |
| Input arrives delayed, repeated or in the wrong order | The pad was polled on the outer loop, about 1 kHz when the socket is quiet, and the raw circle pad jitters by one unit continuously. About a thousand state packets a second went out | Poll on an 8 ms clock, and apply the circle-pad deadzone before scaling so rest reads exactly zero | `source/connect/main.c` |

### Video and decode

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| Silence or garbage from MVD and no error | A NAL unit was fed from an ordinary heap or stack pointer. MVD reads through physical addresses | Copy each unit into an aligned linear staging buffer and call `GSPGPU_FlushDataCache` before the call | "Where it stops in the media phase" above, for the unaligned case |
| Reds and blues look swapped | The `videoformat` setting, not the blit. MVD can emit either byte order and the top screen is configured RGB565 | Switch `videoformat` between `bgr565` (the default) and `rgb565` | `ports/libripcord/session/halyard_pairing_file.h` |
| On-screen text is unreadable | In 400x240 mode every ladder resolution is wider than the screen, so columns are point-sampled away. A 360p encode also destroys small text before it reaches the wire | `widescreen=1` (800x240) keeps every column of a 640-wide stream. Ask for 960x540 | `ports/libripcord/session/halyard_pairing_file.h` |
| A decoder accepts the stream and shows black | The stream is HEVC, and MVD decodes H.264 only | Ask the demuxer whether the parameter sets describe HEVC, and refuse it | [`SETUP.md`](SETUP.md), section 6 |

### MVD decode

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| A slice of the first keyframe returns `0xD86170CC` (MVD, OutOfResource, Permanent) at 960x540, then a data abort if feeding continues | The work buffer was sized from `mvdstdCalculateBufferSize`, which under-reports. At 960x540 it asks for 6888 KB and `mvdstdInit` accepts that | Allocate the larger of the calculated size and the browser default of 9217 KB. On a Permanent-level result shut the decoder down and stop feeding it | `source/media/rc_mvd.c` |
| The config is accepted without complaint and nothing is written | The raw 360 height was passed to `mvdstdGenerateDefaultConfig`. A 640x360 stream is 640x368 of decoded picture | Round both dimensions up to a multiple of 16 before generating the config, and size the buffer for the padded height | `source/media/rc_mvd.c` |
| Decode succeeds, render succeeds and nothing is written anywhere | `MVDSTD_SetConfig` failed, so the output address was never applied | Check its result. Failures are counted and the result is logged once | `source/media/rc_mvd.c` |
| Render reports `MVD_STATUS_OK` with zero render errors, and the output buffer never changes | An entry list was registered with `mvdstdSetupOutputBuffers`, which diverts output away from the config path | Do not call it. Set `physaddr_outdata0` through `MVDSTD_SetConfig` | "Where the video path stands" above |
| Render reports `MVD_STATUS_OK` and nothing appears | The buffer is in the 0x14* linear mapping. MVD accepts only the 0x30* region and refuses the other silently | Read the logged virtual address of the buffer, which says which region it is in | "Where the video path stands" above |
| Every render call fails at once with `0xFFFFFFFF`, and there are no pictures | A NULL config was passed to `mvdstdRenderVideoFrame`. libctru's header documents that as supported, and the compiled function returns before touching the hardware | Pass the config pointer | "Where the video path stands" above |
| Process returns `MVD_STATUS_OK` and there is one render error per keyframe | The config's output size differs from its input size. MVD does not scale | Keep output equal to input and scale on the ARM11 | "Where the video path stands" above |
| No pictures, with each unit fed bare | The 00 00 01 start-code prefix was stripped from the NAL unit | Feed each unit behind a three-byte prefix | "Where the video path stands" above |
| A successful MVD call is read as a failure | MVD reports success as `0x17000`, not 0, and entry points differ: `mvdstdInit` returns a plain 0 while `mvdstdSetupOutputBuffers` returns `MVD_STATUS_OK` | Check every MVD result through `mvd_ok` | `source/media/rc_mvd.c` |
| Valid units are counted as process errors | Hardware returns `0x17005`, which is level 0 (Success), module 92 (MVD). libctru's `MVD_CHECKNALUPROC_SUCCESS` lists only `0x17000` to `0x17004` and `0x17007` | Treat a result outside the list as an error only if its level field is non-zero | `source/media/rc_mvd.c` |
| The IDR never completes, and about 20 partial frames are blitted per keyframe | The console sends one slice per MTU, so a keyframe is about 20 NAL units. `MVDSTD_SetConfig` was re-applied between the slices of one picture, or a render was attempted after every unit | Configure once per access unit, after its parameter sets and before its first slice. Render once, after all of its units | `source/media/rc_mvd.c`; [`SETUP.md`](SETUP.md), Phase 6e |
| A clean picture after each keyframe decays into streaks and then a flat field | A sentinel value was stamped into four corners of the output buffer before each access unit. The stream has `refs=1`, so that buffer is what the next P-frame predicts from, and the wrong pixels spread until the next IDR | Never write into a buffer the decoder predicts from. The render result is the picture-ready signal | `source/media/rc_mvd.c`; [`SETUP.md`](SETUP.md), Phase 6e |
| A flat grey field with only moving macroblocks carrying content for a whole pass from a cold decoder, while every pass after a rewind is perfect from identical input | The first access unit was fed once | Feed the first keyframe's whole access unit twice, once per decoder lifetime. Repeating only the parameter sets changes nothing | `source/media/rc_mvd.c`; [`SETUP.md`](SETUP.md), Phase 6e |
| `FRAMEREADY` on every frame with a flat grey field | The decoder was given slices it cannot decode: the SPS (type 7) and PPS (type 8) never arrived, or arrived after the IDR that needs them | Read the log of the first units fed | `source/media/rc_mvd.c` |
| Every sample of the output is exactly neutral grey (R==B, G==2R) | MVD clears the output buffer during processing, and the buffer was never rendered | Render unconditionally after each access unit | `source/media/rc_mvd.c` |
| Five system exceptions whose register context is identical across builds | A blocking render (`wait=true`) coincided with them. The identical context points at the MVD module faulting, not this process | Call the render non-blocking and poll while it returns BUSY, re-applying the config before each retry | `source/media/rc_mvd.c` |
| In the replay, four crashes with one register context: the same PC across builds, lr = 0, only the faulted data address changing | The stream was switched mid-run, by handing a warm decoder a new sequence parameter set or by tearing MVD down and re-initialising it | One decoder lifetime per process. The replay chooses its stream at startup | `source/mvdreplay/main.c` |
| The picture updates less than once a second while the decoder sits idle at 10% of one core | Skip-until-keyframe was on with 7% unit loss: 113 loss events caused 1,739 of 1,789 frames to be skipped | Leave `skipuntilkeyframe=0` and decode through the damage, which the next IDR clears | `source/media/rc_mvd.c` |
| In the replay the screen stays blank, with no picture and no grey | `is_keyframe` was passed as 0 for every unit, and the decoder drops every access unit until one arrives marked as a keyframe | Read the flag from the bitstream: an access unit holding an IDR slice (NAL type 5) is a keyframe | `source/mvdreplay/main.c` |
| In the replay the screen sits unchanged for 18.8 seconds, which looks like a decoder that produced nothing | All 941 pictures were decoded in one batch with one buffer swap at the end, so every blit landed in the back buffer | Decode one access unit per call from the main loop, at vblank rate | `source/mvdreplay/main.c` |
| The probe reports a flat grey field as healthy, for example `14720/14720 non-zero` | It counted non-zero samples, which a uniform grey buffer passes, or measured luminance spread, which a grey field with a few bright moving pixels shares with a real picture | Measure the share of samples that differ from the frame's own mean: typically 40 to 80% for a real picture, a few percent for a cleared buffer with motion in it | `source/media/rc_mvd.h` |

### Display and scaling

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| In widescreen the picture is stretched to twice its proper height | The letterbox height was computed from 800 columns. Widescreen pixels are half as wide, so the panel's aspect is unchanged | Compute the letterbox against the physical 400-wide aspect | `source/media/rc_mvd.c` |
| 40% of A/V units lost at 60 fps while MVD decodes without a single error, with the receive core at 90% | The untiled blit cost 12.07 ms a frame. The destination is column-major, so walking a column walks the source with a 1280-byte stride, a different cache line for every pixel | Blit in 32x32 output tiles, which keeps each tile's source region in L1 | `source/media/rc_mvd.c` |
| A blank screen with 16 pictures decoded and zero render errors | The framebuffer was not flushed after the CPU scale, so the pixels sat in the data cache and the display controller never saw them | Flush after the scale, on the core that wrote the pixels | `source/connect/main.c`; `source/media/rc_mvd.c` |
| 6.5 swaps a second against a decoder producing 53 pictures a second | Present ran once per outer iteration, and a 64-packet drain costs tens of milliseconds | Call the present check from inside the drain loop as well as after it | `source/connect/main.c` |
| About 9 fps with the threaded scale: 1,661 pictures decoded and 1,236 shown | The present check ran every sixteenth packet, and the threaded scale needs one call to start and another to collect | Check every fourth packet | `source/connect/main.c` |
| Seven of every eight scaled frames are never shown at 60 fps: 3,176 scales against 390 swaps | One scale per decoded picture. The decoder outruns a 60 Hz display whenever it is keeping up | Call `rc_mvd_scale_begin` at display rate, not decode rate | `source/media/rc_mvd.h` |

### Audio

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| Audio sounds underwater: every band above about 5 kHz is corrupted | The whole packet payload was handed to the Opus decoder. CELT sizes its per-band bit budget from the packet's byte length, so the redundant units are read as high-frequency coefficients | Decode only the first unit. The demuxer already strips the rest, and that lifts left/right correlation from 0.13 to 0.58 | [`ps5-remoteplay-v1-spec.md`](../../docs/protocol/ps5-remoteplay-v1-spec.md), section 6 |
| Clicking, with 1,448 starved buffers in a 60-second run | A 30 ms ring target against 33 ms wave buffers left every refill 160 samples short | The target is derived from the buffer size: two buffers' worth | `source/media/rc_audio.h` |
| Clicking that neither a deeper queue nor a rate trim fixes | One `ndspWaveBuf` per 10 ms Opus frame. A channel holds four queued buffers, so the buffers had no slot to go into | Decode into a ring and refill three large wave buffers from it | `source/media/rc_audio.c` |
| The reported average ring depth is negative after a long session | The depth sum overflowed 32 bits. `long` is 32-bit on this ABI, and an 80-minute session passed `INT32_MAX` | The sum is 64-bit. Any counter multiplied by a session's frame count needs that width | `source/media/rc_audio.h` |
| The audio drifts out of tune | The rate-trim limit was widened to 3% and the loop pinned there. 3% is about half a semitone | The limit is 0.5% either way. If drift exceeds it, drop or duplicate a frame occasionally and do not bend the pitch | `source/media/rc_audio.c` |
| The rate loop reads the same +9375 ppm across runs and across a tripled clamp | A proportional-only loop cannot hold a steady offset at zero error, so it settles at whatever error produces the trim it needs | The loop integrates | `source/media/rc_audio.c` |
| Audio that is audibly wrong, or slightly out of tune | The 48 kHz channel is resampled to the DSP's native 32728 Hz. `NDSP_INTERP_NONE` is nearest-neighbour decimation and `NDSP_INTERP_LINEAR` is a two-tap approximation | Use `NDSP_INTERP_POLYPHASE` | `source/media/rc_audio.c` |
| `ndspInit failed - no audio` | Usually missing DSP firmware, which is a property of the console and not of this code: NDSP needs a `dsp1.bin` dumped from the handheld | Dump `dsp1.bin` to the SD card. The session carries on without sound | `source/media/rc_audio.c` |

### Build

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| The link fails with "No such file or directory" for a build directory that was never created | Several build products used an order-only prerequisite on a shared `build` directory target. GNU Make sees a cycle and silently drops the mkdir | Each recipe creates its own output directory with `@mkdir -p $(@D)` | `Makefile`; [`SETUP.md`](SETUP.md), section 3 |

## 4. What to bring back

Three files from the SD card:

```
discovery.log     (two runs: awake and resting, appended — each run starts "---- new run ----")
session.log
takion.log
```

Probe 4 writes `connect.log` as well. Plus, written down or photographed:

- The furthest checkpoint reached in probe 2, and the exact status code if it stopped at a `4xx`.
- Every `ctrl message type 0x....` line.
- How long the binary channel survived before closing, if it closed.

Logs append, so a second run does not destroy the first. Copy the whole file.

---

## 5. Afterwards

Update the "Where this stands" checklist in [`BRINGUP.md`](BRINGUP.md) and the relevant phase section in
[`SETUP.md`](SETUP.md) with what happened, failures included, with its numbers and its caveats.
