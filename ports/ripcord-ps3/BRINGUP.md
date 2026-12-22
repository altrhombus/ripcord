# ripcord-ps3: bring-up record

This is the dated record of bringing the PS3 port up, in the order it happened. Entries are not rewritten, so
an early one describes an earlier state. [`README.md`](README.md) has the current state, and the licensing
section that used to close this file.

[`SETUP.md`](SETUP.md) records what the toolchain install took, what it corrected, and — at some length —
the five runs it took to get a program to start at all. It is written for the same Linux box the 3DS and
Vita ports are built on.

> **Two claims were retired here on 2026-09-18, and are named rather than quietly deleted.** This section
> said *"no PS3 on hand yet, which is fine: none of the work that comes first needs one"*, and that
> *"everything above the seam — sockets, threads, decode"* was untouched by hardware. Both were true when
> the port was scoped and neither survived it: there is a console, sockets and threads and decode are all
> hardware-verified, and the port streams. The argument they were making — that a *toolchain* unblocks more
> of a port than a console does, and that the first steps were chosen to need neither the core nor the
> hardware — held up, which is why it is worth recording that it was made in advance rather than in
> hindsight.
>
> The same paragraph also described this work as a branch sitting on `feat/ports-common`, with `ports/common`
> not yet on `main`. It merged on 2026-09-18; `ports/common` is on `main`, and so is this port. (On 2026-09-24 it moved again, to `libripcord/`, when the macOS client made it more than the ports' core.)

## Why this port is only the decoder

`libripcord/platform/rc_platform.h` is the entire list of things the portable core asks of an operating
system, and it is **four functions**: `rc_time_ms`, `rc_sleep_ms`, `rc_tick`/`rc_tick_hz`, and
`rc_random_bytes`. Sockets needed no seam, because both consoles expose the BSD names.

The Vita port, which is not in this tree, is the measure of what a new target costs:

```
rc_platform_vita.c    67 lines
rc_random_vita.c      70
rc_stack_vita.c       56
app/main.c           187
                     ---
                     380 lines
```

Protocol, transport, crypto, discovery, control session and input encoding are already portable and tested
against known-answer vectors on a host compiler. **So the PS3 port is a hundred-odd lines of platform
layer plus one hard thing: the video decoder.**

The media path is deliberately absent from `rc_platform.h`. Decode, audio out and present are installed by
each port as callbacks, because they are the largest platform surface and the least shared.

## The platform layer

`source/platform/rc_platform_ps3.c`. It compiles against real PSL1GHT headers and has run on a
console. A row is `[X]` on behaviour unless its note says it was confirmed on hardware.

| Seam | PS3 | Note |
|---|---|---|
| `rc_time_ms()` | Derived from the time base, **not** a wall clock | The seam forbids going backwards, and the PS3 has a user-settable date and an internet time sync. One monotonic source makes that property structural rather than hoped for |
| `rc_sleep_ms()` | `sysUsleep(ms * 1000)` | **Microseconds, confirmed on hardware.** A 1000 ms sleep measured 79,800,986 ticks against an independently-reported 79.8 MHz time base, which only works out if the units are what the seam assumes |
| `rc_tick()` / `rc_tick_hz()` | `mftb`, at whatever `sysGetTimebaseFrequency()` reports | **The 79.8 MHz magic number is gone** — lv2 answers it directly (syscall 147), and 79,800,000 survives only as the value the bring-up program cross-checks against. On the console the two agreed to 12 ppm, so the documented figure was right all along; the point is that the port no longer *depends* on it having been |
| `rc_random_bytes()` | `sysGetRandomNumber`, in `source/platform/rc_random_ps3.c` | Resolves against `sysPrxForUser` — the always-resident library, so no `sysModuleLoad` first. Capped at 4096 bytes a call, so the body is a chunking loop. **Both of its `[X]`s are now closed on hardware:** zero does mean success, and lv2 *does* tolerate an unaligned destination — `rc_random_init()`'s probe asks for bytes at a deliberately odd address and it passed |
| sockets | PSL1GHT BSD names after `netInitialize()` | **Confirmed on hardware.** UDP socket, broadcast, `bind()`, `sendto`, `recvfrom` — the PS3 found a real PS5 on the LAN. `netInitialize()` is required first, as predicted, and `sin_len` is the trap: the PS3's `sockaddr_in` carries the original BSD length byte that Linux and the 3DS dropped |

Three of the four functions read the PowerPC time base with one instruction, so the file's exposure to
PSL1GHT is one sleep call and one frequency query. With the frequency asked of lv2, a disagreement in the
bring-up program's tick-against-sleep measurement is evidence about `sysUsleep` specifically.

`bind()` to port 0 is **accepted** on the PS3, so the 3DS's restriction is that platform's own.
`rc_platform.h` records the answer.

`sin_len` is not required. The PS3's `sockaddr_in` carries the original BSD length byte that Linux and the
3DS dropped, and this port sets it because PSL1GHT's own sample does. `libripcord` builds `sockaddr_in` in
`halyard_control_session.c` and `rc_tcp.c` and never sets the field, so the question went to the hardware:
`rc_discover.c` broadcasts the same SRCH probe twice, once with the field zeroed, and **the console
accepted both and replied to both.** `libripcord` needs no change.

### Discovery works, from the console

```
disc:  broadcasting SRCH for 3000 ms
       bind() to port 0: accepted
       sent 1 probe(s), 1 datagram(s) back, 1 parsed
       192.168.1.42  PS5  MyConsoleName  id=...  sw=...  standby
```

`libripcord` builds the SRCH datagram and parses the reply, and `source/discovery/rc_discover.c`
contributes sockets, a broadcast address and a deadline. The console answered from **standby**: discovery
replies in rest mode with a different status line, which is what makes LAN wake possible.

### The CSPRNG — implemented, and why it is a probe

`source/platform/rc_random_ps3.c`, as of 2026-09-11.

Established from our own installed toolchain with `ar` and `objdump`: the call is
`sysGetRandomNumber(void *, u64)` in `<lv2/system.h>`, it is defined in `liblv2.a`, which this port already
links, and it is a **PRX stub** resolving against `sysPrxForUser`, the library the loader binds without
being asked. So there is no `sysModuleLoad()` to perform first.

Not established from the toolchain, and why `rc_random_init()` draws a probe: whether zero means success,
and whether an unaligned destination is accepted. The probe asks for bytes at an odd address on purpose,
and rejects a call that reports success while writing nothing, which is what an unimplemented syscall
looks like and would produce an all-zero key. (Both were later closed on hardware: see the table above.)

36 host checks in `tests/random_test.c` cover the half that does not need a console: the chunking loop,
the refusal to return a half-filled buffer, the gate before init, and the inversion in
`rc_random_rng_callback`. They build `rc_random_ps3.c` unmodified against a stand-in for the SDK header,
and prove nothing about lv2.

### The main thread's stack — settled, and it cost two runs to settle

`SYS_PROCESS_PARAM(1001, 0x100000)` in `source/app/main.c`, and **the second argument is a raw byte
count**. This document previously said it was one of the `SYS_PROCESS_SPAWN_STACK_SIZE_32K` … `_1M`
enumerations. That was wrong and it shipped: `SYS_PROCESS_SPAWN_STACK_SIZE_1M` is `0x70`, so the binary
asked lv2 for a **112-byte stack**, and crashed before `main()` with no output of any kind.

Every sample in PSL1GHT writes `SYS_PROCESS_PARAM(1001, 0x100000)`. The field immediately after this one
in the same struct is `SYS_PROCESS_SPAWN_MALLOC_PAGE_SIZE_1M`, which is `0x00100000`. The `_STACK_SIZE_*`
names belong to the `flags` argument of `sysProcessExitSpawn`, a different call.

The Vita's `--gc-sections` trap does **not** repeat here: built with this port's exact flags,
`.sys_proc_param` survives at 32 bytes with its magic and size intact, through `strip` and `sprxlinker` as
well. No linker pin is needed.

**Still open `[X]`:** the default the loader applies when the macro is absent. Never measured.

### What lv2 does with SPU thread arguments — measured, and it cost four runs

`sysSpuThreadInitialize` takes a `sysSpuThreadArgument` with four `u64` fields, and every SPU `main` in
PSL1GHT's samples is declared to receive four of them. **lv2 delivered `arg0`, `arg1` and `arg2` intact
and `arg3` as zero.** The SPE then DMA'd to effective address 0, the MFC faulted, and the thread died
before its next instruction.

Every SDK sample declares the four-parameter signature and **not one populates `arg2` or `arg3`**. `[X]`
Whether `arg3` is reserved by lv2 or simply not delivered is unknown, and the fix does not need it.

The port passes **one** argument, the effective address of a job block in main memory that the SPE fetches
by DMA before doing anything else. A decode job has far more than four parameters in any case.

The diagnostics that found it are still in the program: a heartbeat the SPE writes to its own local store
(read back by the PPE with `sysSpuThreadReadLocalStorage`, which does not need the SPE to participate),
and a mirror of the job block as the SPE received it. Between them they separate "never ran", "ran and its
DMA went nowhere", and "was handed the wrong address".

### The shared core is byte-order clean — **measured, not argued**

`libripcord` is the code every port shares, and until 2026-09-12 every assertion in it had only ever run
on little-endian x86. The PPE is big-endian.

**All eleven of its runners** now build for the PPE and run on the console, and the counts match the host
runner for runner:

```
core:  running libripcord's suites on this hardware
       discovery pass  session pass  takion pass  stream_header pass
       stream_demux pass  input pass  fec pass
       control_crypto pass  stream_crypto pass  ecdh pass  control_proto pass
       3287 assertions passed, 0 failed        (host: 3287)
```

That covers Reed-Solomon and the Galois tables, the Takion handshake, data chunks, SACK and reassembly,
stream framing and A/V demux, discovery, the control session, input encoding, and the crypto. A wrong key
derivation does not crash; it produces a session that negotiates and then silently fails to decrypt.

`ecdh` runs against **mbedtls cross-built for the PPE**, with no new code:
`libripcord/tools/build-mbedtls.sh` already takes `CROSS=`, so `CROSS=powerpc64-ps3-elf-` produced a
102 KB `libmbedcrypto.a` from the same pinned, hash-verified 2.28.8 release the host suite and the Vita
port use.

The four vector-backed runners read `.kat` files from `/dev_hdd0/ripcord-vectors/`, copied across by hand.
They are captures-folder material and are not embedded in the binary. A missing file reports `skipped`,
not a failure, which is the contract `ecdh_test` already has on the host when its backend is absent.

Reading the source had predicted it: 28 sites assemble multi-byte values with explicit shifts and there is
not one multi-byte pointer cast in the transport, stream, session or util layers.

(Superseded: a note here said the four vector-backed runners had still to be run on the console. The run
above has all eleven.)

## Can the hardware do it?

| Concern | PS3 | Verdict |
|---|---|---|
| H.264 decode | openh264 on the PPE: **177.8 fps at 640x360**, measured on hardware. No SIMD, no SPEs | Was "the whole problem". Extrapolates to ~44 fps at 720p, which is 1.3x off 60 and inside 30. See [`DECODE.md`](DECODE.md) §1 |
| Crypto | PPE trivially | Free — the New 3DS manages it at 268 MHz |
| Opus | Software, PPE | Free |
| RAM | 256 MB XDR + 256 MB GDDR3 | Ample — a 720p NV12 frame is ~1.4 MB |
| Colour convert + scale | RSX shaders | Free, and the right place for it |
| Network, wired | Gigabit Ethernet | Ideal |
| Network, Wi-Fi | **802.11 b/g only, every model** | ~20 Mbps real. Workable at the 10 Mbps default, poor headroom. Prefer wired |
| Input | DualShock 3 | Needs a profile — no touchpad, no adaptive triggers, accelerometer + single-axis gyro `[X]` |
| Display | HDMI to 1080p | The first target where the screen is not the limiting factor |

The 3DS port had a hardware decoder (MVD) and almost no CPU. This one was scoped as abundant CPU and no
decoder. (Superseded: the console has its own decoder. See `DECODE.md` §6.)

## What the console sends — measured

Parsed out of the two decrypted Annex-B dumps the 3DS port already wrote. Both agree; recorded in
`docs/protocol/ps5-av-stream.md` as **[W]**, and in `DECODE.md` §2.

**Main profile, CABAC, progressive, I- and P-slices only, no 8×8 transform, one slice group, 4:2:0.**

CABAC is the answer that decides the decoder base: see `DECODE.md` §1, which recommends openh264. No
B-slices means no reordering and no bipredictive motion compensation, and Main, not High, removes the 8×8
transform and scaling matrices.

Slices per picture measured 1–2 in the steady state (the 22-slice maximum is the rare IDR). Both dumps are
640×368, so **whether that scales at 720p is unmeasured `[X]`**.

## The network track — measured, on hardware

All of the below ran on a real PS3 against a real PS5.

**Discovery, wake, and the control plane.** Discovery finds the console and parses its reply. A `WAKEUP`
from the spec's source port woke it from standby in **~12.3 s**, consistently, across every run that has
measured it. A deadline sized for an already-awake console reports a slow console as an absent one.
`ARM` → `/sess/init` → `/sess/ctrl` then open the binary control channel.

**The sign-in gate.** A console whose profile is locked answers the control session with `LOGIN_PROMPT`
(`0x0004`) and nothing else: no `SESSION_ID`, no heartbeats. A console that has not authorised the client
**silently drops every Takion INIT**, so anything attempted past this point times out and looks like a
transport fault. The reference client answers the prompt with a passcode, and so does this port; the
passcode arrives out of band as `pin=` in the pairing record, the same route the registration key already
travels, and is never logged.

Established by controlled experiment on 2026-09-14, one build, one variable: without `pin=` the run stops
at the prompt; with it, `SESSION_ID`.

**The console's half of the control channel is readable.** The control-field cipher's counter is
per-connection and shared across a whole *direction*, so each side counts independently: ours spends 0–4
on the `/sess/ctrl` request fields (which is why a passcode is 5), and the console spends 0 on its own
`/sess/ctrl` response, so its next encrypted frame is **1**. Only payload-carrying frames spend a counter.
Heartbeats and the login prompt carry nothing and spend nothing.

Confirmed on hardware: the console's `LOGIN` (`0x0005`) verdict decrypted at counter 1 to exactly `0x00`,
"accepted".

**The session is negotiated, end to end.** On 2026-09-14 a PS3 woke a PS5, answered its sign-in gate,
brought up both Takion channels, ran senkusha's gating legs, and completed the ECDH exchange:
`SESSION_REQUEST` 1800 bytes on P-521, `SESSION_REPLY` 203 bytes, the reply's point verified under the
handshake key, and all four per-direction stream keys derived.

**Two bugs it cost.**

The first was in `ports/common` (now `libripcord/`) and every port had it. `takion_reassembler_first`
returned two different lifetimes: a message needing reassembly was copied into the reassembler and lived
as long as the channel, while a message arriving complete in one chunk had the caller's pointer handed
straight back, and in `takion_channel_poll` that buffer is a local. Anything under about a kilobyte
arrives in one chunk. Both headers already promised otherwise.

It looked like a crypto fault for eleven hardware runs. A 203-byte `SESSION_REPLY` is one chunk, so its
HMAC verified, since that read happens immediately, and the on-curve check failed a few calls later, once
mbedtls's own frames had overwritten the point. What found it was fingerprinting the derivation's own
argument, finding it differed from the copy, and seeing that adding a read-only call changed the answer.

The second was this port's Makefile, which tracked no header dependencies, so editing a header rebuilt
nothing that included it. A struct that gained a field left older objects reading the old layout, which
surfaced as one core suite failing on big-endian for a dozen builds. Readings taken from non-clean builds
during that window are suspect. `-MMD -MP` now, added by hand to the two recipes that build with
`-Dmain=...`.

**The stack size, measured.** PSL1GHT's header defines the process stack size as an *enum* (`0x70` = 1M)
while its own samples pass a raw byte count; this port passes `0x100000`. `sysThreadGetStackInformation`
reports **1,048,576 bytes given, ~6 KB used** at the deepest point of the session exchange. lv2 takes the
byte count.

**Takion is up.** Senkusha first, because the console gates the stream channel's `SESSION` exchange on a
senkusha bring-up having happened, then the stream channel's own handshake on a different UDP port. Both
completed their four-way handshake on 2026-09-14 and returned a non-zero **peer tag**, a number the
console chose.

The control session stays open throughout, serviced by a tick callback roughly every 20 ms. That is
required: the console resets a session 15–30 s after heartbeat replies stop, the UDP waits are longer than
that, and this port has one thread.

**Sealed, and the console has described the stream.** Once the keys exist, GMAC sealing goes on before
anything else is sent: from that moment the console authenticates every control packet it receives. SACKs
are sealed too. The channel routes every outgoing control packet through one callback, so that holds by
construction.

`STREAM_INFO` then arrives unprompted and is acked. On 2026-09-14 it carried **330 bytes**: a request for
960×540 granted at 960×540, a **40-byte video header** (the SPS/PPS, without which the first IDR cannot be
decoded; they are not carried in the video stream) and a **14-byte audio header**. It is acked whether or
not its payload parses: the ack means "received".

**The console is streaming, and every packet authenticates.** On 2026-09-14, six seconds of a held
session carried **1250 A/V packets, 842,990 bytes** (653 video, 597 audio) and **1250 of 1250** verified
under the A/V rule.

That rule is not the control rule: the tag sits at offset 10, the keystream offset travels **in the
packet** at offset 14 and is not ours to choose, and only the tag region is zeroed in the AAD, not the
keystream offset. Getting either half wrong makes every packet fail.

**Control and A/V share one socket.** `takion_channel_poll` does an unconditional `recvfrom`, and anything
it did not recognise was consumed and discarded. Earlier runs reported "the console sent only control
traffic", which could not tell "no A/V" from "A/V thrown away". `MSG_PEEK` now reads the base type (the
low nibble of byte 0: 0 control, 2 video, 3 audio) without taking the datagram, so each one goes to
whichever reader owns it.

**There is a picture on the television.** The display came up on 2026-09-14 at **1920x1080, pitch 7680,
double-buffered**: the console's own mode, read from `videoGetState` and not chosen. What it took:

- `rsxInit`'s IO region must be **1 MB-aligned AND a whole number of megabytes** (`rsx.h` says so in the
  paragraph above the sequence). 512 KB gave `0x802100FF`.
- `rsxInit` and `videoGetState` are **PRX imports**: `nm` shows them as `D` symbols with `_stub` entries.
  `sprxlinker` patches the call sites, but `sysModuleLoad(SYSMODULE_GCM_SYS)` and `SYSUTIL` must still
  make the modules resident. Networking never needed this because `netInitialize` loads its own.
- The **command buffer is carved out of the IO region**, so asking for 1 MB of command buffer inside a
  1 MB region leaves nothing for the heap `rsxInit` builds. A small command buffer in a larger region
  works.
- **`videoGetState` reports 0 on a working display**, which PSL1GHT's own header calls
  `VIDEO_STATE_DISABLED`. The value is recorded and never judged.

Moving the display check to the front of the run, where it also failed, ruled out networking, the raw SPU,
openh264 and the decoder as causes. `rsxInit` is now **swept** across several size pairs, as the
writable-directory probe is.

## A PS5 stream, on a PS3, on a television — measured

On 2026-09-14 the whole thing ran end to end, unattended, for thirty seconds:

| | |
|---|---|
| A/V packets | **6287 of 6287 authenticated** |
| video frames demuxed | 893 |
| units lost / loss events | 9 lost, **0 events** — FEC recovered every one |
| decoded | **892 pictures from 893 frames, 0 errors** |
| on screen | **891 pictures, 29 fps** |
| decode | 11,731 µs per picture |
| colour conversion | 12,037 µs per picture |
| total against the 30 fps budget | **23,768 µs of 33,333 µs** |

Four fixes took it from a first picture to that number:

- **The display stalled the receive loop.** Blitting and waiting for vsync on the thread draining the
  socket cost 90 units and 30 loss events. Presenting is non-blocking now, and a picture arriving while
  the previous flip is in flight is dropped whole.
- **The conversion did twice the chroma work it needed.** Indexing `u[col / 2]` per luma pixel is an
  integer divide and a redundant load for every pixel; a column pair shares one sample.
- **Loss was counted and not acted on.** Over one run the console sent 893 frames and *one* keyframe, and
  686 frames failed with `dsNoParamSets | dsRefLost`. An inter-frame gap breaks every frame until the next
  keyframe, and the console only sends one **when asked**. Requesting an IDR on loss (throttled to the
  reference's 200 ms) took decoding from 205/893 to 717/858.
- **The loop slept a millisecond per packet.** At ~190 packets/s that is 190 ms of every second asleep
  with data waiting. It now drains up to 64 datagrams per pass and sleeps only when nothing arrived.

**Still flagged**: the worst drain burst reaches the bound, 64 of 64. Benign at this bitrate, since the
drain checks its timers on every packet and the bound only sets how often it yields, but it will matter if
the bitrate rises.

## Colour conversion on the SPEs

The PPE converted a 960x540 picture in **11,869 us** while also spending 11,731 us decoding: 72% of a
30 fps budget for a window occupying a quarter of the screen. The arithmetic is per-pixel with no
dependency between pixels.

| | µs per picture |
|---|---|
| PPE, scalar | 11,869 |
| 5 SPEs, scalar | 5,884 |
| **5 SPEs, SIMD** | **1,020** |

Five scalar SPEs bought only 2x, because **per pixel each SPE was 2.5x slower than the PPE**: there is no
scalar unit on an SPE, so every scalar operation is a vector operation with the value extracted and
reinserted around it, plus a branch per channel per pixel on a processor with no branch predictor.

The vector version keeps values as 32-bit lanes and multiplies with `spu_mulo`, which takes the **odd
halfwords** of two short vectors: on this big-endian machine, the low 16 bits of each 32-bit lane. Every
value fits in 16 bits, so that is a 16x16 -> 32 multiply per lane with no packing. Clamping is
`spu_cmpgt`/`spu_sel`, not branches.

**It is checked.** The first converted frame of every run is done *both* ways and the results hashed and
compared, because a coefficient in the wrong lane or a shift off by one gives a picture that is present
and subtly wrong. (The check later moved ahead of streaming: see the end of "Loss reports".)

**Shutdown.** Two tidy teardowns froze the console: terminating SPEs blocked in a mailbox read, then
asking them to leave and joining the group. The teardown now writes a quit sentinel and waits for nothing;
at process exit lv2 reclaims the thread group anyway. **The logs close before the teardown**, so a frozen
console costs a reboot and not the run's record.

## Scaling, and where the budget actually goes

The display is whatever mode the television negotiated and the source is whatever the console agreed to
send, so scaling is a permanent part of the path. It lives in the SPE conversion because that already
touches every output pixel.

On 2026-09-14, a 960×540 stream scaled to **1920×1080 full screen at 29 fps**, 891 pictures, nothing
dropped, no fallbacks, no decoder errors, no loss events:

| stage | µs per frame | share of a 30 fps budget |
|---|---|---|
| decode (openh264, PPE) | ~11,490 | 34% |
| convert **and scale** to 1080p (5 SPEs) | **3,053** | 9% |
| **total** | **14,544** | **44%** |

Scaling to four times the pixels cost about 2,000 µs more than converting at source resolution. The scale
is the **smaller** of the two ratios, so the picture fits in both directions and is centred in whichever
has room left; the larger would fill the screen by cropping. Nearest neighbour for now `[X]`: exactly
correct for the integer factor that matters most here, and not yet compared against bilinear on hardware.

Decode is now the only significant term. The first two rows are measured:

| source | decode | convert + scale | total | 30 fps budget |
|---|---|---|---|---|
| 960×540 | 11,491 | 3,053 | **14,544** | ✓ 44% |
| 1280×720 | 18,722 | 4,064 | **22,786** | ✓ 68% |
| 1920×1080 | ~37,300 `[X]` | ~3,000 (1:1) | ~40,300 | ✗ 121% |

**Decode scales as pixels^0.85, not linearly**: 22.2 ns/pixel at 960×540 against 20.3 at 1280×720. The
first 1080p estimate here assumed linear and was 8,600 µs too pessimistic. The exponent comes from the two
measured points, and the 1080p row is still marked `[X]` because it is extrapolation, not measurement.

720p is comfortable. 1080p is roughly 121% of a 30 fps budget on openh264, which is not a tuning problem.
PSL1GHT exposes the PS3's own H.264 decoder (`codec/vdec.h`, `libvdec.a`, `SYSMODULE_VDEC_H264`), which
is the path to 1080p and would free the PPE almost entirely, the same shape as the 3DS port's MVD
hardware path.

## Senkusha's measurement legs — done, and they were not the bitrate

At 720p the console sent ~1.35 Mbps while the launch spec asked for 8,000 kbps. The suspect was that the
spec declared `rtt 0` and a default MTU, figures nobody had measured, so the echo and MTU legs were
implemented:

```
senkusha echo: 10/10 echoes, handshake round trip 21 ms
declared rtt 1 ms (from the echo probe), mtu 1454 (confirmed both directions)
```

Both legs work, and the spec now declares measurements. **The bitrate did not move**: 1.35 Mbps before,
1.35 Mbps after.

Three details came from the reference and not from `ports/ripcord-3ds`:

- **The declared RTT is the MINIMUM of the samples**, rejecting non-finite and negative ones. A sample can
  only be inflated by delay, so the smallest round trip is closest to true path time and an average would
  report the queue.
- **The sample set is seeded with the version handshake**, the purest sample available, because answering
  a version request asks the console to do essentially no work. Safe *only* because the result is a
  minimum.
- Since handshake RTT is a fallback, **a non-null RTT does not mean the echo probe succeeded**. This port
  reports the echo count and the figure's provenance separately.

The MTU close is unconditional: past the open the console *is* in client-MTU mode with no other way of
being cleared, and a sequential send that a timeout can unwind past leaves the console stuck.

## Loss reports — done, and the bitrate was never the protocol

The reference sends a sealed 15-byte type-5 packet every 200 ms carrying received/lost unit counts, and
describes it as what lets "the console's rate controller adapt the encoder bitrate to the link". This
port now sends them, 135 in a 30-second run, and the bitrate did not move. **1.35 Mbps before, 1.35 Mbps
after.**

Decode headroom, the declared `rtt`/`mtu` and the loss report were each suspected, and none was the cause.
The frames settle it:

| | |
|---|---|
| video payload | 3,141,755 bytes over 30 s = **0.84 Mbps** |
| keyframe | 43,923 bytes |
| average inter-frame | 3,473 bytes → **0.03 bits per pixel** at 1280×720 |

Typical H.264 at moderate motion is 0.05–0.15 bpp. **0.03 bpp is what a near-static picture costs.** The
encoder was never being throttled: the console was showing essentially still content throughout every
measurement. An honest throughput measurement needs **moving content on the console**.

The loss reports and the senkusha legs are still correct to have: a client should report what arrived, and
a launch spec should not declare figures nobody measured.

**Where the loss report lives, and why.** In `libripcord`, on the sealer, because the outgoing keystream
offset is one sequence shared by control DATA, SACKs and loss reports alike. A loss-report path with its
own counter would repeat a position control had already spent, and a repeated position is a repeated GMAC
nonce under one key. Three offset pairs that look alike and are not: control tag@5/pos@9, loss-report
tag@7/pos@11, A/V tag@10/pos@14, and A/V zeroes only the tag in its AAD where the other two zero both.

**The agreement check moved.** The SPE/PPE agreement check originally ran on the first live frame. At
1920×1080 that was two 2-million-pixel hashes and a full PPE conversion, stalling the receive loop for
over a tenth of a second and killing the Takion channel: 58 packets where the previous run saw 6,287. It
now runs once before streaming on a synthetic picture: the gradients sweep both chroma channels and luma
across their whole range including the values that clamp, and it scales, so the scaler is part of what
must agree.

**What is not done.** Incoming GMAC tags are verified and a packet that fails is dropped (`rc_connect.c`,
`takion_channel_enable_verification`), so that gap is closed. Senkusha's echo and MTU legs run and the launch spec declares what they measure
("Senkusha's measurement legs", above), so that one is closed too. Log rotation is implemented in `libripcord`
but **has not yet fired on hardware `[X]`** — the log has not reached the threshold.

## Failure signatures

What a specific mistake looks like on this console, so the next occurrence costs a lookup and not a run.
Each row leads with what the television or the log shows; "See" names the section or file with the detail.

### Platform and threads

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| Choosing Quit from the XMB ends in three beeps and a reboot | The program registered no handler for `SYSUTIL_EXIT_GAME`, so lv2 force-terminated it with the RSX context held and the SPU thread group still running | Call `rc_ps3_exit_watch` once at start-up and test `rc_ps3_exit_requested` in every loop that calls `sysUtilCheckCallback`, so `main()` unwinds through the ordinary teardown | `source/platform/rc_platform_ps3.h` |
| The PS menu is slow while the program runs | The program never calls `sysUtilCheckCallback`. The system overlay is driven from the same callback, so the whole system utility layer starves | Call `sysUtilCheckCallback` in every long-running loop | `source/platform/rc_platform_ps3.h` |
| The console freezes during shutdown | The SPU thread group was terminated while its threads were blocked in a mailbox read, or the threads were asked to leave and the group was then joined. Each froze the console | Write the quit sentinel and wait for nothing. Never terminate, join or destroy the group. Close the logs before the teardown | "Colour conversion on the SPEs" above |
| The console locks up after a thread is added | Not established beyond the pattern: three lockups in this port came from threads added casually | Audio decodes on the receive thread and uses no event queue, because `audioCreateNotifyEventQueue` needs a thread to block on it | [`DECODE.md`](DECODE.md), "Audio" |
| A crash before `main()` with no output of any kind | The stack size in `SYS_PROCESS_PARAM` was given as the `_STACK_SIZE_1M` enumeration (`0x70`), which lv2 read as a 112-byte stack | Pass a raw byte count (`0x100000`). `rc_stack_probe` reports what lv2 actually gave | "The main thread's stack" above |
| An SPU job never completes: the phase word stays zero while the heartbeat says the SPE is running | lv2 delivered the first three SPU thread arguments intact and the fourth as zero. The SPE then did a DMA to effective address 0, the MFC faulted, and the thread died. `[X]` Whether the fourth is reserved or simply not delivered is unknown | Pass one argument: the effective address of a job block the SPE fetches by DMA | "What lv2 does with SPU thread arguments" above |
| An SPU job times out and the cause is unclear | Read the phase word and the heartbeat together. Heartbeat neither loaded nor running: local store does not hold the program (the import). Loaded only: `main()` never ran (the entry point, the thread setup, or the group never scheduling). Stuck at running: it died at or inside the transfer (the address, or the alignment rules). Past the DMA with nothing seen on the PPE: the bytes went to a different address than the one being watched. Entered and then stalled: the copy loop, its addresses, or an MFC alignment fault | Compare the arguments the SPE mirrored into local store with the ones the PPE sent | `spu/rc_spu_phase.h` |
| A hang with nothing reported after a job block gains a field | An MFC transfer whose size is not 1, 2, 4, 8 or a multiple of 16 does not fail loudly on this hardware | Keep the block a multiple of 16 bytes and pad explicitly. The compile-time size check enforces it | `spu/rc_spu_yuv_job.h` |
| A blank screen, a power cycle, and no log | An indefinite wait on an SPE that never finished | Every wait on an SPE has a deadline and reports the phase it reached | `source/spu/rc_spu.h` |
| Four frames a second, with the drain stalled for 4.4 seconds and 3,896 of 4,175 units lost | Both temperature sensors were sampled once a second from the session loop. One read costs about 14 ms, a hypervisor round trip | Call nothing in `rc_thermal.h` from the A/V path at any interval. Sample on either side of the hold | [`DECODE.md`](DECODE.md), "Heat and fan noise" |
| The console hangs inside the decoder probe and the last log line predates the probe | Not established. Five SPEs were held by the scaler group at the time, which does not prove that was the cause | Log each step before it is attempted, through a log that flushes per line | `source/media/rc_vdec_probe.h` |
| Every random draw after the start-up checks fails, including the stream session's 16-byte handshake key | The CSPRNG check called `rc_random_exit()` on its way out. The generator is a process-wide resource, and tearing it down leaves it not ready | The probe does not close the generator. Its lifetime belongs to `main()`, which closes it beside the log channels | `source/app/main.c` |
| `sysSpuImage.entryPoint` reads 0x22043300 where the linker wrote 0x278, and `segmentCount` reads 0, while the heartbeat shows the SPE running the program | PSL1GHT declares the structure as four u32s, and its third member is an address in a process whose pointers are 64 bits. The later fields are fragments of whatever lv2 really wrote | Conclude nothing from those fields. They are logged as raw numbers only | [`SETUP.md`](SETUP.md), section 6 |
| Every SPE elapsed figure reads zero, so the split between waiting on the MFC and computing never prints | The SPU decrementer does not run until it is written, so every read returns the same value | Write the decrementer at the start of the SPE program. It counts down, so elapsed is before minus after | [`DECODE.md`](DECODE.md), "The SPE colour pass is compute, not DMA" |
| The console is unresponsive ninety seconds after the SPEs stop answering | The only guard was a per-frame deadline of 100 ms, spent spinning. Every frame then paid the spin and a full PPE conversion | Sleep and do not spin, give a frame 25 ms, and abandon the SPE path for the rest of the run after five consecutive misses | `source/spu/rc_spu_yuv.c` |
| The SPEs convert nothing and the blit stays at the PPE's 11,869 us | The colour-conversion SPEs were brought up too late in the start-up order | Bring them up after the SPU check, which initialises the SPU subsystem, and before the connect | `source/app/main.c` |
| The program says it is not paired while a pairing record is present | The record was looked for only in `/dev_hdd0/` while the log, and the pairing that wrote the record, used the install directory | The record is searched for in the same directory list the log tries, in the same order | `source/connect/rc_connect.c` |
| A console that is signed in is reported as having no `np_cache.dat` | The reader refused any file larger than its buffer, and absent and unreadable shared one message | Read from the front of the file whatever its size, and report absent and unreadable apart | `source/connect/rc_account_ps3.c` |

### Network

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| The console locks inside a connect and the last log line names the call | A plain blocking `connect()` to a console that does not accept on the port waits indefinitely on the PS3 | `rc_tcp_connect` is bounded: a non-blocking connect awaited with `select()`, four seconds by default | `ports/libripcord/net/rc_tcp.h` |
| A poll loop never reaches its deadline and the console needs a power cycle | `fcntl(fd, F_SETFL, O_NONBLOCK)` returns without complaint on an lv2 socket and leaves it blocking, so `recv()` never returns | Use `rc_socket_set_nonblocking`, which sets `SO_NBIO` on this platform. The start-up probe reads the flag back | `ports/libripcord/net/rc_tcp.h` |
| The log reaches "control session open" and then eight seconds of silence | A console just woken from standby may be asking for a sign-in passcode. It sends the prompt and nothing else, and it silently drops every Takion INIT until answered | Supply the passcode (`pin=` in the pairing record, or the on-screen keyboard). The report lists which messages did arrive while waiting | "The network track" above |
| A sleeping console is reported as absent | A console just woken took 12.3 seconds merely to answer a discovery probe, and the deadline was sized for one already awake | This port waits 20 seconds | "The network track" above |
| The session is gone by the time a passcode has been typed | The on-screen keyboard call blocks, and the console disconnects a client that stops answering its heartbeats | Install a pump hook (`rc_osk_set_pump_hook`) that keeps the control session answered. It must not block | `source/input/rc_osk_ps3.h` |
| The console resets the session 15 to 30 seconds in, during a Takion handshake | The UDP waits are longer than the console tolerates unanswered heartbeats, and this port has one thread | Service the control session from a tick callback about every 20 ms (`takion_channel_connect_ticked`) | "The network track" above |
| Units lost on a clean network whenever the socket goes unread for a moment | lv2 capped a 1 MB receive-buffer request at 124,800 bytes. Decoding on the receive thread left a 94 ms gap between reads and lost 157 units | Read the granted size from the report, not the requested one. Frames are copied to a queue and decoded on another thread | `source/connect/rc_connect.c` |
| After one loss most frames fail to decode, with one or two keyframes in a whole run | An inter-frame gap breaks every frame until the next keyframe, and the console sends one only when asked. Asking once per loss event gave 2 keyframes in thirty seconds and 835 of 857 frames undecodable | The request is latched: armed at the start, re-armed by loss, repeated until a keyframe is actually delivered | "A PS5 stream, on a PS3, on a television" above |
| 890 frames arrive on a loss-free stream with no keyframe among them and no request sent | Loss was the only thing that armed the keyframe request, so a stream with no loss never asked for one | Same latch: it is armed at the start of streaming | `ports/libripcord/client/halyard_client_policy.h` |
| The packet cipher and its GMAC together cost 837 us per packet of about 1,400 bytes | A `uint8_t[16]` accumulator shifted a byte at a time stalls the in-order PPE on store-to-load forwarding | The accumulator is four 32-bit words and the table is stored pre-packed as words | `ports/libripcord/crypto/rc_gcm.h` |
| The console's P-521 point fails the on-curve check while the known-answer vectors pass on the same console, and adding a read-only call changes the result | A message that arrived in one chunk was handed back as a pointer into a local buffer, which later stack frames overwrote. Running out of stack looks the same from above | Check stack headroom first (`rc_stack_probe`), then fingerprint the bytes at the point of use against a copy taken on arrival | "The network track" above |
| Launched through ps3load, the program writes no log file anywhere on disk | The first guess was a tighter sandbox for a process spawned from `/dev_hdd0/tmp/`. On the development console the later finding was that the program had never been started | Ask what the screen shows before anything is sent. Use a package and the network log | [`SETUP.md`](SETUP.md), section 7 |
| The network log reports itself open and nothing arrives | "Open" says only that `netInitialize`, `socket` and `inet_pton` succeeded | Read `rc_netlog_first_send_result`. A byte count means the datagram left and did not survive the network; a negative value means the console refused to send | `source/net/rc_netlog.h` |
| 71 units lost and 10 loss events on a run where 5,702 of 5,704 packets authenticated | The drain slept 1 ms after each packet. At about 190 packets a second that is 190 ms of every second asleep with data waiting | Drain a burst without sleeping between packets. The burst is bounded so the control channel's heartbeats are still serviced | `source/connect/rc_connect.c` |
| `netCtlGetInfo` returns nothing when asked for this console's own address | `netCtlInit` was not called first | Call `netCtlInit` before it. The first choice is the local address of a UDP socket connected towards the console | [`DECODE.md`](DECODE.md), "This PS3's own address" |

### Video and decode

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| An 8-pixel strip of corruption down the right edge of the picture, invisible to every counter | A buffer the hardware decoder writes into was not 128-byte aligned, which corrupts the last bytes of every row | Align every decoder output buffer to 128 bytes | [`DECODE.md`](DECODE.md), "Four values no SDK header states" |
| Every picture is black and nothing reports an error, at a high declared bitrate | Too many slices in a picture. 65 slices in a 720p picture decode perfectly and 136 give black. 128 is the obvious candidate for the limit and has not been measured | Declare less bandwidth in the launch spec, since slice count follows units per frame. The warning fires between the two measured points | [`DECODE.md`](DECODE.md), "The bitrate ceiling is a slice count" |
| Pictures decode with no errors, every counter in the path advances, and the screen stays black | The counters count calls, not content. One recorded cause is a decoder opened below the level the stream needs | Read `luma_min` and `luma_max` in the live decode statistics: a picture of zeros is black | [`DECODE.md`](DECODE.md), "How it was validated, and the one that mattered" |
| The hardware decoder's chroma disagrees with a reference decode while both report the same size | The planes are packed at the display size, Y then U then V, with stride equal to width. `picture_size` is larger and is a buffer requirement, not the layout: U and V begin after 360 rows, not 368 | Compute plane offsets from the display size | [`DECODE.md`](DECODE.md), "Four values no SDK header states" |
| Highlights clip early and bright scenes read too bright (a risk, not an observation) | `cellVdec` takes a colour matrix and no range input, and expands limited range. A console sending full range would be expanded twice | Compare the range and matrix the stream's SPS reports with the first pixel of a known picture | [`DECODE.md`](DECODE.md), "The decoder's colour is byte-exact, and the SPE split is 3/3" |
| A picture that is present and off-colour | The conversion matrix. BT.709 limited range is assumed `[X]`; the console has not been asked | Check the SPS colour fields in the report | `source/video/rc_video_ps3.h` |
| About four frames a second from what looks like a slow hardware decoder | The software decoder is running as a silent fallback | The decoder chosen at open is logged; read it | [`DECODE.md`](DECODE.md), "What it is worth" |
| Blocky pictures on scene transitions, with about a dozen refused submissions a run | With two SPEs the decoder refused submissions on the large frames of a transition, and a refusal breaks the reference chain | Three SPEs scale and three decode. The scaler group is never released, so the decoder's SPEs must be left free from the start | [`DECODE.md`](DECODE.md), "The decoder's colour is byte-exact, and the SPE split is 3/3" |
| 90 units lost and 30 loss events where the run before lost none | The receive thread waited for vsync after each decoded frame, so the display's pace became the network's pace and the socket buffer overflowed | Never wait for vsync on the receive thread. Decode and blit run on their own thread, which waits for the display as the row on 649 dropped pictures describes | "A PS5 stream, on a PS3, on a television" above |
| The Takion channel dies at the first picture: 58 packets where the previous run saw 6,287 | The SPE and PPE agreement check ran on the first live frame and stalled the receive loop for over a tenth of a second | Run `rc_video_self_test` before streaming | "Loss reports" above |
| The stream is framed by a test pattern that flickers between two stale frames | Only the back buffer was cleared. The test pattern had been drawn into both buffers | Clear every buffer (`rc_video_clear_all`), not only the back one | `source/video/rc_video_ps3.h` |
| One picture reaches the screen, the flip never completes, and every later picture is dropped as display busy while audio carries on | A translucent overlay composited through the RSX's scaled blit wedged the command processor. Whether the blend operation or the pixel format was the unsupported half was not separated | The panel is opaque and copied with a plain rectangular transfer | `source/video/rc_video_ps3.c` |
| The diagnostics overlay is silently absent on a 720x480 display | A panel laid out in fixed pixels is wider than the screen, and the blit refuses the rectangle | Lay out in design pixels against 1920x1080 and convert | [`DECODE.md`](DECODE.md), "Two details that are not obvious" |
| A system dialog is raised and never appears | A system dialog composites into the application's flip stream, and the application had stopped presenting | Keep drawing and flipping while the dialog is up (`rc_osk_set_present_hook`) | [`DECODE.md`](DECODE.md), "What the OSK cost, and what it taught" |
| A blank screen at start-up | One cause among many: a video mode was configured that the display does not have | Take the resolution from `videoGetState`, never choose it | "The network track" above |
| The frame rate falls once pictures live in RSX memory, or blended text is slow to draw | A Cell read from RSX local memory is roughly two orders of magnitude slower than a write | Nothing on the PPE samples the picture per frame. Antialiased text is drawn on a surface in main memory | [`DECODE.md`](DECODE.md), "What had to change first, and it was reads both times" |
| The frame rate halves at 60 fps with full bilinear scaling on the SPEs | Mode 2 costs 21,038 us an SPE for a frame against a 16,667 us budget | Use mode 1 or nearest on the SPE scaler, or scale on the RSX | [`DECODE.md`](DECODE.md), "Upscaling on the SPEs" |
| Frames missing from the picture with no loss counted | A frame larger than a frame-queue slot was dropped without being counted | Read `frames_oversized` in the report | `source/connect/rc_connect.h` |
| What looks like heavy network loss at high bitrate or 1080p: 103,371 video packets became 32 frames | The demuxer refused, uncounted, any frame needing more than 64 unit slots | The cap is 256 and refusals are counted (`frames_too_many_units`) | [`DECODE.md`](DECODE.md), "The bitrate ceiling is a slice count" |
| The console hangs before it reaches the network, with nothing in the log | A per-port `-D` override of the demuxer's unit cap reached some objects and not others, because the core-test objects are built from their own flag list. One struct had two sizes in one binary | The cap is not overridable. Compare `stream_demux_struct_size` with the caller's own `sizeof` at start-up | `ports/libripcord/stream/stream_demux.h` |
| A decoder accepts the stream and shows black | The stream is HEVC and the decoder handles H.264 only | Ask the demuxer whether the parameter sets describe HEVC, and say so in place of decoding | `ports/libripcord/stream/stream_demux.h` |
| A freshly paired console streams at 29 fps | A record written from scratch inherited the shared core's defaults: 960x540 at 30 fps with software scaling | The port applies its own measured defaults when there is no record to load | [`DECODE.md`](DECODE.md), "Defaults are per-port now" |
| 16 access units fed to the hardware decoder, none finished, and no callback ever arrives | GCC emits a function descriptor with 64-bit fields and the firmware reads two 32-bit words, so it read the high half of the entry pointer, which is zero | Build the callback's descriptor with `__build_opd32` | [`DECODE.md`](DECODE.md), "Four values no SDK header states" |
| The console hangs in `vdecClose` | `vdecEndSequence` completes on a callback and not on return, and `vdecClose` was called before that callback arrived | Wait for the callback with a bound, and skip the close if the decoder never says it finished | [`DECODE.md`](DECODE.md), "Four values no SDK header states" |
| A probe run reports five access units, no pictures and no error. In a live session, 468 submissions are refused in thirty seconds with the ring never full | The decoder's command queue is four deep and `vdecDecodeAu` is asynchronous. A busy answer was treated as a failure | Wait for a slot before submitting and retry a busy answer as back-pressure. Both waits are bounded | `source/media/rc_decode_vdec.c` |
| The console locks up immediately when the decoder is asked for ARGB32 | The picture slots were sized for YUV420. At 1280x720 the decoder wrote 3,686,400 bytes into a 3,133,440-byte slot | Size the slots for packed RGB, the widest format. The guard in the callback tests the size of the format being requested | `source/media/rc_decode_vdec.c` |
| 1,788 frames decode with zero errors and 960 reach the screen | One published picture slot and one picture taken per call. At 60 fps announcements arrive in bursts, and a picture announced while the previous was unconsumed replaced it | A ring of four picture buffers, drained in a loop of everything the decoder has finished | `source/media/rc_decode_vdec.c` |
| 489 submissions refused in thirty seconds at 720p60, against four units lost on the network | Eight access-unit slots is a 30 fps number. At 60 fps the ring hit its ceiling constantly, and every refusal is a frame the decoder never sees | Sixteen slots | `source/media/rc_decode_vdec.c` |
| 1,373 of 1,747 submissions come back busy and 1,225 pictures come out, about 41 fps against 60 | One SPE was given to the decoder. The queue is saturated, so waiting stops helping | Three SPEs decode | `source/media/rc_decode_vdec.c` |
| 431 pictures blit onto a black screen with every counter in the path reporting success | The picture ring's index was published without a barrier. PowerPC is weakly ordered, so the consuming thread can see the index before the picture data it refers to | `__lwsync()` before the index is published | `source/media/rc_decode_vdec.c` |
| Every picture of a 1080p stream is black with no error, at 30 fps as well, where the macroblock rate fits level 4.2 | `vdecQueryAttr` accepts level_idc 10 to 42 and no higher, and the level also bounds the decoded picture buffer. The console uses nine reference frames, which at 1080p need 73,440 macroblocks against 34,816 | None on this hardware. Stream at 720p, where nine frames fit | [`DECODE.md`](DECODE.md), "1080p" |
| Eight throttle steps become 79 keyframe requests and 16 keyframes in thirty seconds | The awaiting-keyframe flag was set on each CONNECTION_QUALITY step, which handed it to the check that repeats the request every 200 ms until a keyframe arrives | A throttle step does not set the flag | `source/connect/rc_connect.c` |
| At 720p60, 1,208 pictures of 1,779 decode with 489 errors while four units are lost on the network and one keyframe request goes out | Frames the port dropped before the decoder break the reference chain exactly as a lost packet does, and nothing asked for a keyframe | A frame dropped before the decoder arms the keyframe request too | `source/connect/rc_connect.c` |
| 1,777 pictures decode without an error and 649 are thrown away, 37 fps on screen from a 60 fps stream | The picture was dropped whenever the display was still busy with the previous flip | With decode and blit on their own thread, wait for the display up to `RC_BLIT_WAIT_MS`, then drop the picture whole. Still ask before converting | `source/connect/rc_connect.c` |
| After one failed scale, 1,058 decoded pictures are reported as display busy for the rest of the run | The flip status was reset when the display was asked, not when a flip was queued. A caller that then declined to flip left the status set for good | `rc_video_present_ready` only asks. The reset is done with the flip | `source/video/rc_video_ps3.c` |
| A run decoded entirely by the hardware decoder reports "decoded by none", and the offline probe opens a second decoder | The backend was read in the reporting block, which runs after `rc_decode_live_close()` has reset it | Record the backend at open | `source/connect/rc_connect.c` |
| 12 queue overruns and 31 keyframe requests across four openings of the in-session menu, with zero loss events | The menu panel was rebuilt every frame, on the thread that also drains the socket and feeds the decoder | Rasterise the menu when it changes. Only the blit happens every frame | `source/connect/rc_connect.c` |
| A 1,483 ms stall, 3,237 of 3,534 frames dropped for overrun, 299 keyframes requested and 2 fps on screen | Glyphs were rasterised whenever a character was wanted, on the decode thread, and measuring a run rasterised it as well | Every glyph is rasterised once at start-up, the overlay is prepared then too, and the toggle only decides whether to draw. Measuring reads advances from the atlas | [`DECODE.md`](DECODE.md), "What the working route needed" |
| The status screen silently draws nothing on a run that never streams, such as a pairing run | The overlay bitmap and font atlas were prepared only inside the stream setup | Prepare the overlay as soon as there is a display | `source/app/main.c` |
| Overlay text is painted over by the picture every frame | The PPE drew the text into the back buffer straight after the picture blit had been queued, so the RSX ran the picture afterwards | Draw into the overlay's own bitmap and copy it over the picture with a command issued after the blit | `source/video/rc_overlay.c` |
| The SPE pass costs 6,957 us a frame to copy a picture at 1:1, against 3,013 us to convert and scale | Bilinear was left on in the SPE pass while the RSX scaled. At 1:1 every output pixel lands on a source pixel with weight zero, so the interpolators return their input at full price | The SPE kernel skips interpolation at 1:1, and whoever scales owns the filter | [`DECODE.md`](DECODE.md), "The RSX scales it now" |
| Five SPEs convert a picture in 5,884 us where the PPE alone takes 11,869 us, so each SPE is 2.5 times slower per pixel. With scalar bilinear no stream frame converts at all | The SPE has no scalar unit: every scalar operation is a vector operation with the value extracted and reinserted. The scalar bilinear missed the 25 ms strip deadline | Convert and interpolate four pixels at a time, in vectors | `spu/rc_spu_yuv.c` |
| At 480p a 1.78:1 source is drawn 2.11:1 on a 16:9 display and 1.58:1 on a 4:3 one | The picture was fitted by pixel count and drew 720x404. A 720x480 buffer's pixels are not square | `fit_into_display` divides the source's aspect by the pixel aspect | [`DECODE.md`](DECODE.md), "Output modes" |
| `fontOpenFontset` returns 0x80540002 and no renderer is produced | The firmware's font library refuses through PSL1GHT's bindings. Fifteen combinations of interface revision, buffering policy, callback descriptors and modules returned the same code | Read the console's TrueType files from `/dev_flash/data/font` with FreeType | [`DECODE.md`](DECODE.md), "The console's own typeface" |

### Audio

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| Audio stutters throughout: 167,488 samples discarded in 251 trims, 11.6% of a run | The hardware lead was cut to four blocks and the ring trimmed to 20 ms. The ring depth is the jitter buffer, and a trim near its normal fluctuation discards what absorbs the bursts | Six blocks of lead, and the trim only as a runaway guard past 100 ms. A trim that fires regularly means the two clocks disagree | [`DECODE.md`](DECODE.md), "Still open" |
| Silent corruption of the audio block position (avoided, not observed) | PSL1GHT declares `audioPortConfig.readIndex` as a block index, and the console returns an address holding that index | The code tells the two apart at run time: an index is below the block count, an address is not | [`DECODE.md`](DECODE.md), "Audio" |
| Audio stutters whenever the backlog trim is active | The ring was clipped back to the threshold every frame | Trim down to half the ceiling, so a runaway is corrected once | `source/media/rc_audio_ps3.c` |

### Input and interface

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| Buttons act about once a second: 59 answered polls in sixty seconds and 118 connect and disconnect events | `ioPadGetData` fills `len` only when the pad has reported since the last call. Each empty read was treated as an absent controller, and a poll that reported no pad sent no periodic state packet | Presence comes from `info.status` alone. The last good reading is held and re-sent while the pad has nothing new | [`DECODE.md`](DECODE.md), "Two faults on the way, and the first was not in the code" |
| Every trigger arrives fully on or fully off, and everything else looks right | Pressure was not asked for, so the pressure fields read zero and the digital fallback took over | `ioPadSetPortSetting(port, PAD_SETTINGS_PRESS_ON)` on each connect. A shoulder level that is neither off nor fully on is the only evidence it was granted | [`DECODE.md`](DECODE.md), "The shoulders are analog" |
| `oskLoadAsync` refuses with 0x8002B504 whatever the other parameters | It is a parameter error, and here it meant the memory container was too small. Five parameter shapes against a one-megabyte container were refused identically | Container size is the outer loop of the load sweep, from eight megabytes down to one | [`DECODE.md`](DECODE.md), "What the OSK cost, and what it taught" |
| The keyboard reports loaded and done, and the unloaded event never arrives | The dialog was torn down from inside its own event callback, which asks the library to re-enter itself | The callback only records events and sets flags. Collection and teardown happen in the pump loop | `source/input/rc_osk_ps3.c` |
| A dialog the user accepted is reported as cancelled | One flag covered both a refused `oskGetInputText` and a result other than OK | Report the two apart. When the read refuses and the unload's return parameter holds a result, that one is used | [`DECODE.md`](DECODE.md), "What the OSK cost, and what it taught" |
| The keyboard's done handler runs twice | The sysutil callback was registered twice, through the plain wrapper and the Ex form, and every event arrived on both | One registration. PSL1GHT's plain wrapper adapts the pointer correctly | `source/input/rc_osk_ps3.c` |
| In the shell a button nobody touched fires, and a held direction restarts its repeat delay | A failed `rc_pad_read` was treated as all buttons up, so the next good read looked like fresh presses | Keep the last known state when a read fails | `source/ui/rc_shell.c` |
| Circle out of the settings screen arrives at the home screen as a fresh Circle | The press that left a sub-screen was still held when the parent screen read the pad | `forget_held` on returning from a sub-screen | `source/ui/rc_shell.c` |
| A console's card goes blank until the next refresh | One dropped discovery reply. An empty scan was taken to mean the console had gone | An empty scan is not news. Only what did answer is taken | `source/ui/rc_shell.c` |
| Choosing the second console streams from the first | `rc_connect` reads the selection from the file, and the choice had not been written when it connected | Write the selection down before connecting | `source/ui/rc_shell.c` |
| At 720x480 the shell's right-hand margin is 133 pixels off the side of the picture | The x axis was scaled by the height ratio, which suits a panel that keeps its shape and not a layout that fills the screen | The shell scales both axes | `source/ui/rc_shell.c` |
| A 22-pixel rounded corner is drawn as a chamfer of the wrong radius, stepped against the straight edges | The integer square root was seeded at 1<<15, which answers sqrt(2v) and saturates at 510 | The seed must be a power of four | `source/ui/rc_shell.c` |
| The selected card appears as a second copy, offset from the one underneath | The screen width was set to the sprite's width to make clipping right, so every layout measurement scaled against a screen four times too narrow | Clip bounds (`s_clip_w`) are kept apart from the screen size the layout scales by | `source/ui/rc_shell.c` |
| The selected console's name sits over the settings screen | The selected card's sprite was not cleared on leaving the card row, and a screen without one went on compositing it | The sprite is dropped with the screen that made it | `source/ui/rc_shell.c` |
| The card underneath shows through the selected card, the plus sign appears twice, and the glow hugs an edge eighteen pixels from the visible one | Shapes drawn into the sprite reported their ink to the cached layer's bounds, so the sprite composited its text and nothing else | A shape reports to the buffer it is drawing into, and the bounds check covers the sprite as well as the layer | `source/ui/rc_shell.c` |
| Each glyph carries a dark box the width of its antialiasing | The blend forced alpha to 255, and the shapes also draw into a transparent layer | Compute the alpha | `source/ui/rc_shell.c` |
| A glow has square corners on the side facing the other card and none on the outside | It was drawn without reporting its bounds, and the composite reads only the recorded bounds | Every pixel drawn must be inside the bounds its drawer reported. `layer_verify` checks the first rebuilds | `source/ui/rc_shell.c` |
| The previous screen's glow shows faintly through the next one | Only the rows and columns the previous build recorded ink on were cleared, which is sound only while every write is inside its recorded bounds | Clear the layer in full on a rebuild | `source/ui/rc_shell.c` |
| The glow shows on a television as four bands | It was drawn as four concentric rounded rectangles at a falling alpha | One continuous falloff from the distance function | `source/ui/rc_shell.c` |
| Double-vision text on the selected card, and an outline that does not line up with its glow | The card was translucent, so the unselected card in the cached layer, eighteen pixels lower, showed through it | The moving card is opaque, and the layer is not composited in the strip the two do not share | `source/ui/rc_shell.c` |
| The glow costs 43,227 us where it cost 9,045 us | A glow's alpha changes with every pixel. Sent through the table-driven span blend, the table was rebuilt about two hundred thousand times a frame | Varying alpha keeps the per-pixel multiplies | `source/ui/rc_shell.c` |
| The shell background costs 85,342 us a frame | A divide and an unpredictable branch per pixel per ribbon | Index a table with the signed offset, so the inner loop has no divide and no branch | `source/ui/rc_wave.c` |
| A seam where two white things meet | Premultiplying with a shift by 8 loses a level and turns white into 254 grey | Divide by 255 | `source/video/rc_overlay.c` |

### Build and packaging

| Symptom | Cause | Fix or check | See |
|---|---|---|---|
| The program dies before its first instruction and produces no output at all | `sprxlinker` was left out, so every call through a PRX import stub is unresolved | Strip, then `sprxlinker`, in that order, before the self tool. The rule refuses to run without it | [`SETUP.md`](SETUP.md), section 6 |
| ps3load reports "done." and the program never starts | A raw ELF, or a fake SELF made by `fself`, was sent. The listener writes whatever it receives to `/dev_hdd0/tmp/ps3load.self` and launches that | Send the `.self` that `make_self` produced. The build id in the console's log shows a stale binary | [`SETUP.md`](SETUP.md), section 7 |
| A build that failed is uploaded, installs and runs the old binary | "No rule to make target" does not contain the word "error", so a grep for that word passes, and make leaves the previous package in place. A source directory missing from `vpath` produces exactly this | A build's success is its exit status. `tools/ship.sh` also checks that the package's version carries the build just made | [`DECODE.md`](DECODE.md), "Two faults on the way, and the first was not in the code" |
| `tools/ship.sh` refuses to upload a CI build and blames a stale package | The build-id pattern needed a quote straight after the digits, so an id with an origin suffix, such as `b35ci`, matched nothing | The pattern allows `[a-z]*` after the digits. The suffix is not part of the comparison | `tools/ship.sh` |
| A package installs, refuses to launch, and blocks every later install until the title is deleted by hand | The build counter climbed past 9999, the ceiling of the NN.NN version field | A release takes its version from `RELEASE_TAG` and not from the counter | `Makefile` |
| A changed SPE kernel ships under the previous build's id | The SPU sources were not among the prerequisites that regenerate the build id | They are prerequisites of `rc_build_id.h` | `Makefile` |
| A package ships with the previous build's PARAM.SFO metadata | The Makefile was not a prerequisite of the package, so a change to how PARAM.SFO is written left it up to date | The Makefile is a prerequisite of the `.pkg` | `Makefile` |
| `make` builds one generated file and stops, with no error | make takes the first explicit target as its default goal, and a generated-file rule came first | `.DEFAULT_GOAL` is pinned | `Makefile` |
| A target is declared at the filesystem root, as `/ICON0.PNG` | An immediate assignment (`:=`) expanded `$(BUILD)` before it was defined | Use a deferred assignment (`=`) for anything that names `$(BUILD)` before its definition | `Makefile` |
| gcc reports "no input files", naming neither a variable nor a rule, and only after `make clean` | A variable used in a prerequisite list was defined below the rule. Make expands prerequisites when it reads the file, so the list was empty | Define the variable above the rule that uses it | `Makefile` |
| "expected '=', ',', ';', 'asm' or '__attribute__' before 'asm'", pointing into the SDK's `ppu-lv2.h` | `-std=c99`. PSL1GHT's syscall wrappers use `asm` register variables, and in strict ISO mode `asm` is not a keyword | `-std=gnu99` for anything that includes a PSL1GHT header | [`SETUP.md`](SETUP.md), section 3 |
| "declared inside parameter list will not be visible outside of this definition", fatal under `-Werror` | PSL1GHT's `<sys/socket.h>` declares `sysNetSelect` taking a `struct timeval *` without having pulled that struct in | `-include sys/time.h` for the objects that reach a socket header | `Makefile` |
| The link fails on `sysModuleLoad` | `-lnet` without `-lsysmodule`. `netInitialize()` calls `sysModuleLoad` | Link the two together | `Makefile` |
| Building openh264, the error names `vsnprintf` and suggests `vsprintf`, and force-including `<stdio.h>` changes nothing | `-std=c++11` defines `__STRICT_ANSI__`, under which newlib hides the declaration | `-std=gnu++11` | [`DECODE.md`](DECODE.md), "It links, too" |
| openh264 fails to compile on a missing `<sys/sysctl.h>` | Its include guard covers Linux, Android, Emscripten and Fuchsia, so a bare newlib target falls through to the BSD path | `tools/shim` supplies the header and a call that always fails, and openh264's own fallback then reports one processor | `tools/shim/sys/sysctl.h` |

## Order of work

Nothing in 1–4 needs a PS3.

1. ~~Parse SPS/PPS from an existing capture.~~ **Done.** See above. Settled the decoder route.
2. ~~Bitstream reader and SPS/PPS/slice-header parser.~~ **Done.** `source/media/rc_h264_bits.[ch]` and
   `rc_h264_params.[ch]`.
3. ~~Annex-B splitter and slice-boundary extraction.~~ **Done.** `source/media/rc_h264_annexb.[ch]`: a
   zero-copy NAL iterator and an access-unit tracker that answers where each picture begins from the
   slice headers, not from the framing layer's frame index. Steps 2 and 3 together are 142 checks in
   `tests/h264_test.c`, no console needed: `make -C ports/ripcord-ps3/tests`.
4. ~~`rc_platform_ps3.c` and a PSL1GHT skeleton that links and prints a timestamp.~~ **Done: it ran on a
   console on 2026-09-11 and every check passed.** The time base measured 79,800,986 Hz against an
   expected 79,800,000; `sysUsleep` is microseconds; `rc_time_ms` is monotonic; the CSPRNG is live and
   tolerates an unaligned destination. It took five hardware runs and four of them produced no output:
   read [`SETUP.md`](SETUP.md) §6 before packaging anything else for this console.
5. ~~Choose the decoder base on the evidence from 1.~~ **Done: openh264.** CABAC decided it; `DECODE.md`
   §1.
6. ~~SPU bring-up: one SPE running a trivial DMA job, measured.~~ **Done, on hardware 2026-09-11.**
   `spu/rc_spu_probe.c` and `source/spu/rc_spu.c`. Dispatch costs **~60 µs** (best of ten, spread 60–70)
   and DMA is not the constraint; `DECODE.md` §3 has the numbers and the method. It took five console
   round trips: see "What lv2 does with SPU thread arguments" above.
7. **Decoder proper**, stage by stage, against the same vectors. **Started, and the base is proven.**
   openh264 builds for the PPE, links, and on 2026-09-12 decoded eight frames of this project's own
   capture on the console **pixel-identical to a reference decode** (`DECODE.md` §1).
   `tools/build-openh264.sh` fetches and hash-verifies it and does not vendor it. What remained then was
   throughput. (Superseded: see `DECODE.md` §6.)
