# ripcord-ps3 — setting up a Linux build box

Modelled on [`ports/ripcord-3ds/SETUP.md`](../ripcord-3ds/SETUP.md), most of which applies unchanged. This
is the PS3-specific half.

Sections 2 and 3 record what was executed on 2026-09-11: Ubuntu 26.04 under WSL2, ps3dev
`nightly-2026-07-26`. The first revision of this document described building two cross-compilers from
source, and marked every line of it `[X]`. ps3dev publishes prebuilt nightly archives, and one of them is a
working toolchain in about two minutes; the source build is kept at the end of section 2 as the fallback.

Fix this file as you go.

## Why Linux, and why more so here

- **Two cross-compilers.** Steps 6 and 7 of [`BRINGUP.md`](BRINGUP.md)'s order of work are SPU code:
  `spu-gcc`, embedding SPU images in the PPU binary, and a job model. The prebuilt archive ships both
  compilers.
- **Everything here assumes a POSIX shell and GNU make.** `ports/libripcord/tools/build-mbedtls.sh` is
  `#!/bin/sh`, and every Makefile in `ports/` is GNU make with a gcc flag set (`-Wconversion`,
  `-Wframe-larger-than`, `-ffunction-sections`).
- **The numbers have to be comparable** with the 3DS's: same box, same habits.

**Correction.** A bullet that used to be here read: *the toolchain is built, not installed: devkitPro
ships a pacman repository; ps3dev is a source build that compiles binutils and GCC twice.* That is true of
`ps3toolchain`, and it is not what you have to do: the Linux x64 nightly archive unpacks into a complete
environment. The bullet was reasoned from the repository's README and not from its releases page. It was
marked `[X]`, and it was still load-bearing for a conclusion.

## 1. Getting the tree across

Everything in the 3DS doc's section 1 applies: decide about the captures folder, drop `bin/` and `obj/`,
and note that a bare `git clone` does not produce a buildable tree. Two additions for WSL.

**Prefer the Linux filesystem, but `/mnt/c` does work.** Everything in section 3 was run against a `/mnt/c`
working copy, straight from the Windows checkout. The 9p boundary is slow, so `~/ripcord` is the better
place for the core and any decoder work.

**Line endings.** Since 2026-09-11 `.gitattributes` carries `*.sh`, `Makefile` and `*.mk` as
`text eol=lf`, so a Windows checkout no longer produces CRLF copies of files only Linux runs. Before that
rule, `build-mbedtls.sh` checked out with CRLF, and the 3DS doc moves the tree with **rsync**, which copies
bytes as they are. `#!/bin/sh\r` is not an interpreter any kernel recognises, and the error does not say
so. make mostly tolerates CRLF and then passes the stray carriage return into a recipe's shell, so the
failure appears somewhere else.

If you are copying a tree that predates that fix, or you are unsure:

```sh
file ports/libripcord/tools/build-mbedtls.sh ports/*/Makefile
#    expect: ... ASCII text executable     (NOT "with CRLF line terminators")
```

A `/mnt/c` working copy is the Windows checkout, and with the `eol=lf` rule in place Windows writes LF.
Checked on 2026-09-11: `build-mbedtls.sh` and all four port Makefiles report plain `ASCII text`, and both
host suites and the cross-compile ran from `/mnt/c` unmodified. Run the `file` check on a tree of unknown
vintage; the path does not decide it.

## 2. Toolchain

### ps3dev, from a prebuilt archive

This is the path that was taken. `ps3dev` publishes nightly archives of the whole environment (PPU and SPU
GCC, PSL1GHT, ps3libraries, and the `fself`/`sfo`/`pkg` tools) built by its own CI. Pick the newest
`ps3dev-linux-X64.tar.gz` from <https://github.com/ps3dev/ps3dev/releases>. What is recorded here is
`nightly-2026-07-26`, 173 MB compressed and 577 MB unpacked.

```sh
curl -sSLO https://github.com/ps3dev/ps3dev/releases/download/nightly-2026-07-26/ps3dev-linux-X64.tar.gz
tar xzf ps3dev-linux-X64.tar.gz -C "$HOME"      # the archive's top-level directory is ps3dev/
```

**It is relocatable.** Upstream documents `/usr/local/ps3dev`, and `$PS3DEV/base_rules` defaults to that
path when the variable is unset, but nothing in the archive has the install prefix baked in. This tree was
built from `~/ps3dev`. Ripcord's Makefiles hard-error on an unset `$PS3DEV`.

**`PSL1GHT` is `$PS3DEV`, not `$PS3DEV/psl1ght`.** An earlier revision of this document said the latter
and it is wrong: the archive puts `ppu_rules`, `base_rules` and `data_rules` at the top level beside
`ppu/` and `spu/`, and `ppu_rules` itself resolves `-I$(PSL1GHT)/ppu/include` against that.

```sh
export PS3DEV=$HOME/ps3dev
export PSL1GHT=$PS3DEV
export PATH=$PATH:$PS3DEV/bin:$PS3DEV/ppu/bin:$PS3DEV/spu/bin
ppu-gcc --version    # expect: ppu-gcc (GCC) 7.2.0
spu-gcc --version    # expect: spu-gcc (GCC) 7.2.0
```

Add all three to your shell profile. `$PS3DEV/build.txt` in the archive names the exact ps3dev, PSL1GHT
and ps3libraries commits it was built from; quote it when a build behaves oddly.

The compiler binaries are self-contained: `ldd` resolves everything against the host's own libraries, so
no `libgmp`/`libmpfr` is needed. The long apt list in ps3dev's README is build dependencies, and none of
it is required to use a prebuilt archive. You still want `build-essential` for the host-side gates in
section 3.

### Building the toolchain from source — the fallback

Only if no prebuilt archive suits you: a different host architecture, or a toolchain change you need to
carry. `ps3dev/prepare.sh` installs the apt dependencies and `./build-all.sh` drives it, with the same two
variables exported first. Expect several gigabytes and a long first run.

**Not attempted here, and there is a specific reason to expect friction `[X]`:** the source build compiles
GCC 7.2.0 and binutils 2.22, released in 2017 and 2011, using whatever host compiler you have. This box has
GCC 15, a combination known for build failures in old autotools trees.

### .NET SDK, host C toolchain, ECDH backend

Identical to the 3DS doc's section 2: the same SDK, the same `build-essential python3`, and the same
choice of ECDH backend. The PS3 has no equivalent of devkitPro's `3ds-mbedtls` package, so the local build
(`ECDH_BACKEND=local`, the default in `ports/libripcord/tests/Makefile`) is the path here. It is what ran
below, and `ecdh_test` reported no skips.

None of it is needed for section 3 step 1.

## 3. Verify the setup

In order. Each is a real gate; do not skip ahead when one fails. **All four gates below have now been
executed except the last**, which needs a console. (Superseded: gate 4 ran on 2026-09-11, see section 5.)

```sh
# 1. The H.264 front end - steps 2 and 3 of the order of work. No console, no cross-compiler,
#    no .NET.
make -C ports/ripcord-ps3/tests
#    expect: 142 passed, 0 failed   (h264_test)
#            36 passed, 0 failed    (random_test - the CSPRNG seam's host-testable half)
#    and, printed along the way:
#            SPS: profile=77 level=31 640x368 ...
#            stream: 110 bytes -> 3 access units, 3 pictures, 4 slices
#            sizeof(rc_h264_au) = 19320 bytes

# 2. The shared core's known-answer suite, which is what actually verifies the crypto and transport.
#    Emit the vectors first - the C runners read .kat files, they do not generate them.
cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors
#    expect: wrote ports/libripcord/tests/vectors/control-crypto.kat  (and three more beside it)
make -C ports/libripcord/tests
#    expect: 3,287 assertions across eleven runners, 0 failed, 0 skipped
#    if ecdh_test reports a skip, the ECDH backend is missing; that is a configuration, not a failure

# 3. The cross-compile.
make -C ports/ripcord-ps3
#    expect: ripcord-ps3.self, ~296 KB, and build/ripcord-ps3.elf beside it

# 4. The bring-up program, on hardware. `make -C ports/ripcord-ps3 pkg`, install the .pkg, run it,
#    and read ps3-bringup-lv2.log from /dev_hdd0/game/RIPC00003/USRDIR/.
#    expect: "all checks passed", three ok lines, ~5 seconds of wall time, and a measured
#            time base within a hair of 79,800,000 Hz (it came out at 79,800,986)
#    CHECK THE BUILD ID on the first log line against what `make` printed. See section 6.
```

**Gate 1 needed a one-line fix.** The commit that added `rc_h264_annexb.c` added its tests to
`tests/Makefile` but not the file, so the link failed on every `rc_h264_annexb_next` and `rc_h264_au_feed`
in the suite. The figures this document quotes were not reproducible from the committed Makefile until
that fix.

**Gate 3 needed two changes.** `-std=c99` does not work against PSL1GHT: its syscall wrappers use
`register u64 p1 asm("3")`, and `asm` is not a keyword in strict ISO mode, so the first include of
`<sys/systime.h>` produces a page of errors pointing into the SDK's own headers. It reads like a broken
installation; the fix is `-std=gnu99`, commented in the Makefile. The other change was the architecture
flags. The written-blind `-mcpu=cell` compiled, and was changed to `-mhard-float -fmodulo-sched`, copied
from `MACHDEP` in `$PSL1GHT/ppu_rules`: take these from the SDK, not from the hardware.

The output is a stripped PowerPC64 big-endian `EXEC` at entry `0x10000000`, wrapped by `fself` into a
SELF with an `SCE\0` header.

**Step 4** measures the PPE time base against a known sleep. `rc_platform_ps3.c` carries exactly one magic
number, and a wrong value there scales every timeout in the core: a handshake deadline quietly runs short
and the console reads as flaky.

The measurement tests two suspects at once, `sysUsleep`'s units and the constant, and cannot say which is
wrong. **Look at a wall clock while it runs.** The program sleeps about five seconds in total: roughly
five seconds means the sleep is right and any discrepancy is the constant; instantly, or an hour and a
half, means the sleep is wrong.

`main.c` itself has been compiled and run on a host against a stand-in seam: clean at `/W4`, five seconds
wall time, the failure branch confirmed by feeding it a frequency wrong by a factor of a thousand. So a
failure at step 4 is evidence about `rc_platform_ps3.c`, not about the program around it.

## 4. The daily loop

```sh
make -C ports/ripcord-ps3/tests      # after any change under source/media/ or the CSPRNG seam — fast
make -C ports/libripcord/tests           # after any change to the shared core
make -C ports/ripcord-ps3            # when you want a .self to try on hardware
```

**Decoder work does not need a PS3.** Steps 1 to 3 of the order of work were chosen so that H.264 could be
built and checked on a host, and 142 host checks is where that stands. The elementary streams the 3DS port
already dumped are the input, and `ffmpeg -i video.264 frame%03d.png` is the ground truth for what a
correct decoder produces.

What needs hardware starts at step 6, SPU bring-up.

## 5. The plan from here

[`BRINGUP.md`](BRINGUP.md) holds the order of work and [`DECODE.md`](DECODE.md) the decoder decisions.

**Closed on hardware, 2026-09-11.** The time base is 79,800,986 Hz against 79,800,000 expected (12 ppm),
and `rc_tick_hz()` now asks lv2 for it. `sysUsleep` is microseconds, confirmed by the same measurement.
`rc_time_ms` is monotonic. `sysGetRandomNumber` returns zero for success and accepts an unaligned
destination: both of the CSPRNG's `[X]`s, settled by a probe that deliberately asks for bytes at an odd
address. A packaged title can write to its own `USRDIR`, to `/dev_hdd0/tmp/` and to `/dev_hdd0/` itself.

**Still open:**

1. **The loader's default main-thread stack**, when `SYS_PROCESS_PARAM` is absent: never measured.
2. ~~**Sockets on hardware.**~~ **Answered on hardware.** The 3DS rejects `bind()` to port 0 outright.
   **The PS3 accepts it**, established by the run where discovery found a PS5 from the console.
3. ~~**Step 6, SPU bring-up.**~~ **Done on hardware.** Dispatch ~65 µs, DMA ~10 GB/s single-buffered.
   (Superseded: `DECODE.md` §3 has ~60 µs and reads the DMA figure as an order only.) The second compiler
   works, an SPE image embeds into the PPU binary, and a job model exists.

## 6. Packaging for this console — read this before you debug anything

Five hardware runs were needed to get the bring-up program to start. **Four of them produced no output of
any kind**: installed, launched, exited, no crash report, no file anywhere. Both causes were in the
packaging, not the program.

**`sprxlinker` is not optional.** `$(PSL1GHT)/ppu_rules`' own `%.self` rule runs `$(STRIP)`, then
`$(SPRX)`, then the self tool. Our Makefile was written from that rule and dropped the middle line.
`sprxlinker` patches the PRX import stubs in `.sceStub.text`, and until it has run, every call through a
stub (`sysGetRandomNumber`, and whatever `lv2-crt0` touches on the way to `main()`) is unresolved. The
program dies before its first instruction. `templates/simple/Makefile` in the PSL1GHT tree omits it; that
is a hand-rolled standalone Makefile, not the boilerplate path.

**`SYS_PROCESS_PARAM`'s stack size is a raw byte count.** Not the `SYS_PROCESS_SPAWN_STACK_SIZE_*`
enumeration: those are `flags` for `sysProcessExitSpawn`. Passing `SYS_PROCESS_SPAWN_STACK_SIZE_1M` sets
the field to `0x70`, a 112-byte stack, and the program crashes before `main()` exactly as if the macro
were absent. Every PSL1GHT sample writes `SYS_PROCESS_PARAM(1001, 0x100000)`.

**Check the SDK's own samples first.** Both bugs above were visible in `ppu_rules` and in six sample
`main.c` files.

**Two SPU-specific traps, from step 6.** `sysSpuThreadInitialize` takes four `u64` arguments and lv2
delivers three: `arg3` arrives as zero, the SPE DMAs to address 0, and the thread dies before its next
instruction. Pass a job block by effective address instead; BRINGUP.md has the detail. PSL1GHT's own
samples never populate past `arg1`, so nothing in the SDK reveals the limit. And `sysSpuImage` as PSL1GHT
declares it does not match what lv2 writes on a 64-bit process, so `entryPoint` and `segmentCount` read as
garbage; conclude nothing from them.

**A build id.** Every build stamps a number into the XMB title, the beacon file and the first line of both
logs; `make` prints it. For the five runs above, the only evidence of which binary had executed was the
byte size of the installed EBOOT read off an FTP listing. If the three do not agree with what `make`
printed, the console is running a stale install and nothing else you are looking at means anything.

**What was NOT wrong, recorded so nobody re-investigates it:** newlib's `fopen`. It works, and both log
channels wrote on the successful run. `_open_r` does dispatch through a devoptab and does return
`-1`/`ENOSYS` when the entry is null; that reading of the disassembly was correct and irrelevant, because
the program was not running at all.

## 7. Getting a build onto the console

### `make run` / ps3load — **does not work on the console this was developed against**

> Tried over six cycles and abandoned. The `run` target is kept because it is correct and may well work
> elsewhere, but on this console it does not, and the reason is not in our program.
>
> **ps3load's own UI never draws.** Its `main()` calls `init_screen()` and `ioPadInit()` before it ever
> listens, and on this console that produces a black screen unresponsive to a controller — from the
> moment it is launched, with nothing sent to it yet. The network half works well enough to accept a
> transfer and stage the file correctly, and then the spawn does not produce a running program.
>
> The cost of learning that was high, and the reason is worth recording: the black screen was assumed to
> be *our* program failing to draw, so six rounds of increasingly careful instrumentation went into a
> binary that was never started. What settled it was asking what the screen showed **before** anything
> was sent. That question was available from the first run and was not asked for five of them.
>
> Three real bugs were fixed on the way and none of them was the problem: the target sent the ELF rather
> than the `.self`, the `.self` was built with `fself` where `ppu_rules` uses `make_self`, and `-mcpu=cell`
> was missing. All three were the same mistake — asserting something about the SDK with the SDK's own rule
> sitting there to be read.
>
> If you have a console where ps3load works, the target is `make run PS3LOAD=tcp:<ip>` and the rest of
> this section applies.

### The loop that does work — a package, plus the network log

`make pkg`, FTP it to `/dev_hdd0/packages/`, install from the XMB. One install per iteration, and it has
worked every time. `make pkg` does not build `ripcord-ps3.self` (its rule stops at
`build/ripcord-ps3.ready.elf`); a clean checkout that wants both needs `make all pkg`.

**A build id ending in `ci` came from CI, not from your machine.** The two counters are independent:
`.buildno` is gitignored per-machine state counting one developer's iterations, while the workflow stamps
`github.run_number`. Both print the same `bNNN` shape, and this repository's docs cite 94 local build
numbers between b87 and b428, so CI reaching run 87 would have minted a second, different "b87".
`BUILD_ORIGIN=ci` appends the suffix and keeps them apart. **The XMB cannot tell them apart**: it shows
`APP_VER`, which is digits and a dot, so a CI b35 and a local b35 both read `00.35` there. The log's first
line is the authoritative answer.

**An install that fails with `80028f21` is usually the title, not the package.** If the installed title is
in an inconsistent state (a `USRDIR` assembled by hand, or a previous install that left it without an
`EBOOT.BIN`) then every later install of that title fails, with an error that is identical whatever
package you feed it. **Delete the title from the XMB and install again.** On 2026-09-18 this cost four
hardware round trips; the version, the notices file, the package filename and `package_finalize` were all
innocent.

### Cutting a release

```sh
git tag ps3-v1.0 && git push origin ps3-v1.0
```

That runs the whole of `.github/workflows/ci.yml` (both suites, both App architectures, both portable-core
hosts, and the PS3 package), and then `ps3-release` attaches the package to a **draft** GitHub release.
Nothing is public until a person publishes it, and the notes are a placeholder until a person writes them:
what this build runs, streams and pairs with, and what it does not do.

**A release is versioned by its tag, not by either build counter.** `ps3-v1.0` produces `APP_VER` `01.00`,
the build id is `v1.0` and not `bNNN`, and no developer counter is consumed. The same works locally:
`make pkg RELEASE_TAG=ps3-v1.0`. A tag that is not `ps3-v<major>.<minor>` is a hard error, not a silent
`00.00`.

**The port versions independently of the dotnet client.** `ps3-v1.0` says this port runs, streams and
pairs, and says nothing about `ROADMAP.md`'s 1.0, whose criteria are about the app.

**Installing replaces `USRDIR`, so back up `pairing.txt` first** if the console is paired, or it has to be
paired again. It is per-console material: keep it out of the repository.

**The package carries its third-party notices**, generated into `USRDIR/THIRD-PARTY-NOTICES.txt` by
`tools/gen-third-party-notices.sh` from the licence texts that came with the exact openh264, Opus and
Mbed TLS the build linked. If a licence file is missing the generator exits non-zero and `make pkg` stops,
deliberately. `make notices` builds just that file.

The bring-up program logs over **UDP** as well as to disk (`source/net/rc_netlog.c`), so the output
arrives live on the development machine without an FTP fetch:

```sh
# on the development machine, before running anything on the console
nc -u -l -p 9000          # or: socat -u UDP-RECV:9000 -

# the destination is compiled in; override it if this machine is not 192.168.1.10
make -C ports/ripcord-ps3 pkg RC_NETLOG_HOST=192.168.1.10
```

### The fast loop — `make run`

Only on a console where ps3load works: see the note at the top of this section.

```sh
make -C ports/ripcord-ps3 run PS3LOAD=tcp:<console-ip>
```

One command. No package, no install, no XMB round trip, and the program's stdout comes back over the
network. Use it for iteration and keep `make pkg` for a build you want to survive a reboot.

**Relaunch the listener before each run.** It ends in `sysProcessExitSpawn2`, which replaces the listener
process with the program it just received, so one launch serves one run. A `connection refused` almost
always means the previous run consumed it.

**Send the `.self`, not the ELF.** `make run` does. The listener writes whatever arrives to
`/dev_hdd0/tmp/ps3load.self` and launches that, so a raw ELF transfers perfectly and then does not start,
and `ps3load` reports success either way. The build id on the first log line is what catches it.

It needs a listener on the console, on **TCP 4299**: a port read out of the `ps3load` client binary's
`sin_port = 0xcb10` and independently confirmed by `#define PORT 4299` in PSL1GHT's own
`samples/network/ps3load/source/main.c`. The toolchain ships only the client half. Two ways to get the
other: multiMAN runs one while it is open, or build the sample, which takes about a minute:

```sh
cd <PSL1GHT source>/samples/network/ps3load && make pkg   # install ps3load.pkg, then launch it
```

Live output answers in seconds what a package answers per install. Step 6 took five install-and-run cycles
to find one wrong argument.

### The durable route — FTP and a package

FTP to `/dev_hdd0/packages/`, then the XMB package manager. webMAN MOD's FTP server is enough. This is
what every run in section 6 used, and it is what you want for a build that has to persist, or when no
listener is running.

The console takes a new DHCP lease across a power cycle, so check the address before concluding anything
is wrong; it moved twice here. And webMAN's FTP and web server come up a little after the XMB does, so a
console that answers ping but refuses port 21 is usually still settling.
