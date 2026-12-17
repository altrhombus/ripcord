# One console, wherever it is — design note

Written 2026-12-16, after a hardware evening, and agreed with the owner the same night. It extends
[`design.md`](design.md)'s **Home** and **Pairing** sections and amends nothing in them yet: each piece below
moves into `design.md` when it is built and has met hardware. Until then this note is the plan, and
[`ROADMAP.md`](../ROADMAP.md) carries its steps.

## What went wrong

On a phone hotspot, away from the consoles, the owner wanted to play the PS5 through the account. Ripcord let
them down three times in a row:

1. **The card tried and failed.** It had no link to the account's entry for that console, so it tried the
   console's home address for twenty seconds and gave up. The app could have known that before the click.
2. **Removing and re-adding didn't help.** The owner removed the console, meaning to add it again through the
   account. The add page scanned the hotspot, found nothing (correctly), and offered no other way in. Pairing
   through the account was reachable only from Settings, and only after a scan had found the console on the
   network.
3. **Settings knew the console and wouldn't use it.** Settings → Account listed it under "Consoles on this
   account", ready and wakeable, with nothing to press.

Each piece behaved as built. **The flow as a whole asked the player to understand how pairing works**: which
consoles are paired by code and which through the account, and that the difference decides where they can play.
A player sees a console in a list. They should never have to know more than that.

## The position

**People think in consoles, not pairing routes.** Ripcord already knows which consoles are on this network,
which are on the signed-in account, and which of those are added. The flow shows that knowledge instead of
asking the player to find it again. Three rules follow:

1. **Never ask what Ripcord can work out.** The console's family, where it is and which way to pair it are all
   knowable. The add page stops asking for the family; the route is chosen, and the other one stays one press
   away, as `design.md` already says.
2. **Never let a connect fail when the outcome is knowable in advance.** A card says before the click whether
   it can reach its console from here, and if it can't, what would fix that.
3. **Fixing a console never means removing it first.** Linking it to the account, or pairing it again, happens
   in place. Its name, settings and play history stay.

The goal, as everywhere in the app, is that it surprises the player by already knowing: they sign in, and their
console is there.

## The experience

### 1. Your consoles appear without asking

When the player is signed in, a console on the account that isn't added yet appears in the console list as a
**suggestion**: the ghost tile's look (`design.md`, Home), with the console's name, where it is, and **Add**.

- **Add pairs it through the account, on the card.** No wizard. Progress shows on the card; when it's done
  the card turns solid with **Play** focused. The celebration (`design.md`, Pairing) plays on the card (not
  built yet).
- **For now, Add needs the console on this network.** It finds the console by the name it reports, then pairs.
  Pairing through the account still registers directly with the console, and from another network the console
  has to reach this PC first, which the pairing exchange doesn't arrange yet (step 4). Away from it, the
  suggestion says so plainly instead of trying.
- **An unpaired console on this network** appears the same way, but its **Add** opens the add page at the link
  step, because it may need a code.
- **A suggestion can be dismissed** ("Not now"), and stays dismissed for that console until the player
  adds it from the add page. Suggestions never outnumber the player's own consoles in prominence: they sit
  after them, where the ghost tile sits today.
- **With one paired console and a suggestion,** the page is a grid of two, not a hero: with something else to
  add, it is a choice again. The suggestion is the same ghost tile at every count (owner's call, 2026-12-16, over
  a quiet line under the hero); "Not now" on the last one puts the hero back.
- **With nothing paired,** the empty list leads with *Found on your account* and an accent *Add {name}* for each;
  the generic *Add a console* steps back to a plain button beside them.
- **Only PS5s, for now.** The account's console list is asked for PS5s (`platform=PS5`), so a PS4 is never
  suggested; how the account lists a PS4 is `[X]`.

Decided by the owner, 2026-12-16: suggestions appear on the main list, not only on the add page.

### 2. The add page is one list

Today the page asks for the console family, scans this network, and lists what answered. Instead:

- **One list, from the network scan and the account together,** with each console once. Each row says where the
  console is: *"On this network"*, *"On your account, away from here"*, or both. The best route is chosen
  for each, as the link step does today.
- **The family question goes.** Discovery and the account both report it. Only typing an address by hand still
  needs it, and asks there.
- **Consoles already added** show as added, with a way to the card, never a second pairing by accident.
- **Consoles on the account that didn't answer here** are rows of the same list, *"On your account, away from
  here"*, and add with one press, as a suggestion does. A dismissed suggestion is listed here all the same:
  this is where the player came to add a console.
- **Nothing found, signed out:** the page leads with *"Sign in to see your consoles wherever they are"*. Below
  it: enter an address, and three short checks (Remote Play is on, the console is on, this PC is on the same
  network).
- **Nothing found, signed in, and the account lists nothing either:** say so plainly, with the same checks, and
  a line on enabling Remote Play on the console.

### 3. Cards know how far they can reach

Every card has a link to the account's entry for its console whenever one can be made, however it was paired:

- **An account pairing records the console it paired**, which it already does.
- **A console paired by code is linked by matching** its reported name against the account's list, only when
  the match is unambiguous (`CloudConsoleMatch`). Today that repair runs only when Settings → Account loads. It
  should run **whenever the console list asks the account anything**, which is whenever a console is silent.

With that link, a card away from home says, before any click:

| The console | The card says | The action |
|---|---|---|
| On the account, Remote Play on | *Away* | **Play**, over the internet |
| On the account, linkable but not linked | *Away — link it to play from here* | **Link** (step 4) |
| Not on the account at all | *Only on your home network* | Play stays, quietly; it tries the last address |
| Silent, and this PC is on its network | *Offline* | as today |

"Only on your home network" replaces *Offline* for a console that can't be on this network because this PC is
somewhere else. It isn't a fault, and the tone is neutral.

Whether a **code**-paired console, once linked, can stream through the account is `[X]`: the account route uses
the pairing's own registration key, so we expect it can, but it has never been run. If it can't, the card says
*"Link it to play from here"* and step 4 pairs it again through the account.

### 4. Link in place

A card's **Link** pairs the console again through the account, **keeping the card**: its id, name, settings
and history. Only the credential and the account link change. This works from anywhere, because pairing
through the account never touches the local network.

### 5. Removing is undoable

**Remove** no longer asks "Are you sure?". It removes the card and shows *"Removed — **Undo**"* for long enough
to read and reach with a pad. If the console is on the account, the line adds that it can come back with one
press, and it reappears as a suggestion.

Decided by the owner, 2026-12-16: undo, not a confirmation. A confirmation box doesn't stop the mistake that
started this note; it only asks whether the player meant it, and they did.

### 6. Settings mirrors this

Settings → Account → *Consoles on this account*: each row gets **Add** (the same on-card pairing, then a way to
the card) or **Added**.

### 7. The connect sequence follows the same rules

- **A console that ends the stream** gets the right offer. Ripcord checks its power state as the dialog opens:
  awake → **Connect again**; in rest mode → **Wake & play**; silent → **Try again**, with going back leading.
  The console's own reason (*"Server shutting down"*) stays small: it says the same thing whether the player
  ended the session from the controller or the console went to rest.
- **A console just paired** that refuses the first connect says *"Finishing pairing with your console…"*
  while the retry runs, instead of a sentence about refusals.
- **A console at its sign-in screen** (nobody signed in on it) should say so in seconds:
  *"Sign in on your console to continue"*. Today it takes about seventy seconds to fail. The console's signal
  for this is not yet understood (`ROADMAP.md`), so this waits for a capture.

Everything here works with a pad, as the rest of the app does.

## Order of work

1. **Groundwork**, nothing new to look at:
   - the account link made whenever the console list asks the account, and persisted;
   - cards that know they're away, or home-only, before a click;
   - the end-of-stream dialog's offer from the console's real state;
   - the just-paired retry's wording, and the retry only for a refusal before the control session opens.
2. **Suggestions and one-press Add**, on the console list and in Settings (built 2026-12-16; on this network
   only).
3. **The add page as one list**, and **Undo** on remove (built 2026-12-16). Still to do here: an added row
   lands on the console list but doesn't yet focus that console's card, and the account's rows add on this
   network only until step 4.
4. **Link in place**, then a hardware pass: the hotspot evening again (`ROADMAP.md`).

## What needs hardware

- Whether a code-paired console, linked by name, streams through the account `[X]`.
- Pairing through the account from a hotspot, never yet tried.
- How the account lists a PS4 (ours asks for `platform=PS5` only), and whether a PS4 can be suggested and
  linked at all `[X]`.
- Pairing through the account from another network: what the console needs to reach this PC (step 4).
- What a console at its sign-in screen sends, from a capture of the vendor client against one.
