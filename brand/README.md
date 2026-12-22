# Ripcord brand assets

Everything the app ships as an icon is generated from the SVGs in this folder. Never edit anything under
`clients/windows/src/Ripcord.App/Assets/` by hand: change a source here and run the generator.

```powershell
# From anywhere; writes into clients/windows/src/Ripcord.App/Assets/
pwsh brand/generate-assets.ps1
```

Rasterising uses headless Edge, which exists on every machine that can build this project, so there is no
Inkscape/ImageMagick/Node dependency. The script assembles the `.ico` itself: a header, one 16-byte directory
entry per frame, then PNG payloads.

## The mark

A play wedge with three trailing dashes. It says two things:

- **Pull it and it's away.** The wedge is launched; the dashes are the distance it has already covered. That
  is the name (a ripcord is what you pull) and the act of starting a stream, in one shape.
- **Three dashes, one per console family**, in green, blue and red, so the trail also says where the picture
  came from. Today the client speaks PS5; the mark is drawn for where it is going.

The dashes are **uneven and right-aligned**, on purpose. Uneven, because a tidy trio is a fast-forward
button. Right-aligned, because that keeps the gap to the wedge constant and puts the raggedness on the
outside edge, where it reads as a trail.

## Palette

| Role | Value | Notes |
|---|---|---|
| Ground | `#303743` → `#1B1F26` | Linear, top-left to bottom-right. Lifted from `#23272E` → `#12151A` on 2026-09-24 |
| Edge (Windows) | white, 16% → 0 highlight; 14% hairline | Top half only; hairline 0.75 of 64 units, inset |
| Wedge on tile | `#FFFFFF` | `#17191D` on light grounds |
| Dash 1 | `#2FBF5B` | Xbox |
| Dash 2 | `#2D7DF6` | PlayStation |
| Dash 3 | `#F0433A` | Nintendo |

### Which dash is which

| Vendor | Value | Families |
|---|---|---|
| PlayStation | `#2D7DF6` blue | PS5, PS4 |
| Xbox | `#2FBF5B` green | Xbox |
| Nintendo | `#F0433A` red | none yet — reserved |

**The mapping is by vendor, not by family**, and the app depends on it: every console card, family mark and
accent wash resolves its colour this way (`ConsoleVendor` in `clients/windows/src/Ripcord.Presentation/Consoles/ConsoleFamily.cs`,
against the brushes in `clients/windows/src/Ripcord.App/Styles/Ripcord.xaml`). PS4 and PS5 share the blue on
purpose: they are the same vendor, and a second blue to separate them would make the palette say something
the mark does not. The plain-text "PS5"/"PS4" label tells them apart in the UI, which is why that label is
never optional.

**The association is descriptive; the values are ours.** Colour association with a vendor is intended and is
the same latitude the project takes with the word "PS5" (see `NOTICE`). What must not happen is anyone
nudging `#2D7DF6` toward an official blue because it looks close — that is the line the trademark note below
draws, and it is about the values, not the association.

**The tile is deep, not warm.** A red dash on an amber-to-coral ground disappears; the colour has to live in
the mark, so the ground stays out of its way.

**And it is dark, not light, by measurement.** On white the green dash is 2.4:1, under the 3:1 a non-text
graphic needs, and on a light taskbar it is 2.2:1. On the ground every dash clears 3:1. The lift on
2026-09-24 went as far as that allows: at the ground's light end blue is 3.1:1 and red 3.2:1. The old values
read as a black square on a light taskbar, and as nothing at all on a dark one (1.07:1 against `#1C1C1C`),
which is also why the edge exists.

**Trademark hygiene.** The green, blue and red are our own values, chosen to read as "three platforms". They
are not sampled from any console maker's brand guide, and the mark resembles no vendor logo. Colour
association here is descriptive — the same latitude the project takes with the word "PS5" (see `NOTICE`) — and
it only holds while the values stay ours. Do not "correct" them toward anyone's official brand colours.

**Accessibility.** Green and red as neighbours is the weak point of this trio. The differing dash lengths do
most of the differentiating, another reason not to tidy the lengths. Run a deuteranopia check before changing
any colour.

## The wordmark

**Outfit SemiBold (600), lowercase**, set beside the mark. Settled 2026-09-24 against Poppins and Plus
Jakarta Sans; the specimens are in
[`explorations/wordmark-and-tile.html`](explorations/wordmark-and-tile.html), as live type. Outfit's
near-circular bowls echo the wedge's round joins and the dashes' pill ends. Poppins was ruled out as too
common to read as a choice. Plus Jakarta Sans sat too close to Segoe UI Variable, where the wordmark would
look like UI text.

- **Lowercase in artwork only.** In running text the name is "Ripcord". Title case puts a tall *R* beside
  the wedge and the two tallest shapes compete for the left edge.
- **Never the word without the mark** in branded art. Without the mark the colour disappears, and it is
  just a word in a nice font.
- **The lockup is horizontal**, and its geometry is defined by the type, so it scales without a spec:
  - The mark's ink runs from the baseline to the cap height.
  - The gap from the wedge's tip to the *r* is one x-height.
  - Clear space around the lockup is one blue dash on every side.
- **A stacked lockup does not exist yet**, on purpose. Draw it when a square surface needs one (a social
  preview, a square store hero).

**The artwork is outlines, not text, and the font is never committed.** `outline-wordmark.py` fetches Outfit
from a pinned google/fonts commit into `brand/third-party/` (gitignored), checks its SHA-256, and writes
the three SVGs below as plain paths. This is the ports' rule for third-party code, applied here: nothing
is vendored, and `NOTICE` lists the font under "Brand artwork". Outfit is SIL OFL 1.1 with no Reserved
Font Name. OFL governs the font software, not artwork made with it, so the SVGs carry no licence
obligation. The fetched copy comes with its `OFL.txt`. Rerun the script only when the face, weight,
tracking or lockup rules change (`pip install fonttools uharfbuzz`). The normal build never calls it.

## The tile is layers

There is no tile SVG. `generate-assets.ps1` composes each tile from:

- **Ground** (`ripcord-ground.svg`): the material, full-bleed, with **no shape**.
- **Mark** (`ripcord-mark-ondark.svg`, or `ripcord-mark-small.svg` at ≤32 px).
- **Shape and edge**, added by the generator: a rounded square, plus a top highlight and a hairline.

The split is for platforms that supply their own shape. Android masks an adaptive icon to a shape of the
launcher's choosing, so a drawn edge ends up as slivers on a circle and one corner on a teardrop. macOS 26
draws its own rounded square and glass edge, so a drawn one doubles up. Those targets get the layers and
nothing else:

| Platform | Gets | Status |
|---|---|---|
| Windows | ground + mark + shape + edge | Generated |
| Linux (freedesktop `hicolor`) | the same composite as Windows | When the build lands |
| Android adaptive | background = ground (108-unit), foreground = mark, monochrome = `ripcord-mono.svg` | When the build lands |
| macOS | ground (the fill) + mark (two groups: wedge, trail) in an Icon Composer bundle; the system draws the shape, margin and glass | Generated by `generate-macos-icon.py`. The grid was checked by compiling with `actool`, not recalled: see `clients/apple/DESIGN.md`, "The icon" |
| iPhone, iPad | the macOS bundle, declared for iOS too | Generated by `generate-macos-icon.py`, compiled with `actool` for iphoneos and looked at |
| Apple TV | a two-layer image stack (ground behind, mark in front, for the focus parallax) and the Top Shelf banners (ground + lockup), as PNGs | Generated by `generate-macos-icon.py` through `compose-png.swift`, compiled with `actool` for appletvos and looked at |

The edge is therefore a per-target setting, not part of the drawing. It can be dropped from one platform,
or all of them, without redrawing anything.

## Sources

| File | Use |
|---|---|
| `ripcord-ground.svg` | The tile's material, no shape. Every tile is composed on it |
| `ripcord-mark.svg` | Mark alone, graphite wedge, for light grounds |
| `ripcord-mark-ondark.svg` | Mark alone, white wedge, for dark grounds. The tile's mark |
| `ripcord-mark-small.svg` | The tile's mark redrawn for ≤32 px, in tile coordinates — **not** a scaled copy |
| `ripcord-mono.svg` | One-colour cut (`currentColor`) for tray, menu bar, stencil contexts, and the Windows high-contrast icons (`*_contrast-black/white` tiles and `AppIcon.contrast-*.ico`; `generate-assets.ps1 -ContrastOnly` renders just those) |
| `ripcord-lockup.svg` | Mark + wordmark, graphite, for light grounds. **Generated** by `outline-wordmark.py` |
| `ripcord-lockup-ondark.svg` | Mark + wordmark, white, for dark grounds. **Generated**. The wide tile and splash |
| `ripcord-wordmark.svg` | The word alone, `currentColor`. **Generated** |

### Why there is a separate small cut

At 16 px, one pixel is four units of the 64-unit box. The master's dashes and gaps do not land on that grid,
so scaling it down gives a soft icon at the size most people see most often. Every coordinate in
`ripcord-mark-small.svg` is a multiple of 4: dashes are 2 px tall with 1 px gaps, and the wedge is
sharp-cornered because a pixel of rounding is invisible at that size and costs a crisp edge. The small tile
also goes without the edge: a sub-pixel hairline at 16 px does not render cleanly.

## Geometry rules

- 64-unit box. The mark lives inside a **centred ø58 circle** so Android's adaptive-icon crop (a circle, a
  squircle, a teardrop or a rounded square, depending on the launcher) cannot clip it.
- Tile corner radius is 23% of the tile (15 units), which approximates the macOS/iOS squircle and survives
  being re-cropped by anything squarer.
- The tile is also drawn as vectors in `AboutPage.xaml` (the hero tile), edge included. That is the one
  duplicate of the composed tile in the tree; keep it in step with the ground, the mark and the edge values
  in `generate-assets.ps1`. `RipcordMark` and `ConnectMark` redraw the mark alone.
- **The wordmark has a second copy too**, in `clients/windows/src/Ripcord.App/Controls/RipcordWordmark.xaml`: the single
  path from `ripcord-wordmark.svg`, pasted. It is drawn, not loaded, for the reason the tile is: an asset
  would need a raster per scale factor, and a wordmark cannot be soft. So **rerunning `outline-wordmark.py`
  means copying that path across again**, or the app keeps showing the old cut.
- The console card's dark gradient is **not** the ground. It kept the pre-lift values, because the wedge
  facet is defined as the card lifted and would disappear against a card at the new values. See
  `Ripcord.Card.xaml`.

## Not done yet

- **Linux and Android targets.** The layers are ready for both (see "The tile is layers"); the generator
  only emits what the Windows build consumes today. Add targets to `generate-assets.ps1` when those
  platforms land. macOS has its own generator, `generate-macos-icon.py` (Python, because the Mac has no
  Edge to rasterise with and an Icon Composer bundle needs no rasterising at all).
- **A README header.** The lockups exist in both cuts. The repository README does not use them yet.
- **Truly unplated taskbar icons.** `Square44x44Logo.targetsize-*_altform-unplated` and `-lightunplated`
  are rendered from the plated tile, so the unplated slots carry a plate. Windows would accept a plateless
  mark there, with a graphite wedge for light taskbars. This was offered on 2026-09-24 as option C and not
  taken. The `.ico` cannot follow in any case: it has one image for both taskbar themes.
