# Ripcord design

**The question this answers: what does Ripcord look like, and what decides that?**

Settled 2026-09-13; it supersedes the design sections of an earlier plan, and where the two disagree this file
wins. Amended 2026-10-09 with what the showcase work decided ([`showcase-plan.md`](showcase-plan.md)): the page
frame, Home in it, first run, motion, and the pad.

These are the decisions a new surface has to be consistent with, each with its reason.

## The position

**Borrow the OS's behaviour; spend identity where the surface is ours alone.**

| Stays indistinguishable from Windows | Becomes distinctly Ripcord |
|---|---|
| Settings rows, dialogs, flyouts | The console card |
| Focus visuals, control shapes and radii | First run |
| The title bar and the back model | The connect sequence |
| Keyboard conventions | The pairing celebration |
| The system accent, for interactive state | The stream HUD |

`Ripcord.Tokens.xaml` (in `clients/windows/src/Ripcord.App/Styles/`) already draws this line: it forbids
overriding `ControlCornerRadius`, so a button is no rounder here than elsewhere in Windows, and defines its own
card, pill, panel and hero radii.

## The mark, and the one thing it rules out

**No fourth hue.** The palette is three dashes, one per console family (see
[`../brand/README.md`](../brand/README.md)). A Ripcord colour beside them would compete with that reading.

Identity therefore comes from **material and form**, which is also what survives high contrast, where
decorative colour disappears and only shape is left.

## Form: the wedge

The play wedge is Ripcord's action language. On a console card it is the primary action itself, not an icon in
a button: a slanted zone at the card's trailing edge, so the whole card is visibly one focus stop.

- **A wedge means "this launches something."** The card's play action, the primary action of first run and
  of the pairing celebration. Never something that merely navigates.
- **Quiet, not absent (amended 2026-09-20).** An unreachable console keeps its wedge, and the wedge goes
  neutral: it loses the family accent and nothing else. The rule first removed the wedge. That was wrong
  because "unreachable" is not knowledge: a reachability probe is one UDP datagram, and on 2026-09-19 a
  console that was on all session was reported unreachable when one went missing. An offline console is a
  normal state and not a fault, so there is no red, no error glyph, and nothing that reads as broken.
- **It scales with its container, not as a fixed chip.** It is 35% of the card at every size, so the
  diagonal's angle never changes: 92 px beside a 292×188 grid card, and on the hero, which follows the window,
  whatever 35% of the hero is.

The diagonal stays on Ripcord's own surfaces and never reaches a settings row.

**The wedge as a button.** `WedgeButton` is the card's material and wedge in a button, for the two launches
that aren't a card: first run's "Get started" and the celebration's "Play now". Focus is the system ring and
pressed is the card's press, as on the card. Everything else that's a primary action is the stock accent
button, so a player learns the two meanings once.

### Hover and focus are different kinds of mark

Added 2026-09-20. Hover and focus had shared one accent wash at two opacities, which was invisible on a real
screen and suppressed entirely in high contrast.

> **Hover is a wash. Focus is a ring. They are different kinds of mark, never two strengths of one.**

- Focus is the *system* focus visual, not something drawn in the template, so it is correct in high contrast.
- It is 3px against WinUI's 2px, because focus has to be legible at 2 m.
- It is set on the `GridViewItem` container, not the card inside it: the container is what a `GridView`
  focuses, and a pad never focuses the template's own root.

## Material: the gradient rule

Cards carry a directional gradient, a hairline stroke and an inner top highlight, the app tile's treatment.

> **The gradient's direction and its ratio are Ripcord's; its lightness belongs to the theme.**

- **Dark theme:** the card runs deeper than the Mica ground (`#23272E → #12151A`, the tile's values until it
  was lifted on 2026-09-24). The card stays deeper so the wedge facet, which is the card lifted, keeps its
  contrast.
- **Light theme:** the card runs *lighter* than the ground, so it reads as raised paper, not a hole in the
  page. A dark card in light theme was rejected: it overrules a preference the user stated to the operating
  system.

Separation comes from fill, as Windows 11 separates cards, so the rule that L2 is never shadowed holds.

## Connect: no ceremony

Connecting happens several times an evening, so it gets no setup-style ceremony: no centred, full-bleed
screen, no enumerated phases, no time estimate.

- **Nothing is centred, because the centre belongs to the game.** The layout reserves the space the picture
  will occupy.
- The console identity persists where the card's own mark sat (the `ConnectedAnimation` lands it there), so
  connect is the card becoming the window, not a new place navigated to.
- One line of status, low and left, over a 3 px trail. There is no phase checklist: that is a rung-3 fact.
- **The trail tells the phase and breathes while it waits.** Waking lights the first dash, connecting the
  second, the handshake the third. The current dash pulses slowly so a long wait looks alive; with animation
  effects off it's lit and still. The headline keeps one style in every state and is dimmed only on failure.
- **One headline per phase, and no time promised.** "Waking your console…" stays put. If the wait runs long,
  one line is added, once: a console in rest mode can take a little longer. No figure (amended 2026-10-09,
  owner): a wake over the internet has taken more than forty seconds, and a number the wait overruns is a
  broken promise.

**Reconnect and failure reuse this composition exactly**, so there is one place to look when things go wrong.

- Reconnect draws it over the frozen last frame, on an acrylic plate.
- Verdict first, then what to do, then the buttons.
- The mark *dims* on failure and never turns red, because a console entering rest mode is behaving normally.
- The reconnect escape reads "Stop trying", not "Cancel", which during a countdown could mean abandoning the
  session or only this attempt.

## The HUD: the ladder, implemented

The diagnostics HUD is three states of one control, the three-rung disclosure ladder:

| Rung | Question | Entry |
|---|---|---|
| 1 | Is anything wrong? | Automatic and self-clearing, with hysteresis. One line, no numbers. |
| 2 | Is it me or the network? | `F3`. Verdict, four numbers, capability pills. |
| 3 | What exactly is happening? | The **Details** control on the strip. Every field the old panel held. |

**`F3` shows and hides; it never reveals more.** Toggle is the learned convention for a debug overlay, and a
cycling second press would cover more of the game when someone was trying to uncover it. Going deeper is a
visible control, which also makes rung 3 discoverable.

- The HUD returns to whichever rung it was last at.
- The diagnostics setting is three-way (off / summary / full) and sets that default: `DiagnosticsOnConnect`,
  with the older `ShowDiagnosticsOverlay` bool still written for older builds.
- Nothing in the stream layer takes gamepad input, by design, so for a pad-only player the setting chosen
  before connecting is their control over the HUD.

### Rung 3 goes where the video isn't

The stream is 16:9 and the window usually is not, so there is nearly always a dead bar. **Rung 3 claims dead
space first and overlays only when there is none.**

- Wider than 16:9 → a **rail** in the pillarbox (needs ~300 px; 3440×1440 leaves 440 per side, 2560×1080
  leaves 320). Nothing is covered, so it can stay up indefinitely.
- Taller than 16:9 → the **sheet** in the letterbox bar beneath the picture.
- Exactly 16:9 → the sheet **overlays**. The only case that does.
- **The player can move it** (settled 2026-10-09, owner). Dragged by its header and resized from any edge, it
  stays wholly inside the window and is where it was put next stream, kept as a fraction of the room beside it
  so a corner stays a corner when the window changes size. Wide and short, it lays its groups out as the sheet
  does. "Put back", or a double-click on the header, returns it to the rule above. Pointer only: nothing on
  the stream layer takes the pad. A bar as thin as a 16:10 display's 60 px keeps the overlay on the left: a
  sheet raised out of it covered too much picture.

It is one set of facts in two arrangements, not two panels: the same groups reflow from a column into a row.
Placement settles on resize-end, not during a drag, so the panel cannot change shape under the user's hand.

### Colour grammar for instruments

Colour is never the sole carrier of meaning, and a sparkline's colour is not fixed per metric.

- **Neutral inside the threshold, semantic once crossed.** A value wears its severity and wears nothing when
  there is none. This applies to the numbers at rung 2 as well as the lines at rung 3.
- **Bitrate never colours.** It is a magnitude, not a verdict.
- **The threshold is drawn**, as a dashed rule at the warn level, so "is this bad?" is answerable without
  knowing what the number ought to be. For loss and latency that rule sits along the *ceiling*, because full
  scale is the warn threshold. Frames is the exception: it is scaled with headroom so a stream at target is not
  drawn clipped, which puts its rule partway down.
- **Loss keeps its warn-threshold scale** (`LossFullScalePercent`; amended 2026-09-13). Rescaling to
  `LossBadRatio` (10 %) was rejected: at a 20 % scale a real 0.4 % blip drew at 2 % of row height, and at 10 %
  it is about one pixel, so the row could not tell "no loss" from "a little loss", the distinction that matters
  most on wireless. The severity colour carries "past the threshold", and the value and peak are printed beside
  the line, so magnitude is not lost.

Fixed scales stay fixed and numbers never animate.

**One thing moved rung:** the live pad readout (buttons, sticks, triggers at 500 ms) is a *controller*
diagnostic, not a *stream* one. It belongs on the controls page beside the bindings it helps check.

## The frame

Settled 2026-10-09. Every page sits in one frame, so flipping between them moves nothing but the content.

| Part | Rule |
|---|---|
| Window | A minimum of 640 × 480 effective pixels. Below it the hero's play mark was cut off, and 640 is where the grid drops to one column. |
| Column | Centred, `MaxWidth` 820 (`RipcordPageColumnWidth`), on every page, Home included. |
| Title | One style, one top offset, the column's left edge. |
| Footer actions | Inside the column, primary at the trailing end, as Windows 11's own setup does. A step-back button only when there's a previous step; leaving a flow is the title bar's Back, so no page shows two. |
| Page transitions | The platform's: entrance for a new page, drill-in for a detail. |

**Focus is placed on arrival on every page**, on the thing the page is for, and it survives the page or step
it replaces collapsing: Windows moves focus out of a collapsing control after any queued focus call, so it is
set at once and checked again after the next layout.

**The title bar is the stock one.** At 200% scale it leaves too wide a gap before the window buttons. That is a
known WinUI bug ([microsoft-ui-xaml#10344](https://github.com/microsoft/microsoft-ui-xaml/issues/10344): the
caption-button inset is read in physical pixels as effective ones), so it stays until a Windows App SDK release
fixes it. A workaround now would collide with the window buttons the day it does.

## Home

- **Nothing paired** → mark, one sentence, one primary action, and the same-network limit stated before it is
  met. No wordmark: this is a task screen, and Welcome and About are where the wordmark lives (2026-09-24,
  confirmed 2026-10-09). It is not an error, so it is not an `InfoBar`. At large text in a small window it
  scrolls rather than clip, and stays centred when it fits.
- **One console** → a hero card whose wedge holds focus on load. Open the window, press A, playing. The two
  secondary actions sit below as text, never as competing buttons.
- **Two or more** → the card grid, ghost tile last.

**Home sits in the page column** (decision E, 2026-10-09), so its title is where the other pages put theirs at
every console count. The grid fills the column from its left edge, two cards a row; the empty state is centred
in it.

**The hero follows the window.** Half the page, held between 440 and 880 px and never past the column, at the
card's 2.95 : 1 plus the text-size allowance. Its text steps up the platform's type ramp rather than scaling
(decision A): the name is Title below 720 px of card and Title Large above, and the status line is Body rather
than Caption. Stepping the ramp at breakpoints is how Fluent pages respond to room; it is not a second
text-size setting.

**What a card says:** the name, the family ("PS5" with its mark), the status and when it was last played. **No
address**: it's noise to a player and it's in every screenshot anyone posts; Details keeps it. The "…" sits in
the card's top-trailing corner, and hover is a wash that can be seen, fading over 150 ms.

The card's rename / details / remove flyout takes its strings from the catalogue (`ConsoleCardCopy`). It is
still built in `ConsolesPage.xaml.cs` rather than markup.

## First run

Settled 2026-10-09. **Welcome is the identity room**, and the one introduction:

- Centred. The mark assembles (the wedge, then the three dashes in turn), then the wordmark beside it, then one
  sentence (decision B).
- One primary, `WedgeButton` "Get started", focused on arrival; "Skip setup" beside it as a quiet text button.
- The step dashes appear once you're past Welcome: Welcome is the door, not step zero.

**The setup steps don't make anyone wait or press twice.**

- Picking a picture mode moves on to the next step, so a pad press is the whole step.
- Checking what the PC can decode happens while the choices are on screen, and they stay live. Pressing on
  before the check is done goes on when it finishes. If the check takes away the choice made, it stays on the
  step with the other one picked.
- The last step lists what was set as three settings rows, not a paragraph.

## Pairing

**The route is a mechanism, and the player has no stake in it.** The app chooses between the code route and
the account route. The decision the player does have a stake in is whether to connect a PlayStation Network
account at all: a first-run question, asked once per account and never per console, as for the account id.

- Signed in, console on the account → pair. No question; the route is stated as a fact.
- Not signed in → **sign-in leads**, and the code form is not drawn until it is asked for.
- Either way the other route is one press away, never weighted, never explained unless asked.

> **Amended 2026-09-22: sign-in leads, not the code route.** The code route is the higher-friction one: it
> needs the player at the console, through its menus, reading an 8-digit code, **and holding their numeric
> account id**, which almost nobody knows. Signing in needs a password they already have.
>
> Asking for the code form is one unweighted press, because pairing locally without connecting an account is
> a legitimate choice and nobody making it should be argued with.
>
> Signing in once means every later console pairs with no code and no id, so the account question stops
> arising per console.

**The app does not reassure anyone about account safety.** We cannot back a claim in either direction, and a
line saying otherwise would be the app vouching for something outside its control. Both routes exist without
editorialising; account-tier caveats belong in `README.md`'s limits section, where they can be precise.

**The celebration.** Personality has three rooms: first run, a successful pair, and the wake wait. Pairing
gets the largest: it happens once per console, and it is the only moment the player did something that could
have failed. The full mark assembles, the wedge and then the trail, above "Paired." with a period, never
"Success!". The record is already on disk by the time this screen appears, so **Done** is a peer of **Play
now**, not a save button. "Play now" is a `WedgeButton` and has focus.

It stays a step of Add a console, in the page's column under its title, not a centred room like Welcome (owner,
2026-10-09, having seen both).

## Settings

A settings row is indistinguishable from Windows: no wedge, no gradient, no Ripcord colour. The design work is
the **order**. Account is not first, because a LAN-only player never signs in.

| Section | Holds |
|---|---|
| Picture | Resolution and frame rate, max bitrate, adapt automatically, image scaling, **video codec**, HDR |
| Controls | Keyboard input, key and pad bindings, exit gesture, menu stick sensitivity |
| When you play | Full screen on connect, ask before disconnecting, rest on disconnect, diagnostics (off / summary / full) |
| Account | PSN sign-in, consoles on this account |
| Advanced | GPU preference, specific adapter, connection reporting, credential protection |

**Codec stays with Picture**, not Advanced. HDR is gated on HEVC and its toggle is disabled until the codec
allows it, so the control that explains why HDR is unavailable sits beside it.

Every knob survives. The dials an enthusiast expects sit in a collapsed **Advanced** so a casual player never
scrolls past them.

> **Amended 2026-09-21: no search box.** Roughly twenty settings on one scrolling page do not need one. It is
> a Windows Settings mannerism, not a Fluent behaviour (see [the position](#the-position)), and it would have
> to be taught what every setting is called.

There is no Accessibility section, on purpose: see [Accessibility renditions](#accessibility-renditions).

Each row's description says what it does *for you*, not what it sets: "4 of 4 checks passed on this display" is
the HDR readiness verdict promoted to the row, leaving the expander for people who want the four lines.

## Motion

Settled 2026-10-09. **Short, never between the player and the press, and gone when Windows' animation effects
are off.** Every animation takes its timing from the tokens in `Ripcord.Motion.xaml`, and every one started from
code checks `AppMotion.Enabled` when it runs; the platform's theme transitions check the setting themselves.
Each one is garnish, never the mechanism: with motion off the screen is the same, arrived at at once.

| Where | What | Timing |
|---|---|---|
| Pages | The platform's entrance and drill-in | the system's |
| Card hover | The wash fades in and out | `RipcordDurationStateChange` |
| Card press | Settles inwards, instantly: felt, not watched | none |
| Connect | The mark travels from the card to the connect screen's mark | the system's (`ConnectedAnimation`) |
| Trail | The current dash breathes | `RipcordDurationBreath`, twice a cycle |
| Welcome, Paired | The mark assembles, then the wordmark fades in | `RipcordDurationStateChange` a part, staggered by half |
| A card a suggestion's Add made | After the card lands, its wedge, then its trail, enter: the Paired celebration on the card | `RipcordDurationEnter` to land and a part, the trail one `RipcordDurationStateChange` behind |
| HUD rungs | Fade in and out, by the compositor | `RipcordDurationStateChange` |
| Status over the stream | Fades out on the first frame | `RipcordDurationStateChange` |

**Over the stream, opacity only:** nothing moves across the picture.

## Pad and keyboard

Settled 2026-10-09. A and B do the same thing on every screen, and the screen says what A will do.

- **The hint bar names the verb.** A console card says its own action ("Play", "Wake & play"), a switch or
  checkbox "Toggle", a text field "Type", a drop-down "Open", anything else "Select". Only the verb changes,
  so the bar keeps its shape as focus moves.
- **Moving with a pad clicks.** Windows' own navigation sounds, on while a pad is in use and off for the mouse
  and keyboard, as the Xbox shell does (decision D, kept by ear). A switch under Controls turns them off.
- **Left and Right stay in the row** when there's somewhere in it to go, rather than jumping to whatever is
  nearest, such as the title bar's gear.
- **Keyboard:** Ctrl+, opens Settings, F11 toggles full screen, Esc steps back a level, and Tab follows the
  reading order.

## Accessibility renditions

**High contrast.** The gradient collapses to a system fill, and the vendor blue goes to white because
decorative colour is not permitted outside the system palette. The family mark survives as shape, and the
plain-text "PS5"/"PS4" label does the work colour was doing, which is why that label is never optional.

**Text size belongs to Windows, and Ripcord does not compete with it** (settled 2026-09-19). The app's own
"larger text and controls" switch, its `AppScale` and the `UiScale` policy are gone. A second scale control
competes with the system one and asks the user to solve again a problem they solved in Windows. Nothing in the
app multiplies text size now, and the console card's cell no longer has to grow for it.

**What Ripcord still owes the user's environment:** theme, accent, high contrast, transparency, reduced
motion, and whatever the platform does with text scale. The one place it is deliberately more than a good
citizen is **controller input**, because nothing in the desktop environment does that for it.

**Checked on screen, 2026-10-09** (the showcase review, kept in the captures folder), for every screen except
a stream: High Contrast (Night sky), 200% scale, 225% text and animation effects off. What it
settled:

- **Under a contrast theme the mark is shape alone.** The dashes take the wedge's colour, as the app icon goes
  one-colour, because the three accents are brand colours with no contrast variant.
- **The wedge button's label has no backplate.** Windows draws one behind text in a contrast theme, and on the
  wedge it put a black box inside the button. Stock accent buttons keep theirs when focused: that is Windows',
  and stays (owner).
- **A settings row's header is the theme's button-text colour** (yellow in Night sky), because the row is a
  button. That is Windows', and stays.
- **At 225% text in the smallest window, a row that doesn't fit stacks** (`StackWhenTight`) rather than cutting
  its last item off mid-word.

The stream screens in High Contrast are designed, not checked on screen: see [`../ROADMAP.md`](../ROADMAP.md).

## Deliberately not redesigned

`AboutPage` and `KeyBindingsPage` are utility surfaces that stay stock Windows, with no open design question.
They inherit the token changes and the page frame. About carries the wordmark as its title, being the page
about Ripcord itself; Keyboard controls groups its keys under headings in settings rows. The account sign-in
dialog hosts a web view whose contents are not ours.
