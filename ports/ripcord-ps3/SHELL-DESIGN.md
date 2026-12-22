# The shell, reimagined

*The design plan for `source/ui/rc_shell.c`. Stages 1, 2 and most of 5 are built, the title sequence is
dropped and sound is not started: see [Stages](#stages). Where a section below differs from what was built,
it says so.*

## The brief, and the tension in it

The shell is the PS3 port's menu: it lists consoles and starts a stream. The first one was a grey list on a
grey panel.

**Nobody is here for the menu.** It is a landing zone, so the target is *confident*, not impressive: a screen
that looks authored, moves when touched, and is passed through in two button presses. Somebody who has used it
twice should stop noticing it.

## Three things worth taking from the PS3

**The wave.** The XMB's undulating background: low contrast, very slow, mostly empty, and shifting hue with
the month. That restraint is the register for everything here.

**The focal point.** The XMB puts one thing in focus and lets the rest recede: it *enlarges* the thing you are
on and dims its neighbours, where a list would highlight a row. On a television ten feet away that is
legibility.

**Rodin.** The console's own typeface, already read out of `/dev_flash`.

The brief's Atlus reference means menus that are visibly *designed*, with a point of view. It does not mean
loud.

## The screen

A horizontal row of console cards over a full-bleed wave.

```
 ╭──────────────────────────────────────────────────────────────────────────╮
 │                                                                          │
 │   RIPCORD                                                          b341   │
 │                                                                          │
 │                                                                          │
 │       ╭────────────╮     ╭────────────╮     ╭┄┄┄┄┄┄┄┄┄┄┄┄╮               │
 │       │    PS5     │     │    PS4     │     ┊             ┊               │
 │       │            │     │            │     ┊      +      ┊               │
 │       │ Front room │     │  Upstairs  │     ┊             ┊               │
 │       │            │     │            │     ┊   Pair a    ┊               │
 │       │  ● Ready   │     │ ● Standby  │     ┊   console   ┊               │
 │       ╰────────────╯     ╰────────────╯     ╰┄┄┄┄┄┄┄┄┄┄┄┄╯               │
 │         ▲ selected                                                        │
 │                                                                          │
 │   Press ✕ to stream from Front room                                      │
 │                                                                          │
 │   ✕ stream      △ forget      (START) options                            │
 ╰──────────────────────────────────────────────────────────────────────────╯
```

**Why cards and not the list.** The horizontal axis is the one this console's own software uses, a card's
status reads at ten feet, and the common case is one or two consoles, which a card row suits and a scrolling
list does not.

**What is on a card.** The family tag (`PS5`, `PS4`) small at the top in the accent colour; the console's own
name large and centred; a status pip and one word below. A console this PS3 has no keys for gets a *dashed*
card, not a filled one.

**One description line, not one per card.** As on the XMB, the explanation lives in a fixed place and changes
as the focus moves.

**Everything else goes behind `options`.** Settings, search the network, pair by address, quit.

## Motion

Nothing snaps. Everything settles.

| What | How | Why |
|---|---|---|
| Cursor between cards | ~200 ms, ease-out-cubic | The eye follows a moving thing; it has to re-find a jumping one |
| Card on selection | scale to 1.08 with a 4% overshoot | The overshoot is the whole character — it is the difference between "highlighted" and "picked up" |
| Cards on first draw | fade and rise, 60 ms stagger | Makes the screen feel dealt rather than displayed |
| Standby pip | slow breathe, ~2 s | A console you must wake looks asleep |
| Wave | one phase per ~40 s | Ambient. If it is noticeable it is too fast |

As built, the selected card rises instead of scaling, the pip breathes on ready instead of standby, and the
first-draw stagger is dropped: see [Stages](#stages), 2.

**Response is instant; only the picture settles.** A press registers on the frame it arrives, and only the
drawing eases over 200 ms. The menu never waits for an animation before it accepts the next press.

## The moment at the start

Dropped 2026-09-17: see [Stages](#stages), 3. The plan was a title sequence of about 1.5 seconds, once per
launch and skippable by any button: `RIPCORD` draws in centred and large, holds a beat, then rises into its
header position as the cards deal in below it.

## Two small nods

**Seasonal hue.** The wave's base colour comes from the month, as the XMB's did.

**The trophy card.** A panel that slides in from the top right, holds, and slides out, for "Found 2
consoles", "Paired with Front room", "Could not reach Upstairs". Built in `rc_shell.c`, drawn live each
frame with a queue three deep. The plan was to reuse `rc_status_screen`'s machinery.

**And the button glyphs.** `✕ ○ △ □` are drawn as shapes, not spelled out as letters: a circle, two crossed
bars, a triangle and a square.

`SELECT` and `START` are **words in a rounded pill**, as PS3-era games drew them. A DualShock 3 has no
hamburger button, so the screen shows none. `START` opens the options, the convention of the era. `SELECT` is
free, and is where a diagnostics toggle outside a session would go. Both are already mapped: `HALYARD_PAD_OPTIONS`
is START and `HALYARD_PAD_CREATE` is SELECT, named for what the PS5 calls them because that is what goes on
the wire.

## Which button means "enter" is the console's decision

Japanese PlayStation hardware confirms with ○ and cancels with ✕, and Western hardware is the other way
round. The PS3 exposes which one this machine uses as a documented system parameter,
`SYSUTIL_SYSTEMPARAM_ID_ENTER_BUTTON_ASSIGN` (0x0112), beside the two parameters this port already reads for
the account id.

Read it once at start-up; every prompt, every glyph and every handler follows it. `rc_shell.c` does: it
falls back to ✕ when the console does not answer, and its comment marks the value mapping as an assumption.

## Sound

Not built. Three synthesised tones, no assets to ship, about thirty lines:

- **Navigate** — ~1 kHz sine, 12 ms exponential decay, quiet.
- **Confirm** — two-tone rising, ~80 ms.
- **Back** — the same falling.

`rc_audio_init` has only ever run inside the stream path, so opening it at the menu is unproven and belongs in
its own stage.

## What makes this affordable

This section is the plan as written, before measurement. [What the hardware
said](#what-the-hardware-said--2026-09-17-builds-b360-b392) corrects it: the drawing cost more than the
background, and the SPEs were not used.

**At the menu, the entire machine is idle.** Six SPEs, the RSX, and all the bandwidth the video path uses are
doing nothing.

**The wave is low-frequency, so render it small.** A soft gradient has nothing above a few cycles per screen
in it, so a 480x270 buffer upscaled bilinearly is indistinguishable from one drawn at 1080p.
`rsxSetTransferScaleSurface` does that upscale in hardware, and 480 is inside the 1024-pixel source width this
hardware's scaled blit is documented to limit us to.

**All blending stays in main memory.** b232 queued a premultiplied blend to the RSX, its command processor
stopped, and every flip after the first stayed pending forever: "no video just audio". Antialiased text over
a moving background means reading what is underneath, and reads from RSX memory are about a hundred times
slower than writes. So the composite happens in the overlay surface, and exactly one blit reaches the screen.

**Two routes, and the cheap one comes first.**

*Route A — two blits.* The wave is blitted full-screen from its own small buffer; the menu surface is blitted
over it as an opaque card. The menu rebuilds only when the cursor moves. The wave animates at 60 fps for
almost nothing. It cannot float text directly on the wave: the card is a solid rectangle.

*Route B — one composite.* The SPEs generate and upscale the wave straight into the overlay surface each
frame, the PPE draws over it, one blit goes out. Text floats on the wave. The cost is a per-frame surface
rebuild: 576k pixels written in main memory plus 2.3 MB to video memory, roughly 276 MB/s all told. That is
affordable only if the **text is cached as sprites, not re-rasterised**: rasterising glyph runs sixty times a
second is what made b256 run at 2 fps.

Start at A, measure, and go to B only if the flat card is what holds the design back.

## Risks, named up front

1. **The per-frame rebuild may not fit.** Unmeasured. Route A does not depend on it; Route B does
   entirely. Measure before committing.
2. **b232 is a standing hazard.** Any blending that reaches the RSX can stop the GPU. Main memory
   only.
3. **A third atlas size costs startup time.** The display-size wordmark wants one, and both existing
   sizes are built at open. Measure; a wordmark drawn as shapes is the fallback.
4. **Audio at menu time is unproven.** Its own stage, and cheap to abandon.
5. **The title moment is the thing most likely to be regretted.** Skippable from the first frame, or
   do not build it.
6. **Do not slow the common path.** One console paired, already selected: launch, skip or wait 1.5 s,
   press ✕. If a change makes that longer, the change is wrong.

## What the hardware said — 2026-09-17, builds b360-b392

**Stage 1 is in and the menu runs at 30 fps, from 10.** Route A against Route B turned out not to be the
question. Costs per frame at 1920x1080, measured as the interval between successive draws:

| | frame | what changed |
|---|---|---|
| b367 | 99,472 us | the baseline, once the frame rate stopped being frames ÷ time-open |
| b371 | 66,570 | rounded rectangles drawn a span at a time |
| b375 | 49,928 | a table for constant-alpha runs; the glow stops painting its own interior |
| b386 | 33,454 | the RSX reads the bitmap in main memory; the 8 MB copy stops existing |

What it settles:

- **The drawing was 68 percent of the frame, not the background.** The background is now 13 ms of a 33 ms
  frame.
- **The text was four percent.** The rounded rectangles were the cost, not glyph rasterising.
- **Route B, for cache reasons.** The interface is cached as a layer and composited per row, because every
  blended pixel read the surface, and the surface is eight megabytes that are never in cache. The background,
  which only writes, costs 21 cycles a pixel against the blend's 140. The layer is not in the table because,
  by itself, it left the frame time unchanged.
- **The copy into video memory was 29 percent of the budget** and existed only because nothing had asked
  the RSX to look at main memory. `gcmMapMainMemory` and `GCM_TRANSFER_MAIN_TO_LOCAL`: 10,884 us to 2.
  This is not the b232 hazard: b232 asked the 2D engine to *blend*, which it will not do. This asks it
  to copy, which it has done since b228.
- **`dcbz`, `dcbt` and removing the arithmetic each moved the blend from 217 cycles a pixel to about 140
  and no further.**
- **The SPEs were not needed, and cannot be borrowed.** rc_spu_yuv's three threads are up before this
  shell runs and do nothing but scale. Their scaler is general (a source coordinate and two weights per
  output pixel), and mode 2 costs 21,038 us an SPE against the PPE's 11,343 for the whole screen, because a
  4x expansion's weights are only 0, 1/4, 1/2 and 3/4. Five missed deadlines also set `s_ready = 0` for the
  rest of the process, so the menu failing to use the scaler left the decoder without one. The route needs a
  kernel written for this ratio; `rc_wave_small` is aligned and padded ready for it.

**And on the fan.** A full streaming session moves the Cell +1.0 C; this menu moves it +0.5 to +2.0 C
across a run, against a PPE that used to be saturated for 99 ms and then spin. The shell samples the
Cell and RSX either side of itself, so every change from here has a before and after.

**Two visual faults reached the television**, both from the layer's bookkeeping, and both found by eye, not
by a test. There is now an invariant check: every pixel with a non-zero alpha in the layer must lie inside the
bounds its drawer reported.

## Stages

Each is shippable on its own and testable on hardware.

1. **Foundation** — the wave (Route A), the card row, the single description line, options tucked
   away. Static. **Landed b360-b367.**
2. **Motion** — **landed b396-b428**, except the entry stagger, which is dropped. The card rises into its
   slot with an overshoot and the glow sweeps between cards in 200 ms; the pip breathes. Two departures from
   the Motion table:
   - The pip breathes on green, not on standby. Amber already says "not ready", and animating it makes the
     thing you cannot use the liveliest thing on the card.
   - The card **rises** and does not scale. A card that changes size moves its own text, and that shift on
     the first frame of the animation felt jerky.
3. **The moment** — the title sequence is **dropped** (decided 2026-09-17, after seeing the rest of stage 2
   on a television). A wordmark that flies in at every launch works against a screen whose job is to be
   passed through in two button presses.

   The trophy card is **built** in `rc_shell.c`: it announces how many consoles replied, that a pairing took,
   and that a console has woken.
4. **Sound** — three tones, and the settings toggle for them. Not started.
5. **Polish** — button glyphs (**landed**), the seasonal hue checked across a year by moving the clock
   (not done), and a decision on Route B (**taken: the interface is a cached layer, for cache reasons**).
   Motes in the wave landed here too: born in the ribbon band, drifting out, with a depth that makes far ones
   small, bright and slow and near ones large, dim and quick.
