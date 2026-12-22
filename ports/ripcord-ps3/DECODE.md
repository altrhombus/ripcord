# The decode path

`ports/libripcord/` carries the protocol, transport and crypto, and `rc_platform.h` asks for four functions.
This document covers the part of the port that is not shared: video decode first, then the later work
recorded here (audio, input, scaling, output modes, pairing, the shell).

> **This document's founding premise was wrong, and hardware said so on 2026-09-14.** It assumed the PS3
> exposes no H.264 decoder of its own, marked `[X]` because it came from general knowledge of the platform
> rather than from the console. It does: **cellVdec**, reached through PSL1GHT's `codec/vdec.h` and
> `libvdec.a`, decoding on the SPEs. It is now the port's decoder, with openh264 kept as the fallback.
> See "6. The console's own decoder" at the foot of this document for what it took to get there and what
> it cost. Everything between here and there is still worth reading — openh264 on the PPE is a working
> decoder, it is what proved the rest of the pipeline, and it is what the fallback path still uses — but
> read it knowing the premise did not survive.

The decoder was first taken to be ours to write, and two questions decided its cost: what licence it can be
built from, and what the console sends.

---

## 1. Licensing

Ripcord is Apache-2.0 and its ports hold a permissive-only line: mbedtls (Apache-2.0), Opus (BSD-3-Clause).

### FFmpeg — recommended against

`libavcodec`'s H.264 decoder is LGPL-2.1-or-later.

- The FSF treats Apache-2.0 and LGPL-2.1 as incompatible. Apache-2.0 is compatible with LGPL-3.0, but "or
  later" is the downstream recipient's election, not ours.
- The LGPL relink provision does not fit the target. PS3 homebrew is a statically linked `.self`/`.elf`, so
  satisfying it means shipping object files and a link script with every release.

### openh264 — the realistic base

Cisco's openh264 is BSD-2-Clause, which is Apache-2.0-compatible without qualification.

- Its decoder covers Baseline, Main and High.
- It is C++ with x86 and ARM SIMD back-ends. Neither helps on the SPU.
- Patents are a separate question from licence, and not one this project assesses. Cisco's royalty coverage
  applies to its own published binary module; this port builds openh264 from source.

### From scratch — possible, and §2 decides the cost

Fully Apache-2.0. Constrained Baseline (CAVLC, I- and P-slices, no CABAC, no 8×8 transform) is tractable.
High profile (CABAC, 8×8 transform, possibly B-slices) is a different order of work: CABAC alone is
substantial, and it resists parallelism (§3).

### A note on the independence rule, so it is not over-applied

`CONTRIBUTING.md` forbids reading another implementation of these protocols for implementation detail. That
rule is about Remote Play. H.264 is ITU-T H.264 / ISO-IEC 14496-10, a published standard, and reading the
specification or a BSD reference decoder is not covered by it.

**Recommendation, now that §2 is answered: openh264.**

CABAC settles it: an arithmetic decoder and its context modelling must be bit-exact or the stream
desynchronises silently. The plan at this point was to keep openh264's Main, progressive, I and P CABAC path
and rewrite the inner loops for the SPU's 128-bit SIMD. (Superseded: see §6. openh264 is built unmodified
and is the fallback.)

### Does it build for the PPU? — **tested, 2026-09-12**

Checked against ps3dev's GCC 7.2.0 for `powerpc64-ps3-elf`:

| | |
|---|---|
| `codec/decoder/core` | **20 of 20 files compile.** No warnings, no modifications, big-endian PowerPC64 objects |
| `codec/common` | 13 of 16 |
| Licence | Two clauses, no endorsement clause — **BSD-2-Clause**, as claimed |

The three failures:

- `WelsThread.cpp`, `WelsThreadLib.cpp`: openh264's threading. PSL1GHT's pthreads are partial
  (`pte_handle_t` has no int constructor) and `sys/sysctl.h`, from which the core count is read, does not
  exist. The port does not use openh264's thread pool.
- `crt_util_safe_x.cpp`: `vsnprintf` not declared. "It links, too" has the cause.

### Endianness — **settled, and it is fine**

openh264 is developed on little-endian x86 and ARM and its decoder core has no endianness handling: no
`bswap`, no `BYTE_ORDER`. The PPE is big-endian.

Settled by a differential decode on 2026-09-12. The project's own capture (2,475 NAL units, 2,451 P-slices,
22 IDRs) was decoded twice from the same unmodified source, on the pure-C path both times:

| | |
|---|---|
| little-endian | native x86-64, 1,214 frames, 419,558,400 bytes |
| big-endian | `powerpc64-linux-gnu`, statically linked, run under `qemu-ppc64`, 1,214 frames, same size |
| result | **identical SHA-256**, `<redacted>`, byte for byte across 400 MB |

The property is structural. The bitstream cache is filled a byte at a time and composed MSB-first:

```c
uiCache32Bit |= (((pBuf[2] << 8) | pBuf[3]) << (32 - uiRemainBits));
```

No pointer is cast to a wider type to read the stream. The pointer casts that do exist, 81 in `mv_pred.cpp`
and 39 in `deblocking.cpp`, are bulk uniform writes (`val * 0x01010101UL`) and zeroing, where every byte is
equal.

`qemu-ppc64` is a proxy for byte order only. It is not the PPE, GCC 7.2, newlib or 256 MB of XDR; the
console run below covers those.

### It links, too — `tools/build-openh264.sh`

`tools/build-openh264.sh` follows `ports/libripcord/tools/build-mbedtls.sh`: the source is fetched from a
pinned, hash-verified release (2.6.0) at build time into a gitignored directory, never vendored.

It produces `libopenh264dec.a` for the PPE. A program that creates, initializes and destroys an
`ISVCDecoder` through the real API links to a 2.6 MB big-endian PowerPC64 executable with no undefined
symbols.

Three things were needed, and none is a patch to openh264:

- **`-std=gnu++11`, not `-std=c++11`.** Strict ISO mode defines `__STRICT_ANSI__`, under which newlib hides
  `vsnprintf`; openh264 calls it on every platform while including `<stdio.h>` only on the Windows paths.
  The error names `vsnprintf` and suggests `vsprintf`, which reads like a missing include and is not one.
- **`<sys/sysctl.h>` supplied by `tools/shim`.** openh264 asks the OS for a logical processor count, and a
  bare newlib target matches none of its guarded platforms. The shim declares the call and the build
  supplies one that always fails, so openh264's own error path sets `ProcessorCount = 1`.
- **PSL1GHT's `libpthread`** carries the mutexes, condition variables and semaphores underneath.

One file is excluded: `WelsThread.cpp`, whose `CWelsThread` constructs a `pte_handle_t` from an int, which
PSL1GHT's pthreads-embedded does not offer. Nothing the decoder needs refers to it.

openh264 stays unmodified on purpose: a shim on the include path costs nothing when the dependency moves,
and a patch has to be carried and rebased.

### It decodes on the console — **2026-09-12**

The capture was copied to `/dev_hdd0/`. The bring-up program split it with this port's own
`rc_h264_annexb`, fed each NAL to `ISVCDecoder`, and hashed the first eight output frames with FNV-1a over
the logical pixels, ignoring stride padding so the numbers compare with a plain reference file.

```
dec:   2096837 bytes, 45 NALs fed, 8 frames out, 640x360
       frame   0  0x<redacted>
       frame   1  0x<redacted>
       ...
```

All eight match the little-endian reference decode. That covers the PPE, GCC 7.2's code generation, newlib
and the console's memory, which qemu could not.

45 NAL units for 8 frames is expected: the stream opens with SPS, PPS and a 22-slice IDR.

### How fast is the PPE alone? — **far faster than this document assumed**

300 frames decoded on the console, timing only `DecodeFrameNoDelay`. File reading, NAL splitting and
hashing are outside the measured region.

```
PPE alone: 300 frames in 1687 ms, 5624 us/frame, 177.8 fps   (640x360)
```

That is openh264's pure-C path on one PPE core, with no SIMD and no SPE. 720p is four times the pixels
(921,600 against 230,400):

| | |
|---|---|
| extrapolated 720p | **22.5 ms/frame, ~44 fps** |
| against a 60 fps frame period (16.7 ms) | 1.3x over |
| against §4's ~8 ms decode target | 2.8x over |
| against a 30 fps frame period (33.3 ms) | **68% of budget** |

Reasons not to over-read a 4x pixel scaling:

1. CABAC tracks bitrate, not pixels. The capture is 2.8–7.8 Mbps and a 720p stream would carry more.
2. Decode is not the whole frame. The client also runs network, Takion, crypto, reassembly, Annex-B
   splitting, colour conversion and present on the same PPE.
3. This is decode from memory with no deadline, no jitter buffer and nothing competing.
4. It is one stream at one resolution: 640x360.

The figure is a scalar floor. openh264's `build/arch.mk` has no PowerPC branch (it dispatches on x86, arm,
arm64, mips and loongarch), so the PPE's AltiVec/VMX unit is unused. That made vectorising the PPE's hot
loops with VMX a cheaper next experiment than moving them to SPEs. (Superseded: see §6.)

### The little-endian reference output is now ground truth

The same host run produced a reference decode of the whole capture: 1,214 frames of 640x360 planar YUV.
Any later decoder can be compared against it frame by frame with `sha256sum`, without a console. It lives
in the captures folder with the capture that produced it.

Using ffmpeg as a development tool to decode a dump on a workstation is fine. The licence constraint is on
what gets linked into a shipped client.

---

## 2. What the console actually sends — **answered**

Measured by parsing the parameter sets out of two decrypted Annex-B dumps that the 3DS port's `dumpvideo=1`
wrote (1,214 and 941 pictures). Both agree exactly; one SPS and one PPS serve each whole session. Recorded
in `docs/protocol/ps5-av-stream.md` as **[W]**.

| Field | Value | What it costs us |
|---|---|---|
| `profile_idc` | **77 — Main** | No 8×8 transform, no scaling matrices. Those are High-only |
| `entropy_coding_mode_flag` | **1 — CABAC** | The expensive half. This is the answer that decides §1 |
| `frame_mbs_only_flag` | **1 — progressive** | No field coding, no MBAFF |
| Slice types | **I and P only** | No B-slices: no reordering, no bipredictive MC, no DPB reorder |
| `num_slice_groups_minus1` | 0 | One slice group; no FMO/ASO |
| `chroma_format_idc` | 1 — 4:2:0 | |
| `level_idc` | 31, at 640×368 | 720p60 exceeds Level 3.1's MB rate, so the console must raise it **[X]** |
| Slices per picture | min 1, **mean 2.0–2.3**, max 22 | The max is the IDR. Ordinary P-pictures carry one or two |

The target is Main profile, progressive, I- and P-slices only, CABAC, no 8×8 transform, one slice group,
4:2:0.

Both dumps are 640×368, so slices per picture at 720p is not measured `[X]` by them, and the level differs
at higher resolutions, which affects DPB sizing. (Superseded for 720p: §6 measures the slice count in "The
bitrate ceiling is a slice count" and the declared level in "1080p".)

## 3. Where the parallelism is, and where it is not

> **Read §1's throughput measurement first.** This section was written before anything ran on a console
> and assumes the PPE cannot decode 720p, so the whole design hangs off moving work to SPEs. The measured
> figure — 177.8 fps at 640x360, extrapolating to ~44 fps at 720p, scalar, no SPEs, no SIMD — does not
> support that premise as stated. The allocation below is still the right shape if SPEs turn out to be
> needed; it is no longer established that they are. What follows is kept as written, with that caveat
> attached, rather than rewritten to match one measurement.

Cell for homebrew: one PPE (in-order PowerPC, 2-way SMT, 3.2 GHz) and six usable SPEs, each with 256 KB of
local store, 128-bit SIMD, no cache, explicit DMA.

The 256 KB is the binding constraint. A 720p luma plane is ~921 KB, so an SPE never holds a frame: it works
in macroblock-row stripes with double-buffered DMA in and out.

Entropy decode is the serial stage. CABAC is context-adaptive and bit-serial: it cannot be SIMD'd and
cannot be split within a slice, and its cost tracks bitrate, not pixel count. Everything downstream
(prediction, inverse transform, motion compensation, deblocking) is parallel over macroblocks with known
dependencies. The first split:

```
PPE     network, Takion, crypto, reassembly, Annex-B split, job dispatch
SPE 0   entropy decode  -> per-MB syntax elements into a work queue
SPE 1-4 macroblock reconstruction: intra/inter prediction, inverse transform, MC
SPE 5   deblocking (wavefront over MB edges) + DMA out to RSX-visible memory
RSX     YUV -> RGB, scale, present
```

§2 measured the lever. Ordinary P-pictures carry one or two slices, and the 21-slice maximum is the rare
IDR, so slice-parallel entropy decode relieves the steady state by about 2×, not 6×, at 640×368. Whether
720p multiplies it is unmeasured **[X]**.

The observed stream is 2.8–7.8 Mbps, which is low, while reconstruction and deblocking track pixels. So the
likely bottleneck at 720p60 is the per-pixel half, and the allocation leans that way:

```
PPE      network, Takion, crypto, reassembly, Annex-B split, job dispatch
SPE 0-1  CABAC, one slice each where a picture has two
SPE 2-4  macroblock reconstruction: intra/inter prediction, inverse transform, MC
SPE 5    deblocking (wavefront over MB edges) + DMA out to RSX-visible memory
RSX      YUV -> RGB, scale, present
```

Frame-level pipelining (entropy for picture N+1 while reconstructing N) would hide the serial stage, and is
available because there are no B-slices. It costs one frame of latency (16.7 ms), so it is a fallback.

### What a job costs — **measured on hardware, 2026-09-11**

One SPE, one thread group, one job, synchronous:

```
best of 10 runs each; spread is the worst case beside it
empty job      60 us  (worst 70 us)   <- thread group start, SPE startup, completion signal
256 KB copied  80 us  (worst 127 us)
DMA alone      20 us, ~24 GB/s both ways, single-buffered  (a difference of two measurements)
```

Dispatch costs ~60 µs, 0.4% of a 16.7 ms frame period. A job must be worth at least a few hundred
microseconds for the overhead to disappear: a macroblock-row stripe is, a single macroblock is not. The
60–70 µs spread means the cost is stable enough to budget against.

Method: each measurement is repeated ten times and the minimum kept. A first version of this section cited
single samples (65 µs and 9,967 MB/s); a second run of the same binary gave 89 µs and 39,741 MB/s, which is
not credible for one SPE.

The DMA figure is the difference of two noisy times and should be read as an order, not a throughput. A
720p NV12 frame is ~1.4 MB, so a whole frame in and back out is a few hundred microseconds against an 8 ms
budget, from a probe that is single-buffered and therefore a floor. DMA bandwidth is not the constraint;
local store size and the serial entropy stage are.

**[X] All of this is one SPE.** Whether six run at anything like six times the aggregate is unmeasured, and
the EIB and memory controller are shared.

---

## 4. Budget

**Latency.** At 60 fps the frame period is 16.7 ms. Decode should land under ~8 ms to leave room for the
jitter buffer the client already maintains, colour conversion and presentation.

**Throughput `[X — estimate, not measured]`.** The yardstick is that the PS3 decoded Blu-ray 1080p24
routinely, on fewer SPEs than homebrew can use:

| Target | Pixel rate | vs Blu-ray 1080p24 (~50 Mpixel/s) | Read |
|---|---|---|---|
| 540p60 | ~31 Mpixel/s | 0.6× | Comfortable |
| 720p60 | ~55 Mpixel/s | 1.1× | **The sensible target** |
| 1080p60 | ~124 Mpixel/s | 2.5× | Likely out of reach at low latency |

`AdaptiveBandwidthController` already steps 1080p → 720p → 540p and then halves frame rate, so the port
negotiates and lets the ladder settle where the hardware lands.

Low-latency encoding helps: short GOPs and few or no B-frames remove reordering delay.

---

## 5. Order of work

Nothing in 1–4 needs a PS3.

1. ~~**Parse SPS/PPS from an existing capture.**~~ **Done.** §2, and it decided §1.
2. ~~**Bitstream reader + SPS/PPS/slice-header parser.**~~ **Done.** `rc_h264_bits` reads RBSP with
   emulation prevention handled in place, without copying the slice. `rc_h264_params` parses both parameter
   sets and the slice header as far as `redundant_pic_cnt`, which is what sec 7.4.1.2.4 needs to find
   picture boundaries.
3. ~~**Annex-B splitter and slice-boundary extraction.**~~ **Done.** `rc_h264_annexb` yields NAL units as
   pointers into the caller's buffer, and an access-unit tracker absorbs the parameter sets and reports
   where each picture begins. 142 host checks across steps 2 and 3.
4. ~~**`rc_platform_ps3.c` and a PSL1GHT skeleton.**~~ **Done, on hardware.** The seam measures the time
   base and does not trust the constant: the console answered 79,800,986 Hz against 79,800,000 expected.
5. ~~**Choose the decoder base** on the evidence from 1.~~ **Done: openh264**, §1.
6. ~~**SPU bring-up**: one SPE running a trivial DMA job, measured.~~ **Done, on hardware.** See §3. This
   step first recorded ~65 µs a dispatch and ~10 GB/s of DMA. (Superseded: see "What a job costs".)
7. **Decoder proper**, stage by stage, against the same vectors. openh264 builds for the PPU and decodes
   this project's own capture bit-exactly, and the 1,214-frame little-endian decode is the reference.
   (Superseded: see §6. cellVdec is the decoder.)

Still unmeasured are the two things §3 marks `[X]`: whether slice parallelism scales at 720p, and whether
six SPEs aggregate.

---

## 6. The console's own decoder — **cellVdec, 2026-09-14**

PSL1GHT exposes `codec/vdec.h` and `libvdec.a`, and `SYSMODULE_VDEC_H264` loads. The decoder runs on the
SPEs.

It is the live decoder, with openh264 the fallback, behind the seam in `rc_decode_probe.h`. The choice is
made at open and logged, never inferred from the frame rate.

### What it is worth

Measured on the Forza Horizon 5 start screen at 1280x720, thirty seconds each:

| | openh264 (PPE) | cellVdec (SPE) |
|---|---|---|
| pictures decoded | 124 of 843 | **887 of 889** |
| decode errors | 711 | **0** |
| on screen | 4 fps | **29 fps** |
| worst decode run | 121 ms | **6 ms** |
| frame queue depth | 8 of 8, 27 dropped | **1 of 8, 0 dropped** |
| units lost | 157 | **6** |
| decode + blit | 25,839 us | **5,155 us** of a 33,333 us budget |

The whole path costs 15% of a 30 fps frame budget. openh264 did not fit inside it.

### Four values no SDK header states

Each was derived on hardware, by a sweep or a measurement.

1. **`vdecType.profile_level` is H.264's `level_idc`.** Swept 0..255; the console accepts exactly
   `10 11 12 13 20 21 22 30 31 32 40 41 42`.
2. **The callback needs a 32-bit `{entry, toc}` descriptor**, not GCC's 64-bit ELFv1 OPD. `libvdec.a`'s
   own PRX stubs show the shape (`lwz r0,0(r12)` / `lwz r2,4(r12)`); PSL1GHT supplies `__build_opd32`.
   Given the 64-bit one the decoder branches to a null entry and never calls back.
3. **Every buffer the decoder writes into must be 128-byte aligned.** Otherwise the last bytes of each row
   are corrupted: an 8-pixel strip down the right edge that no counter in the pipeline sees.
4. **`vdecEndSequence` completes on a callback, not on return.** Calling `vdecClose` before `SEQDONE`
   arrives hangs the console.

Output planes are packed at the **display** size, `Y` then `U` then `V`, stride equal to width. The
reported `picture_size` is larger (`640x368x1.5` for a 640x360 picture) and is a buffer requirement, not a
description of the layout.

### How it was validated, and the one that mattered

The decoder was checked against openh264 on the same capture, plane by plane, before it drew anything:
`Y`, `U` and `V` bit-identical. ffmpeg on the development machine then produced the same luma hash.

That did not prevent the last bug. The capture is level 3.1 and the live stream is level 4.0. The decoder
was opened at level 31 as "the level for 720p", but H.264 levels constrain bitrate and frame rate as well
as picture size, so a resolution cannot pick one. Opened below what the stream needs, the decoder accepted
every access unit, returned success from every call, reported zero errors, and produced 889 uniformly
black pictures.

It now opens at 42, the highest the console accepts (a decoder opened high decodes anything below it), and
logs the level it chose beside the level the stream declares.

### Audio — **working, 2026-09-14**

48 kHz stereo Opus in 10 ms frames, decoded by libopus on the PPE and played through PSL1GHT's audio port.
`tools/build-opus.sh` builds it on the same terms as openh264: pinned, hash-verified, fetched at build
time, never vendored. It is BSD-3-Clause.

First run on hardware: 2,999 frames decoded, 0 errors, 5,615 blocks to the hardware, 1 silence block (the
first, before the ring had filled) and no ring overflows. 5,615 × 256 samples over thirty seconds is
47.9 kHz.

Opus emits 480 samples per channel and the port takes fixed blocks of 256, one every 5.33 ms, while frames
arrive when packets do. One ring bridges both mismatches.

**There is no audio thread.** Opus is about 1% of a frame's work and the port's block ring holds 42 ms, so
frames are decoded in the demuxer callback and the blocks are topped up from the receive loop. Three
console lockups in this port have come from threads added casually.

**One value the SDK gets wrong in its own header.** PSL1GHT declares `audioPortConfig.readIndex` as "index
of currently read block"; the syscall it wraps returns an **address** holding that index. The code
discriminates at runtime: a block index is below `numBlocks`, an address is not.

### 1080p — **tested, and the answer is no**

Throughput is not the limit: 1080p30 is 244,800 macroblocks a second against level 4.2's ceiling of
522,240. Three things stood between the port and the real answer:

1. **The console would not grant 1080p at all** until the launch spec's `bwKbpsSent` was raised. It had
   been 8,000 kbps, the pairing record's default. It is a claim the console sizes the stream against, as
   the declared rtt and mtu are. At 30,000 the request was granted.
2. **The demuxer refused every 1080p frame**, silently. `FEC_MAX_TOTAL_UNITS` bounds what the Reed-Solomon
   module can recover, and it was also being used as the number of unit slots a frame may occupy. Those
   coincided at 640x360 and 1280x720 (about 21 slots) and diverge at 1080p, which needs well over a
   hundred. See `STREAM_DEMUX_MAX_UNITS_PER_FRAME`.
3. **The stream declares level 5.0 and cellVdec offers at most 4.2.** `vdecQueryAttr` accepts
   `10 11 12 13 20 21 22 30 31 32 40 41 42` and nothing above.

The third is the wall, and the reason is the decoded picture buffer. The console encodes with **nine
reference frames**. At 720p that is 32,400 macroblocks of DPB, inside level 4.0's 32,768, which is why the
720p stream declares 4.0 and decodes. At 1080p the same nine frames need 73,440 against 4.2's 34,816.

Lowering the declared level in the SPS was tried and produced black pictures. That clamp is kept, guarded:
it fires only when the stream's own `max_num_ref_frames` fits the target level's DPB at the stream's own
resolution, so at 1080p against this console it does nothing.

**1280x720 is this port's ceiling**, and it is a hardware limit. (The 29 fps first recorded with it is
superseded: see "720p60".) It would move only if the console could be asked for fewer reference frames, and
no field we have identified does that.

### The bitrate ceiling is a slice count — **measured, 2026-09-14**

The console slices each picture so that every network unit decodes independently. Slice count therefore
follows units per frame, which follows the bandwidth declared in the launch spec (`bwKbpsSent`). cellVdec
has a limit on slices per picture that it neither advertises nor reports.

| declared `bwKbpsSent` | slices per 720p picture | delivered | result |
|---|---|---|---|
| 8,000 | ~21 | 5.5 Mbps | 873 of 875 pictures, 29 fps |
| **15,000** | **65** | **9 Mbps** | **845 of 891 pictures, 28 fps** |
| 30,000 | 136 | 15 Mbps | every picture black, **no error reported** |

128 is the obvious candidate for the limit, but only 65 and 136 have been measured, so the port warns
between them.

Past the limit every layer reports success. The access units are correct (a 96-unit frame assembles
byte-exact on the host, and there is a test for that), the parameters are the same profile 77, level 40 and
nine reference frames as the stream that decodes, and every picture is black.

Found on the way: the demuxer silently refused any frame needing more than 64 unit slots, which at 15 Mbps
is most of them.

#### There is an EARLIER ceiling, and it is the decoder rather than the slicing — **measured, b281**

Stepping 20,000 to 25,000 did not move the slice count: 68 a picture either way.

| | 20,000 (b276) | 25,000 (b281) |
|---|---|---|
| delivered | 11.7 Mbps | **14.0 Mbps** |
| largest access unit | 63,363 | 95,265 |
| **per decode call** | **106 us** | **996 us** |
| submissions that waited for a queue slot | — | **374** |
| frame queue, deepest of 8 | 2 | **8** |
| dropped for overrun | 0 | 4 |
| keyframes requested | 1 | **33** |
| slices a picture | 68 | 68 |
| on screen | 59 fps | 59 fps |

The per-call figure includes backpressure: the measurement wraps the feed call, and a feed that waits for
cellVdec's four-deep queue is counted as decoding. The decoder saturated, submissions blocked, the frame
queue filled behind them, and the encoder was asked for 33 keyframes in a minute. Frame rate stayed at 59
in both runs; what a viewer sees is the occasional recovery after a dropped frame.

So there are two ceilings:

- **~22-25,000 kbps: the decoder's throughput.** Degrades gracefully: queue pressure, keyframe requests,
  the odd overrun.
- **~30,000 kbps: the slice count.** Does not degrade at all: the decoder accepts everything, reports no
  error and produces black.

**20,000 remains the setting.** It delivers 11.7 Mbps with one keyframe request a minute and an empty
queue.

### CONNECTION_QUALITY — implemented, and **not shown to do anything**

The encoding is in `libripcord` and the policy that decides when to send is in this port, because slice
count is a cellVdec property, not a Halyard one. It is **off by default**; `connquality=1` in the pairing
record enables it.

Its effect is unproven:

- **b176** stepped the ask from 30,000 kbps to the 4,000 floor over 8 reports, and the video dropped from
  ~58 MB in thirty seconds to 8.9 MB.
- **b177** sent the same 8 reports to the same floor and the console sent the full 57.6 MB.

The likeliest explanation for b176 is the content: the test screen is animated and a quiet stretch
produces a low byte count on its own. So `targetBitrate`'s units remain `[X]`, and nothing here has
demonstrated the console acting on the message at all.

The lever that works is the launch spec's `bwKbpsSent`, set once before the stream starts (the two
sections above).

Requesting a keyframe on each throttle step was tried and removed: setting `g_awaiting_keyframe` hands it
to the loop that repeats the request every 200 ms until one arrives, which turned 8 steps into 79 IDR
requests.

### 720p60 — **working, 58 fps, 2026-09-15**

Level 4.2 bounds the decoded picture buffer, not the frame rate: nine reference frames at 720p need 32,400
macroblocks either way, and 720p60 is 216,000 macroblocks a second against a 522,240 ceiling. The console
grants it and declares level 40, so the cap this port applies is on size alone.

The limits that stood between that and 60 fps on the screen:

| build | limit | what it was |
|---|---|---|
| b182 | `RC_VDEC_AU_SLOTS` 8 | a 30 fps number; frames arrive twice as often |
| b182 | dropped frames never asked for a keyframe | the chain broke and stayed broken |
| b183 | `BUSY` treated as failure | it is back-pressure; the decoder's queue is 4 deep |
| b184 | `num_spus = 1` | one SPE decodes ~41 fps; a sixth sat idle |
| b186 | two picture buffers, one published slot | 1,777 decoded, 960 delivered |
| b187 | the blit dropped rather than waiting | 1,777 decoded, 1,128 shown |

On the last row: `on_picture` once refused to wait for the display because waiting blocked the thread
draining the socket (measured in b87). Decode and blit have had their own thread since b144. It waits now,
bounded at 25 ms, and the longest wait observed is 15 ms, one vsync.

**Result: 1,748 of 1,769 frames decoded, all 1,748 shown, 0 dropped at the display, 2 units lost, audio
clean.** 17 submissions were still refused after the 6 ms BUSY wait, about 1% of frames.

### The SPE colour pass is compute, not DMA — **measured, and it overturned the prediction**

```
last frame: 1,667 us waiting for the MFC, 16,444 us converting and scaling (summed over 4 SPEs)
```

The kernel uses one DMA tag and blocks on every transfer, roughly 270 blocking puts and 180 blocking gets
per SPE per frame, which suggests it is stalled on DMA. Waiting is 9% of it. The conversion is the cost, so
taking `ARGB32` from the decoder (accepted and filled, b179) is the optimisation and double buffering would
buy almost nothing.

The SPU decrementer does not run until it is written, so b182 and b183 reported zero for both halves.

### The decoder converts the colour; the SPEs only scale — **measured, 2026-09-15**

`vdecGetPicture` will produce `VDEC_PICFMT_ARGB32`, which removes the YUV-to-RGB pass from the SPEs.
Enabled with `decoderrgb=1` in the pairing record.

| | YUV420 in | ARGB32 in |
|---|---|---|
| SPE, converting and scaling | 16,444 us | **10,876 us** |
| SPE, waiting for the MFC | 1,667 us | 1,892 us |
| blit, wall clock | 5,091 us | **4,075 us** |
| decode + blit | 5,229 us | **4,207 us** |
| on screen | 58 fps | 58 fps |

What remains, 10,876 us, is the scaler alone, which was still scalar: one output pixel per iteration
through a 16.16 accumulator.

In the kernel, `convert_line` fills a 32-bit-per-pixel line buffer and `scale_line` maps it to the output,
so a packed-RGB row is DMA'd straight into that buffer. No swizzle is needed: `convert_line` writes
`0x00RRGGBB` and the decoder's ARGB32 is `0xAARRGGBB` in the same byte order, so the alpha lands in the
byte the display ignores.

`RC_VDEC_PICTURE_BYTES` was sized `1920*1088*3/2`, a YUV420 picture, and packed RGB is four bytes a pixel,
so the decoder wrote past the end of every slot and the console locked up. Buffers are now sized for the
widest format, and the bound takes the bytes-per-pixel of the format actually asked for.

### The decoder's colour is byte-exact, and the SPE split is 3/3 — **2026-09-15**

**Is the conversion right?** The capture's first pixel is `Y=24 U=133 V=125`. The SPE kernel's own BT.709
limited-range arithmetic gives `R=3 G=9 B=19`; a decoder leaving the input at full range would give
`24 24 24`. The decoder returns `ff 03 09 13`: alpha, then exactly those three values.

**Where do the SPEs go?** Three each. The converter held four while it converted and scaled; it only scales
now, so it gave one to the decoder, which had been refusing about a dozen submissions a run, all on the
large frames of a transition. A refusal breaks the reference chain, and that was the visible blockiness.

The run after the change: **1,753 pictures of 1,778 frames, zero decode errors, 58 fps, two IDR requests
and six lost units in thirty seconds.** Scaling on three SPEs costs 4,943 us a frame against 3,969 on four.

### The scaler, vectorised — **2026-09-15**

**The SPU has no scalar store.** Writing one 32-bit word to local store is a read-modify-write of the
entire 16-byte quadword, so `g_out[x] = g_line[idx]` cost a load, a rotate, an insert and a store per
pixel. Four pixels are now built in a register and stored as one quadword.

| | before | after |
|---|---|---|
| SPE scaling | 10,876 us | **4,386 us** |
| SPE wall clock | 4,943 us | **2,961 us** |
| blit | 4,079 us | **3,056 us** |
| decode + blit | 4,779 us | **3,128 us**, 9.4% of a 60 fps frame |
| on screen | 58 fps | **59 fps**, 1,781 of 1,785 frames, zero errors |

The gather is untouched: each output pixel picks a source at an index the accumulator computes, and the SPU
has no vector gather. The store dominated, and the scaling term fell 2.5x.

Waiting for the MFC was 9% of the SPE's time when double buffering was rejected (1,667 us against 16,444 us
of arithmetic). It is now 48% (4,007 us against 4,386), so double buffering is where the next win would be.

### Upscaling on the SPEs — **superseded by the RSX scaler below; kept for what it measured**

`bilinear=` in the pairing record selects the scaler: 0 nearest neighbour, 1 interpolate along the row
only, 2 full bilinear. All three work. Only 0 fits 60 fps.

**This section is history now.** `hardwarescale=1` gives the scaling to the RSX, where interpolation is
free and the whole 0/1/2 ladder stops meaning anything - the filter is a wire, so mode 1 exists for a
problem the hardware does not have. What is kept here is the measurement, because it is the evidence
that the ladder was never a quality choice but a budget one.

| mode | per SPE, one frame | summed over 3 | on screen |
|---|---|---|---|
| 0 nearest neighbour | 3,017 us | 4,173 us of arithmetic | 59 fps |
| 1 row-only | 10,992 us | 30,078 us | 52 fps |
| 2 full bilinear | 21,038 us | 62,489 us | 29 fps |

A 60 fps frame allows 16,667 us. Mode 2 does not fit and the pipeline halves; at 30 fps it takes 63% of the
budget. Mode 1 fits on paper and still costs eight frames a second, because the cost is per strip against a
25 ms deadline.

On a television, mode 1 makes small text legible and removes the column doubling of a 1.5x scale. Both
interpolating modes looked blockier than nearest during hard cuts and fast motion, because of the frame
rate they cost: slower conversion means more refused submissions, more IDR requests, and visible recovery.
The measured run at mode 1 refused 6 frames and asked for 109 IDRs in 30 seconds.

Mode 2 written scalar missed the 25 ms strip deadline so completely that no stream frame was converted.
Vectorised, with a pixel's four channels unpacked into 32-bit lanes, it converts every frame with no
fallbacks.

One optimisation on mode 1 measured worse and was reverted: driving the loop by source pixel, which halves
the gathers on a 1.5x scale, cost 22% (13,362 us against 10,992). It added a second unpredictable branch to
the inner loop, on a core with no branch prediction. On the SPU, removing a branch is worth more than
removing an unpack.

The arithmetic was checked on the development machine against exact bilinear over 200,000 random inputs:
1.98 levels of worst-case error truncating, 1.00 with the lerp rounded, never outside 0..255. That host
check is the only correctness evidence these paths have: `rc_video_self_test` compares the SPE against the
PPE and there is no PPE bilinear to compare against.

Interpolation would fit at 60 fps only by processing four output pixels in parallel lanes, with the gather
done by shuffles out of two quadwords per row. That rewrite has not been done.

### The RSX scales it now — **a third of the cost, and the interpolation is free**

`hardwarescale=1` in the pairing record. `rsxSetTransferScaleSurface` is the RSX 2D engine's scaled blit:
arbitrary source and destination rectangles and a bilinear interpolator. Until b207 the RSX did nothing in
this program but scan out, while three SPEs did colour conversion, scaling and the copy into the display
buffer.

Measured against the SPE scaler at the same bitrate and the same 60-second hold:

| | SPE scaler (b204) | RSX (b208) |
|---|---|---|
| SPE time a frame | 3,013 us | **1,880 us** |
| of which arithmetic, summed over 3 | 4,174 us | **690 us** |
| decode + blit | 3,204 us | **2,134 us** |
| frame queue, deepest of 8 | 1 | **1** |
| on screen | 59 fps | **59 fps** |
| filter | nearest | **bilinear** |

Bilinear on the SPEs cost 21,038 us a frame and halved the frame rate to 29; on the RSX it costs the same
as nearest. The 0/1/2 scaler ladder can go once this path is the only one.

In b208 the SPEs were still in the path, copying 1:1: the decoder's picture is in main memory and the 2D
engine reads RSX-addressable memory. Their time was almost entirely transfer, 2,429 us waiting for the MFC
against 690 us of stores.

**It does not exist. See the section below** - b216 took that step and the pass, and the SPEs with it,
went away entirely.

**The documented 1024-pixel source limit did not appear.** This hardware's scaled-image object is described
in places as limited to a 1024-wide source and 1280 is wider; nothing works around it. If a wider source
ever does tear, horizontal strips are the answer.

It does not make the console quieter: see "Heat and fan noise".

#### The 1:1 interpolation that b207 paid for

b207 shipped with the RSX scaling and `bilinear` still applied on the SPEs, so they interpolated a 1:1
copy. Every output pixel lands on a source pixel with weight zero, and the interpolator still does the
work: **6,957 us a frame to copy** a picture the same SPEs had been converting and scaling for 3,013.
b198's mode-1 measurement predicts 7,328 us at that size, which accounts for all of it.

At 7,115 us the present path was 43% of a 60 fps budget, and the second session tipped over: queue at 8 of
8, 132 frames dropped for overrun, **147 IDRs requested against the next run's 1**.

The guard now lives in the SPE kernel as well as at the call site.

### Decoding into RSX memory — **the present path is now 113 us, and nothing copies a pixel**

b208 left the SPEs moving 3.7 MB a frame from the decoder's main-memory buffer to RSX-readable memory.
Allocating the decoder's four picture slots from RSX local memory removes that: cellVdec writes where the
2D engine reads, and the scaled blit is the entire present path.

At 720p60, same bitrate, same 60-second hold, comparable traffic (101,951 units against b208's 97,947):

| | SPE scaler (b204) | RSX + SPE copy (b208) | **RSX, no copy (b216)** |
|---|---|---|---|
| SPE time a frame | 3,013 us | 1,880 us | **4 frames all session** |
| blit | — | 2,038 us | **3 us**, 145 worst |
| decode + blit | 3,204 us | 2,134 us | **113 us** |
| per decode call | 110 us | 110 us | **110 us** |
| worst decode run | 26 ms | 26 ms | **1 ms** |
| queue deepest / overruns | 1 of 8 / 0 | 1 of 8 / 0 | **1 of 8 / 0** |
| IDRs in 60 s | — | 1 | **1** |
| on screen | 59 fps | 59 fps | **59 fps** |
| filter | nearest | bilinear | **bilinear** |

Of a 16,667 us frame at 60 fps the video path costs 113 us, 0.68%. The blit is 3 us because that is how
long it takes to write the command; the RSX does the work afterwards and nothing waits for it. 110 of the
113 us are the decode call. Three SPEs are free.

Had `vdecGetPicture` copied on the PPE, writing into RSX memory would have raised the decode call. It is
110 us in all three runs: the decoder hands the picture over by DMA.

#### What had to change first, and it was reads both times

**The picture was sampled on the PPE every frame, twice**: a 64x64 grid in the callback and 256 points in
the drain, 4,096 loads a frame. They tell a picture from a black rectangle, which is settled within a
second of the first picture. From RSX memory, where a Cell read is roughly two orders of magnitude slower
than a write, they would have taken the frame rate. Both stop after eight pictures now.

**RSX slots are conditional on RGB output.** The YUV path has the SPEs read the picture to convert it,
which from RSX memory is the same slow read.

The allocation is all or nothing: four slots in RSX memory or four in main, never a mix. The fallback is
wired unconditionally, and the log names which memory was used.

### Heat and fan noise — **measured, and it kills one of the arguments for moving to the RSX**

Moving colour conversion and scaling from three SPEs to the RSX was expected to make the machine quieter.
There is no noise to remove.

Syscall 383 reads the Cell and RSX sensors. b204 held one session for four minutes:

| | start | end | change |
|---|---|---|---|
| Cell | 63.0 C | 67.0 C | **+4.0** |
| RSX | 64.0 C | 64.2 C | **+0.2** |

That run carried 14,360 pictures at 59 fps, 401,508 units received, 79 lost and one IDR request. **The fan
never became audible.** Over 30 seconds the Cell had moved +2.2 and +1.5 in two earlier sessions, so at
four minutes it is levelling off near 67-68 C.

The reasons to move to the RSX that stand: it returns three SPEs, it makes bilinear upscaling free, and it
cuts the Cell-to-RSX transfer from 8.3 MB a frame to 3.7. This section also expected libRESC to fix
interlaced, PAL and standard-definition output. (Superseded: see "Output modes".)

**Two things about the measurement itself.**

Syscall 383 costs about **14 ms a read**: it is a hypervisor round trip to a hardware sensor. b202 sampled
both sensors once per iteration of the A/V loop by mistake and took 1,052 samples in 30 seconds: the drain
stalled for 4.4 seconds, 3,896 units of 4,175 were lost and 4 fps reached the screen. Both samples are now
taken outside the hold, and nothing may call it from the A/V path at any interval.

The sensor word is **8.8 fixed point in its top half**, not whole degrees in the top byte. The raw words
0x3FC30000 and 0x40400000 are 63.76 C and 64.25 C. The raw word is logged beside the decoded value.

### The console's own typeface — **working, via FreeType and not via cellFont**

The overlay is set in Rodin Regular, the face the XMB itself uses. It is read from
`/dev_flash/data/font/SCE-PS3-RD-R-LATIN.TTF` with the FreeType portlib. Nothing is redistributed: the
file stays on the console and is read at runtime.

**`cellFont` does not work here.** `fontOpenFontset` with `FONT_TYPE_NEWRODIN_GOTHIC_LATIN_SET` asks the
firmware for the same face and never gets past creating a renderer:

| build | failed at | eliminated |
|---|---|---|
| b241 | `fontInitLibraryFreeType` | the plain entry takes no revision; the memory interface was null |
| b246 | `fontCreateRenderer` | **the revision and the 32-bit callback descriptors were right** - the library initialises |
| b248 | `fontCreateRenderer` | five buffering policies, refused identically |
| b251 | `fontCreateRenderer` | three interface revisions x five policies, refused identically |
| b252 | `fontCreateRenderer` | `SYSMODULE_FREETYPE_TT` loaded as well; no change |

Two findings hold regardless. PSL1GHT's `fontInit` initialises with the BASE font stub's revision alone
and never mentions the FreeType stub. And a callback handed to a PRX needs a 32-bit descriptor
(`__build_opd32`), exactly as `vdecClosure.fn` did; it is written at both call sites.

The refusal code never varied across every shape of argument, which says the arguments were not what was
wrong. The sweep now reports every distinct code it saw.

#### What the working route needed

b255 first confirmed that a packaged homebrew may read `/dev_flash`: both I/O routes, the right file size
and a `00 01 00 00` TrueType magic.

The first implementation called `FT_LOAD_RENDER` whenever a character was wanted. That produced a
**1,483 ms stall inside one panel rebuild**, 3,237 of 3,534 frames dropped for overrun, 299 keyframes
requested and 2 fps on screen, while the blit itself stayed at 2 us. Three things compounded:

- **the rebuild runs on the decode thread**, which also drains the socket and feeds the decoder;
- **measuring a run rasterised it**, and right-aligned text is measured and then drawn;
- **two sizes meant repeated `FT_Set_Pixel_Sizes`**, rescaling the face each time.

The printable ASCII is now rendered into an atlas at both sizes when the overlay opens, during session
setup and off the decode thread, and FreeType is closed immediately afterwards. Drawing is a table lookup
and a memcpy. The atlas is 62 KB, and the present path is unchanged at 59 fps with an empty queue.

#### Two details that are not obvious

**Tabular figures.** A proportional face gives `1` a narrower advance than `8`, so a figure that ticks
changes width and drags everything after it. A tabular set is synthesised from one number per size (the
widest digit's advance), with each digit drawn centred in a cell that wide.

**Design pixels.** The panel was a fixed 760 pixels wide: 40% of a 1080p screen, 59% of a 720p one and
wider than a 720x480 one, where the blit refuses the rectangle and the overlay is silently not drawn. Every
measurement is now against 1920x1080 and converted, including the two font sizes the atlas is built at.
One-pixel borders stay one pixel.

The hand-drawn fonts remain as the fallback and are what runs if the TTF cannot be opened. `systemfont=0`
forces them.

### Controller input — **working, 228 Hz**

A DualShock 3 goes up the stream channel, through the input writer `libripcord` has carried since the 3DS
port.

```
INPUT: 13708 poll(s), 35 with new data; 311 state and 34 transition packet(s) sent; 1 connect/disconnect
```

13,708 polls over sixty seconds is 228 Hz against a 4 ms gate, and 311 state packets is the 200 ms
keepalive (300 of them) plus the handful where something moved.

**Polled from the periodic tick, not the drain.** Input is a wall-clock activity like the heartbeat, while
the drain's period depends on how much video is arriving, so polling from the drain makes the controller
laggy when the picture is busy.

**The sealer gained an input variant.** Input is a third packet shape with a third set of offsets
(keystream offset at 4, tag at 8) and an AAD rule that matches A/V, not control, and it is the only one of
the three whose payload is encrypted. The outgoing keystream offset is one advancing sequence shared by
control, SACKs, loss reports and input; a path with a counter of its own would repeat a position, which is
a repeated GMAC nonce under one key.

**`ports/libripcord/` gained L3 and R3**, missing because its first front end was a 3DS, which has no stick
to click.

#### Two faults on the way, and the first was not in the code

b271 built, uploaded, installed and ran b268. `source/input` was added to SOURCES and not to the
Makefile's vpath, so make stopped with "No rule to make target" and left the previous package in place.
The check was a grep of make's output for the word "error", which that message does not contain.

A build's success is its exit status. `tools/ship.sh` now builds under `set -e` and refuses to upload
unless the build id compiled into the binary matches the one written into PARAM.SFO, which is the title
the XMB shows.

Then b271 ran its buttons at about 1 Hz. `ioPadGetData` fills `len` only when the pad has reported since
the last call, so most polls come back empty, and each was treated as an absent controller. That reset
the presence flag 118 times in a minute, and a poll that decided there was no pad sent nothing, so the
keepalive never ran. Presence now comes from `info.status` alone, and the last good reading is held while
the pad has nothing new to say.

The report prints polls and fresh-data polls separately, because their being far apart is the healthy
case.

#### The shoulders are analog

```
INPUT: 13767 poll(s), 687 with new data; 715 state and 486 transition packet(s) sent
INPUT: shoulders are ANALOG - a partial level was seen
```

Every three-byte history code carries 0x00 or 0xff except 0x86 and 0x87, which carry a level: 57 and 52
distinct values for them were counted across one captured session. Diffing them as bits sent half-squeezed
and fully pressed both as 0xff, and every movement between the two as nothing.

They are diffed on their level now. A front end with digital shoulders sets the bit, leaves the level zero
and still works; where both are present the level wins. `ripcord-3ds` needed no change.

**Pressure has to be asked for.** Without `ioPadSetPortSetting(port, PAD_SETTINGS_PRESS_ON)` the PRE_
fields read zero, which is also what an untouched trigger reads, so the digital fallback takes over and
every trigger arrives fully on or fully off. The report says whether a partial level was ever seen.

The transition count went from 34 to 486 for comparable use.

### Output modes — **walked, and libRESC is not needed**

Five modes in b282: 1080p, 1080i, 720p, 480p at 16:9 and 480p at 4:3. All five ran at 59 fps and all five
were reported as looking fine on the television.

| mode | drawn | reported | verdict |
|---|---|---|---|
| 1080p | 1920x1080 | progressive, 16:9 | correct |
| **1080i** | 1920x1080 | **interlaced**, 16:9 | **correct - see below** |
| 720p | 1280x720 | progressive, 16:9 | correct, and 1:1 - no scaling at all |
| 480p 16:9 | 720x404 | progressive, 16:9 | **wrong by +19%** |
| 480p 4:3 | 720x404 | progressive, 4:3 | **wrong by -11%** |

**Interlace is handled by the hardware.** `videoConfigure` is told the negotiated mode and the display
hardware generates the fields itself. 1080i was indistinguishable from 1080p, and the warning that
predicted combing has been removed.

**Non-square pixels were a real fault.** The fit scaled by pixel count, which is right only where a buffer
pixel is as wide as it is tall. A 720x480 buffer is 3:2 in pixels and shown as 4:3 or 16:9:

```
480p 16:9   drew 720x404, which appears as 2.11:1 from a 1.78:1 source   (+19%)
480p 4:3    drew 720x404, which appears as 1.58:1                        (-11%)
```

`fit_into_display` now derives the drawn rectangle from the source's aspect divided by the pixel aspect,
in 64-bit integers. It draws the whole 720x480 buffer at 16:9 and letterboxes to 720x360 at 4:3. The same
function replaced three copies of the old arithmetic.

Both 480p results had been reported as looking fine. The error was found by computing what the drawn
rectangle would appear as, which is what the mode line is for.

**Untested:** 50 Hz, because there is no PAL console here. A 60 fps stream has no whole-number relationship
with a 50 Hz display and nothing here converts one to the other; that is the one case libRESC would be for.
Interlaced SD (480i and 576i) is also untested and needs composite or component cables.

### Pairing, from the console — **working, b324**

The port pairs itself. It asks three questions on the television with the system keyboard, performs the PIN
key exchange, and writes the record it gets back; a successful pairing retries the connection, so the run
that pairs is the run that streams. Before this a pairing record had to be produced by `ProtocolLab` on a
PC and copied over by hand.

```
ui:    pairing - Pairing (Enter the console's address)
pair:  our address on the route to the console is <client-ip>
pair:  registering with <console-ip>
pair:  paired with <console-ip>
ui:    connecting -> streaming -> ended
```

The registration tables were already in the committed bundle; the generator had never emitted them,
because a 3DS pairs on a PC. The C was checked against 24 known-answer vectors, then against a fake console
on loopback, before it met hardware.

#### What the OSK cost, and what it taught

Nine builds, and none of the faults was in the protocol.

| build | what happened | what it established |
|---|---|---|
| b302 | nothing on screen | the state existed but only DREW - no log, no evidence |
| b304 | container swept downward, all fine | the container creates; the load still refuses |
| b306 | five parameter shapes, all refused identically | not the panels, the key layout or the layout mode |
| b308 | **8 MB container works** | the refusal meant TOO SMALL - the sweep was backwards |
| b309 | dialog raised, invisible | a system dialog composites into the APP's flip stream |
| b311 | nothing drawn at all | the overlay was prepared inside the stream path only |
| b315 | events arrive on both registrations | the 32-bit descriptor trap does NOT apply here |
| b318 | LOADED, DONE, no UNLOADED | tearing the dialog down from inside its own callback |
| b320 | "cancelled" on an accepted dialog | one flag for two failures, again |
| b324 | paired | — |

Two platform facts:

`oskGetInputText` returns `OSK_NO_TEXT` on a dialog the user has just filled in and accepted. **[V]**
The string arrives in the `oskCallbackReturnParam` handed to `oskUnloadAsync`. Confirmed across three
prompts.

A system dialog does not draw itself onto the screen. It composites into the **application's** flip
stream, so an application that stops presenting stops the dialog appearing. The pump loop must keep
presenting.

#### This PS3's own address

The registration request's `HOST` header carries the address of the client speaking. It is asked of a UDP
socket routed at the console, which gives the address on the interface that reaches it. `netCtlGetInfo` is
the fallback and needs `netCtlInit` first, which b322 did not do.

#### Defaults are per-port now

A record written from scratch inherited `libripcord`'s defaults: 960x540 at 30 fps with software scaling,
so the first console paired this way streamed at 29 fps. The PS3 applies its own measured configuration
when there is no record to load: 720p60, 20,000 kbps, RGB from the decoder, RSX scaling, bilinear, the
system font. A record that exists keeps what its owner chose.

### The UX shell — **b331, first build**

Before this the program was a bring-up harness: it read one console's address from a text file put on the
machine over FTP, connected, and reported to a log.

**The surface and the panel are different sizes.** `rc_overlay` was built around one rectangle, the
760x352 design-pixel diagnostics panel. Separating the bitmap (960x600) from the panel lets the menu share
the font atlas, the blending and the queued blit. Blending reads what is already there, and reads from RSX
memory are about a hundred times slower than writes, so antialiased text is drawn on a surface in main
memory. `rc_overlay_end_now` takes the region to blit and skips the 2.3 MB copy to video memory when
nothing was redrawn.

**The list arithmetic is in `ports/libripcord/ui/rc_menu.c` and is tested on a host.** `menu_test` is the
thirteenth suite in `ports/libripcord/tests`. It covers a disabled row taking the highlight, a wrap that
skips the last row, and the all-disabled list, which must not loop forever looking for a row to select.

**Two compile-time checks.** The layout constants are written out and asserted against `RC_OV_SURFACE_H`,
because a derived version put the button hints 22 design pixels below the bottom of the surface, where
`rc_overlay` clips them silently. And the shell waits for the previous flip before queuing another, bounded
at 100 ms: b232 left the RSX stopped with every flip pending forever. The streaming path does not wait;
there a pending flip means skip a frame.

**The settings screen offers only measured values**: 640x360/960x540/1280x720, 30 or 60, 2 to 30 Mbps, RSX
or SPE scaling, the two smoothing modes that fit in a frame. 1920x1080 is absent because cellVdec opens at
level 4.2, whose DPB is not large enough for it. There is no typeface row because the atlas is built once,
when the overlay is prepared, before this screen can be reached.

**Settings are saved to the same file pairing writes the keys to**, found through the same ordered
directory list `rc_connect` searches. `rc_pair_record_dir()` and `rc_pair_apply_port_defaults()` exist so
there is one answer to where the record lives and what its defaults are.

### The PSN account id, read from the console — **answered, b335/b337**

Registration needs the account id, and before this it was a nineteen-digit number typed on an on-screen
keyboard.

**The documented route is closed.** `SYSMODULE_SYSUTIL_NP` exists as a module id, but PSL1GHT ships no NP
header and no NP stub library (no `lib*.a` in the toolchain carries a single `sceNp` symbol), so
`sceNpManagerGetAccountId` is not reachable without resolving a PRX export by hand. `sysPrxLoadModule`,
`sysPrxGetModuleIdByName` and `sysPrxGetModuleInfo` are exposed, so that route exists; it is deep and
firmware-dependent, and it is not needed. The documented API does answer
`SYSUTIL_SYSTEMPARAM_ID_CURRENT_USER_HAS_NP_ACCOUNT`, which is a precondition, not a value.

**The probe searched for a number it already had.** A paired console holds the account id in its pairing
record, so finding the console's own copy is a substring search over a few hundred small files:

    /dev_hdd0/home/<user>/np_cache.dat — 248 bytes, the account id as a BIG-endian uint64 at offset 0

**Which user** is answered from documented things. The documented parameter gives the current user's name,
not the numbered directory it lives in, so the two are matched through `localusername`, the plain-text
file each user directory carries. A single-user console falls back to the only directory there is and says
so in the log. Two users with no name match declines.

**The search is kept and runs only when the direct read fails**, which is the case of a different firmware
or user layout.

**The keyboard still comes up, with the number in it.** A wrong account id fails as a registration the
console refuses without explanation, so the person confirms the pre-filled value. A remembered value still
beats a derived one.

**When the console cannot answer:** `CURRENT_USER_HAS_NP_ACCOUNT` returning zero means this PS3 is not
signed in to PSN, and the screen says to sign in on this PS3 so that Ripcord can fill the number in.

**What gets typed is normalised.** A 64-bit id is quoted in decimal, in hex and as the base64 of its eight
bytes, and `halyard_regist_message` encodes an all-decimal one as a number and anything else as its own
UTF-8 characters, so hex typed into that box would go out as text and be refused.
`ports/libripcord/session/halyard_account_id.c` normalises decimal and hex to decimal, names the base64
form without guessing at a byte order this project has not confirmed, and refuses anything else with a
reason. Sixteen decimal digits is the ambiguous case and is read as decimal; there is a test that says so.

**The `.rif` hypothesis was wrong.** `exdata` was inside the walked tree and carried nothing: exactly one
file on the console held the value. So there is no second place to fall back to on a console that has been
signed out.

**Nothing logs the value, in any form**: not the id, not the bytes near it, not filenames, since an exdata
filename is a content id that names something somebody bought. The probe reports a directory, a file
index, an offset and a byte order.

### The rest of PSN sign-in — **not worth building here, and why**

The cloud tier (`Ripcord.Cloud.Halyard`) is OAuth2 sign-in giving a console list, wake over the internet,
and session signaling. Its sign-in needs a web view: the user signs in on Sony's page and the browser lands
on a redirect carrying a `code` to exchange. The PS3 has no in-app browser this port can drive and no way
to capture that redirect. After a first sign-in only a refresh token is needed, so one obtained elsewhere
could be imported, but that is personal secret material of the same class as the registration key.

Transport is not the blocker: PSL1GHT ships `libhttp`, `libhttputil` and `libssl`.

For this port the tier buys little. `rc_connect` does SRCH, wake and Takion entirely on the LAN. The tier's
products are a console list (discovery has one), wake over the internet (we wake locally), and WAN
signaling, which is a large separate piece of work. The account id was the part that paid, and the console
now supplies it.

### More than one console — **b341**

The file held exactly one console, so pairing a second silently destroyed the first one's keys.

**The split.** Per console: address, name, family, and the keys that identify this client to it. Shared:
everything else (account id, picture size, frame rate, every toggle).

**The settings are stored once and held many times.** Every entry is a complete `halyard_pairing_record`
with the shared fields identical in all of them: the loader copies them into each entry, and the writer
takes them from one. Every existing caller keeps taking the one struct it already took.
`halyard_pairing_file_load` is now "load the set, return the selected entry", and the 3DS port did not
change.

**Nothing has to migrate.** Console keys appearing before any `[console]` line are read as the first
console, which is the old layout, and the writer puts the shared settings at the top, before any section,
so a reader that predates sections still finds them.

**`halyard_pairing_file_save` reads before it writes.** It adds or replaces the entry at that address,
selects it, and writes the whole set back, so a caller pairing a second console keeps the first.

**The shell writes only when something changed.** The file holds the only copy of material that cannot be
regenerated, and a write truncates before it writes. Launching the shell and picking the console that was
already selected writes nothing. Forgetting a console always writes.

**Forgetting is confirmed, and Triangle does nothing on any other row.** The confirmation opens on "Keep
it", and Circle is also the safe answer.

**Home screen:** every paired console, whether or not it answered (one in standby in another room is still
one this PS3 can wake), then anything on the network it has no keys for, then the commands. A console that
answered shows `ready` or `standby`; one that did not shows `not seen`. Eight paired consoles is the
ceiling, and a ninth is refused.

### Still open
- ~~**The fifth SPE.**~~ **Answered.** The RSX scales, the decoder writes where the RSX reads, and no SPE
  is in the video path at all. See the sections above.
- ~~**Audio latency.**~~ **Tried and reverted.** About 93 ms sat between the decoder and the speaker and
  the stream underran exactly once, on the first block. That depth is the jitter buffer: audio arrives in
  network bursts. Cutting the hardware lead and trimming the ring to 20 ms bounded latency at 40 ms and
  discarded 167,488 samples in 251 trims, 11.6% of a run, stuttering throughout. The lead is back to six
  blocks and the trim is now a runaway guard at 100 ms that normal jitter never reaches. `ripcord-3ds`
  steers a rate loop instead, which works there because audio and the DSP share a timebase; that is the
  shape any future attempt should take.
